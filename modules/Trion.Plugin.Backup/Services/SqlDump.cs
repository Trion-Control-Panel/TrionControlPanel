using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;

namespace Trion.Plugin.Backup.Services;

/// <summary>Takes the statements of a dump: a file, or another MySQL server.</summary>
public interface ISqlSink
{
    /// <param name="compound">A trigger or routine: its body has ";" inside.</param>
    Task WriteAsync(string statement, bool compound, CancellationToken ct);
}

/// <summary>Writes a dump as text the mysql client reads too (<c>DELIMITER ;;</c> round triggers and routines).</summary>
public sealed class TextSqlSink(Stream stream) : ISqlSink
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public async Task WriteAsync(string statement, bool compound, CancellationToken ct) =>
        await stream.WriteAsync(Utf8.GetBytes(compound ? $"DELIMITER ;;\n{statement};;\nDELIMITER ;\n" : statement + ";\n"), ct);
}

/// <summary>Runs a dump's statements on a server at once.</summary>
public sealed class ConnectionSqlSink(MySqlConnection target) : ISqlSink
{
    public async Task WriteAsync(string statement, bool compound, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(statement, target) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

public sealed record DumpResult(int Tables, long Rows, IReadOnlyList<string> Skipped);

/// <summary>
/// Reads a database out of MySQL or MariaDB as statements that build it again: tables with their rows, views,
/// triggers, procedures and functions. Written here, so no mysqldump program is needed on any system.
/// </summary>
public static partial class SqlDump
{
    private const int StatementBytes = 512 * 1024;

    private static readonly HashSet<string> SystemDatabases =
        new(StringComparer.OrdinalIgnoreCase) { "mysql", "information_schema", "performance_schema", "sys" };

    public static bool IsSafeName(string? name) => name is not null && SafeName().IsMatch(name);

    /// <summary>Every database but the server's own, by name.</summary>
    public static async Task<IReadOnlyList<string>> DatabasesAsync(MySqlConnection conn, CancellationToken ct)
    {
        var names = new List<string>();
        await using var cmd  = new MySqlCommand("SHOW DATABASES", conn);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
            if (rows.GetString(0) is var name && !SystemDatabases.Contains(name) && IsSafeName(name)) names.Add(name);
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>The statements every dump begins with: they make a restore independent of the server's settings.</summary>
    public static readonly string[] Preamble =
    [
        "SET NAMES utf8mb4",
        "SET FOREIGN_KEY_CHECKS = 0",
        "SET UNIQUE_CHECKS = 0",
        "SET SQL_MODE = 'NO_AUTO_VALUE_ON_ZERO'",
        "SET time_zone = '+00:00'",
    ];

    public static async Task<DumpResult> DumpAsync(MySqlConnection source, string database, ISqlSink sink, CancellationToken ct)
    {
        if (!IsSafeName(database)) throw new BackupException("The database name {0} has characters that are not allowed.", database);
        var skipped = new List<string>();
        long rowCount = 0;

        // One view of the data for the whole database, without locking anyone out (InnoDB)
        await RunAsync(source, "SET time_zone = '+00:00'", ct);
        await RunAsync(source, "SET SESSION TRANSACTION ISOLATION LEVEL REPEATABLE READ", ct);
        await RunAsync(source, "START TRANSACTION WITH CONSISTENT SNAPSHOT", ct);
        try
        {
            foreach (var line in Preamble) await sink.WriteAsync(line, false, ct);

            var tables = new List<string>();
            var views  = new List<string>();
            await using (var cmd = new MySqlCommand(
                "SELECT TABLE_NAME, TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA = @db ORDER BY TABLE_NAME", source))
            {
                cmd.Parameters.AddWithValue("@db", database);
                await using var rows = await cmd.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                    (rows.GetString(1).Contains("VIEW", StringComparison.OrdinalIgnoreCase) ? views : tables).Add(rows.GetString(0));
            }

            foreach (var table in tables)
            {
                ct.ThrowIfCancellationRequested();
                var create = await TextAsync(source, $"SHOW CREATE TABLE {Q(database)}.{Q(table)}", 1, ct);
                if (create is null) { skipped.Add(table); continue; }
                await sink.WriteAsync($"DROP TABLE IF EXISTS {Q(table)}", false, ct);
                await sink.WriteAsync(create, false, ct);
                rowCount += await RowsAsync(source, database, table, sink, ct);
            }

            foreach (var view in views)
            {
                try
                {
                    if (await TextAsync(source, $"SHOW CREATE VIEW {Q(database)}.{Q(view)}", 1, ct) is not { } create) { skipped.Add(view); continue; }
                    await sink.WriteAsync($"DROP VIEW IF EXISTS {Q(view)}", false, ct);
                    // Without the database's name in it, the view works under another name too
                    await sink.WriteAsync(Definer().Replace(create, " ").Replace(Q(database) + ".", ""), false, ct);
                }
                catch (MySqlException) { skipped.Add(view); }
            }

            foreach (var (kind, name) in await ProgramsAsync(source, database, ct))
            {
                try
                {
                    var qualified = $"{Q(database)}.{Q(name)}";
                    if (await TextAsync(source, $"SHOW CREATE {kind} {qualified}", 2, ct) is not { } create) { skipped.Add(name); continue; }
                    await sink.WriteAsync($"DROP {kind} IF EXISTS {Q(name)}", false, ct);
                    await sink.WriteAsync(Definer().Replace(create, " "), true, ct);
                }
                catch (MySqlException) { skipped.Add(name); }
            }
            return new DumpResult(tables.Count, rowCount, skipped);
        }
        finally
        {
            try { await RunAsync(source, "COMMIT", CancellationToken.None); } catch (MySqlException) { }
        }
    }

    private static async Task<long> RowsAsync(MySqlConnection source, string database, string table, ISqlSink sink, CancellationToken ct)
    {
        // How each column is read: as hex (bytes), as text the server writes (dates, exact numbers), or as it comes
        var names = new List<string>();
        var read  = new List<string>();
        var kinds = new List<char>();   // 'x' hex, 's' text, 'n' number
        await using (var cmd = new MySqlCommand(
            "SELECT COLUMN_NAME, DATA_TYPE, EXTRA FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @t ORDER BY ORDINAL_POSITION", source))
        {
            cmd.Parameters.AddWithValue("@db", database);
            cmd.Parameters.AddWithValue("@t",  table);
            await using var cols = await cmd.ExecuteReaderAsync(ct);
            while (await cols.ReadAsync(ct))
            {
                // A column the server works out by itself is not written
                if (Generated().IsMatch(cols.IsDBNull(2) ? "" : cols.GetString(2))) continue;
                var name = cols.GetString(0);
                var type = cols.GetString(1).ToLowerInvariant();
                names.Add(Q(name));
                switch (type)
                {
                    case "binary" or "varbinary" or "tinyblob" or "blob" or "mediumblob" or "longblob" or "bit" or "geometry" or "point"
                        or "linestring" or "polygon" or "multipoint" or "multilinestring" or "multipolygon" or "geometrycollection" or "geomcollection":
                        read.Add($"HEX({Q(name)})"); kinds.Add('x'); break;
                    case "tinyint" or "smallint" or "mediumint" or "int" or "integer" or "bigint":
                        read.Add($"CAST({Q(name)} AS CHAR)"); kinds.Add('n'); break;
                    case "double" or "real":
                        read.Add($"CAST({Q(name)} AS CHAR)"); kinds.Add('n'); break;
                    case "float":
                        // As a double the server writes every digit of the number; a float's own text is rounded
                        read.Add($"CAST(({Q(name)} + 0e0) AS CHAR)"); kinds.Add('n'); break;
                    default:
                        // Texts, dates and times (zero dates too), decimals of any length, enum, set, json
                        read.Add($"CAST({Q(name)} AS CHAR)"); kinds.Add('s'); break;
                }
            }
        }
        if (names.Count == 0) return 0;

        var head = $"INSERT INTO {Q(table)} ({string.Join(",", names)}) VALUES ";
        var text = new StringBuilder(head);
        long count = 0;
        var pending = 0;
        await using (var cmd = new MySqlCommand($"SELECT {string.Join(",", read)} FROM {Q(database)}.{Q(table)}", source) { CommandTimeout = 0 })
        await using (var rows = await cmd.ExecuteReaderAsync(ct))
        {
            while (await rows.ReadAsync(ct))
            {
                if (pending > 0) text.Append(',');
                text.Append('(');
                for (var i = 0; i < kinds.Count; i++)
                {
                    if (i > 0) text.Append(',');
                    if (rows.IsDBNull(i)) { text.Append("NULL"); continue; }
                    var value = rows.GetString(i);
                    switch (kinds[i])
                    {
                        case 'x': text.Append(value.Length == 0 ? "''" : "0x" + value); break;
                        case 'n': text.Append(Number().IsMatch(value) ? value : Literal(value)); break;
                        default:  text.Append(Literal(value)); break;
                    }
                }
                text.Append(')');
                pending++;
                count++;
                if (text.Length < StatementBytes) continue;
                await sink.WriteAsync(text.ToString(), false, ct);
                text.Clear().Append(head);
                pending = 0;
            }
        }
        if (pending > 0) await sink.WriteAsync(text.ToString(), false, ct);
        return count;
    }

    private static async Task<List<(string Kind, string Name)>> ProgramsAsync(MySqlConnection source, string database, CancellationToken ct)
    {
        var found = new List<(string, string)>();
        try
        {
            await using (var cmd = new MySqlCommand("SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = @db ORDER BY TRIGGER_NAME", source))
            {
                cmd.Parameters.AddWithValue("@db", database);
                await using var rows = await cmd.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct)) found.Add(("TRIGGER", rows.GetString(0)));
            }
            await using (var cmd = new MySqlCommand("SELECT ROUTINE_TYPE, ROUTINE_NAME FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = @db ORDER BY ROUTINE_NAME", source))
            {
                cmd.Parameters.AddWithValue("@db", database);
                await using var rows = await cmd.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                    if (rows.GetString(0).ToUpperInvariant() is "PROCEDURE" or "FUNCTION")
                        found.Add((rows.GetString(0).ToUpperInvariant(), rows.GetString(1)));
            }
        }
        catch (MySqlException) { }
        return found;
    }

    /// <summary>A text as an SQL string, safe on one line: no raw line break, quote or backslash stays in it.</summary>
    public static string Literal(string value)
    {
        var text = new StringBuilder(value.Length + 2).Append('\'');
        foreach (var c in value)
            switch (c)
            {
                case '\'':   text.Append("\\'");  break;
                case '\\':   text.Append("\\\\"); break;
                case '\0':   text.Append("\\0");  break;
                case '\n':   text.Append("\\n");  break;
                case '\r':   text.Append("\\r");  break;
                case '\x1a': text.Append("\\Z");  break;
                default:     text.Append(c);      break;
            }
        return text.Append('\'').ToString();
    }

    public static string Q(string name) => "`" + name.Replace("`", "``") + "`";

    private static async Task RunAsync(MySqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string?> TextAsync(MySqlConnection conn, string sql, int column, CancellationToken ct)
    {
        await using var cmd  = new MySqlCommand(sql, conn);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct) && rows.FieldCount > column && !rows.IsDBNull(column) ? rows.GetString(column) : null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_$\-]{1,64}$")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"\b(VIRTUAL|STORED|PERSISTENT)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Generated();

    [GeneratedRegex(@"^-?[0-9]+(\.[0-9]+)?([eE][-+]?[0-9]+)?$")]
    private static partial Regex Number();

    // "CREATE DEFINER=`root`@`localhost` PROCEDURE": the other server may not have that user
    [GeneratedRegex(@"\s+DEFINER\s*=\s*(`[^`]*`|'[^']*'|\w+)@(`[^`]*`|'[^']*'|[\w%.]+)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Definer();
}

/// <summary>Runs a dump written by <see cref="TextSqlSink"/> on a server, statement by statement.</summary>
public static class SqlScript
{
    public static async Task<long> RunAsync(Stream text, MySqlConnection target, CancellationToken ct)
    {
        using var reader = new StreamReader(text, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 1 << 16);
        var statement = new StringBuilder();
        var delimiter = ";";
        long count = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (statement.Length == 0 && line.StartsWith("DELIMITER ", StringComparison.Ordinal))
            {
                delimiter = line["DELIMITER ".Length..].Trim();
                continue;
            }
            if (statement.Length > 0) statement.Append('\n');
            statement.Append(line);
            // No text of a dump holds a raw line break, so a line that ends with the delimiter ends a statement
            if (!line.AsSpan().TrimEnd().EndsWith(delimiter, StringComparison.Ordinal)) continue;

            var sql = statement.ToString().TrimEnd();
            sql = sql[..^delimiter.Length];
            statement.Clear();
            if (string.IsNullOrWhiteSpace(sql)) continue;
            await using var cmd = new MySqlCommand(sql, target) { CommandTimeout = 0 };
            await cmd.ExecuteNonQueryAsync(ct);
            count++;
        }
        if (!string.IsNullOrWhiteSpace(statement.ToString()))
            throw new BackupException("The database file ends in the middle of a statement.");
        return count;
    }
}
