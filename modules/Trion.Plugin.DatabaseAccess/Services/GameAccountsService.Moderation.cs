using System.Globalization;
using System.Net;
using System.Net.Sockets;
using MySqlConnector;
using Trion.Plugins.Sdk.Game;

namespace Trion.Plugin.DatabaseAccess.Services;

// Bans, tickets and who is online (IGameModeration, SDK 2.14). As with accounts, every core is handled by what
// its tables really have: the ban tables' columns are read first (TrinityCore and AzerothCore name them
// bandate / unbandate / bannedby / banreason, CMaNGOS banned_at / expires_at / banned_by / reason), and tickets
// are read from gm_ticket (AzerothCore, TrinityCore 3.3.5) or gm_bug / gm_complaint / gm_suggestion (TrinityCore
// master and its forks).
public sealed partial class GameAccountsService : IGameModeration
{
    private const int MaxRows = 500;

    /// <summary>Who a ban made here is by, in the table's "banned by" column.</summary>
    private const string BannedBy = "Trion";

    private static readonly TimeSpan LongestBan = TimeSpan.FromDays(3650);

    // A ban table's column names as this core has them
    private sealed record BanTable(string Name, string Id, string From, string Until, string By, string Reason, bool HasActive);

    // -- Bans -------------------------------------------------------------------------------

    public Task<IReadOnlyList<GameBan>> GetBansAsync(string serverSlug, CancellationToken ct = default) => Guard<IReadOnlyList<GameBan>>(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        await using var conn = await ConnectAsync(realm.Login, ct);
        var bans = new List<GameBan>();

        if (await BanTableAsync(conn, realm, "account_banned", "id", ct) is { } accounts)
            bans.AddRange(await ReadBansAsync(conn, realm, accounts, GameBanKind.Account, "account", "username", ct));
        if (realm.Format == AccountFormat.BattleNet && await BanTableAsync(conn, realm, "battlenet_account_bans", "id", ct) is { } bnet)
            bans.AddRange(await ReadBansAsync(conn, realm, bnet, GameBanKind.BattleNetAccount, "battlenet_accounts", "email", ct));
        if (await BanTableAsync(conn, realm, "ip_banned", "ip", ct) is { } addresses)
            bans.AddRange(await ReadBansAsync(conn, realm, addresses, GameBanKind.Address, null, null, ct));

        return bans.OrderByDescending(b => b.From).Take(MaxRows).ToList();
    });

    public Task<GameResult> BanAccountAsync(
        string serverSlug, string login, TimeSpan? length, string reason, CancellationToken ct = default) => Guard(async () =>
    {
        login = (login ?? "").Trim();
        if (login.Length is 0 or > 128) return GameResult.Fail("Enter the account's name.");
        if (CheckLength(length) is { } wrong) return GameResult.Fail(wrong);

        var realm = await RealmAsync(serverSlug, ct);
        await using var conn = await ConnectAsync(realm.Login, ct);

        // Battle.net cores: an e-mail address means the Battle.net account, anything else one game account below it
        var bnet       = realm.Format == AccountFormat.BattleNet && login.Contains('@');
        var tableName  = bnet ? "battlenet_account_bans" : "account_banned";
        if (await BanTableAsync(conn, realm, tableName, "id", ct) is not { } table)
            return GameResult.Fail("This server's login database has no ban table Trion can write to.");

        long id;
        try
        {
            id = bnet
                ? await ScalarOrZeroAsync(conn, $"SELECT id FROM {Auth(realm, "battlenet_accounts")} WHERE email = @v", login, ct)
                : await ScalarOrZeroAsync(conn, $"SELECT id FROM {Auth(realm, "account")} WHERE username = @v", login.ToUpperInvariant(), ct);
        }
        catch (MySqlException e) when (e.Number is 1146 or 1054)
        {
            return GameResult.Fail("This server's account table could not be read.");
        }
        if (id == 0)
            return GameResult.Fail(realm.Format == AccountFormat.BattleNet
                ? "No account has that e-mail address or name."
                : "No account has that name.");

        if (await ScalarAsync(conn, $"SELECT COUNT(*) FROM {Auth(realm, table.Name)} WHERE `{table.Id}` = @v AND {InForce(table, "")}", id, ct) > 0)
            return GameResult.Fail("That account is banned already.");

        await InsertBanAsync(conn, realm, table, id, length, reason, ct);
        return GameResult.Done();
    });

    public Task<GameResult> BanAddressAsync(
        string serverSlug, string address, TimeSpan? length, string reason, CancellationToken ct = default) => Guard(async () =>
    {
        if (CleanAddress(address) is not { } ip)
            return GameResult.Fail("Enter one IPv4 or IPv6 address, like 203.0.113.7.");
        if (IPAddress.IsLoopback(IPAddress.Parse(ip)))
            return GameResult.Fail("That is this machine's own address: banning it would lock out everyone who plays from here.");
        if (CheckLength(length) is { } wrong) return GameResult.Fail(wrong);

        var realm = await RealmAsync(serverSlug, ct);
        await using var conn = await ConnectAsync(realm.Login, ct);
        if (await BanTableAsync(conn, realm, "ip_banned", "ip", ct) is not { } table)
            return GameResult.Fail("This server's login database has no ban table Trion can write to.");

        if (await ScalarAsync(conn, $"SELECT COUNT(*) FROM {Auth(realm, table.Name)} WHERE `{table.Id}` = @v AND {InForce(table, "")}", ip, ct) > 0)
            return GameResult.Fail("That address is banned already.");

        await InsertBanAsync(conn, realm, table, ip, length, reason, ct);
        return GameResult.Done();
    });

    public Task<GameResult> UnbanAsync(string serverSlug, GameBan ban, CancellationToken ct = default) => Guard(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        await using var conn = await ConnectAsync(realm.Login, ct);

        var (tableName, idColumn, key) = ban.Kind switch
        {
            GameBanKind.Address          => ("ip_banned", "ip", (object?)CleanAddress(ban.Target)),
            GameBanKind.BattleNetAccount => ("battlenet_account_bans", "id", ban.AccountId),
            _                            => ("account_banned", "id", ban.AccountId),
        };
        if (key is null or 0L) return GameResult.Fail("That ban names no account or address.");
        if (await BanTableAsync(conn, realm, tableName, idColumn, ct) is not { } table)
            return GameResult.Fail("This server's login database has no ban table Trion can write to.");

        // As the servers' own unban does: an account's ban is switched off and kept as history, the others are removed
        var changed = table.HasActive
            ? await ExecuteAsync(conn, $"UPDATE {Auth(realm, table.Name)} SET active = 0 WHERE `{table.Id}` = @v AND active = 1", key, ct)
            : await ExecuteAsync(conn, $"DELETE FROM {Auth(realm, table.Name)} WHERE `{table.Id}` = @v", key, ct);
        return changed > 0 ? GameResult.Done() : GameResult.Fail("That ban is no longer there.");
    });

    private static async Task<List<GameBan>> ReadBansAsync(
        MySqlConnection conn, Realm realm, BanTable t, GameBanKind kind, string? nameTable, string? nameColumn, CancellationToken ct)
    {
        var bans = new List<GameBan>();
        var name = nameTable is null ? "NULL" : $"a.`{nameColumn}`";
        var join = nameTable is null ? "" : $"LEFT JOIN {Auth(realm, nameTable)} a ON a.id = b.`{t.Id}`";
        try
        {
            await using var cmd = new MySqlCommand(
                $"SELECT b.`{t.Id}`, {name}, b.`{t.From}`, b.`{t.Until}`, b.`{t.By}`, b.`{t.Reason}` " +
                $"FROM {Auth(realm, t.Name)} b {join} WHERE {InForce(t, "b.")} ORDER BY b.`{t.From}` DESC LIMIT {MaxRows}", conn);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                var from  = Unix(rows, 2);
                var until = Unix(rows, 3);
                var key   = Convert.ToString(rows.GetValue(0), CultureInfo.InvariantCulture) ?? "";
                bans.Add(new GameBan(
                    kind,
                    Target:    kind == GameBanKind.Address ? key : rows.IsDBNull(1) ? $"#{key}" : rows.GetString(1),
                    AccountId: kind == GameBanKind.Address ? 0 : Convert.ToInt64(rows.GetValue(0), CultureInfo.InvariantCulture),
                    From:      DateTimeOffset.FromUnixTimeSeconds(from).UtcDateTime,
                    Until:     until == from ? null : DateTimeOffset.FromUnixTimeSeconds(until).UtcDateTime,
                    By:        rows.IsDBNull(4) ? "" : rows.GetString(4),
                    Reason:    rows.IsDBNull(5) ? "" : rows.GetString(5)));
            }
        }
        catch (MySqlException e) when (e.Number is 1146 or 1054)
        {
            // A table this core lays out another way: its bans are not listed
        }
        return bans;
    }

    private static async Task InsertBanAsync(
        MySqlConnection conn, Realm realm, BanTable t, object key, TimeSpan? length, string reason, CancellationToken ct)
    {
        reason = Clean(reason, 200);
        await using var cmd = conn.CreateCommand();
        // Start and end are the database's own clock; an end equal to the start is how every core writes "for good"
        cmd.CommandText =
            $"INSERT INTO {Auth(realm, t.Name)} (`{t.Id}`, `{t.From}`, `{t.Until}`, `{t.By}`, `{t.Reason}`{(t.HasActive ? ", `active`" : "")}) " +
            $"VALUES (@key, UNIX_TIMESTAMP(), UNIX_TIMESTAMP() + @seconds, @by, @reason{(t.HasActive ? ", 1" : "")}) " +
            // The key is who and when: a ban lifted and made again within the same second takes the old row's place
            $"ON DUPLICATE KEY UPDATE `{t.Until}` = VALUES(`{t.Until}`), `{t.By}` = VALUES(`{t.By}`), `{t.Reason}` = VALUES(`{t.Reason}`)" +
            (t.HasActive ? ", `active` = 1" : "");
        cmd.Parameters.AddWithValue("@key",     key);
        cmd.Parameters.AddWithValue("@seconds", length is { } l ? (long)l.TotalSeconds : 0L);
        cmd.Parameters.AddWithValue("@by",      BannedBy);
        cmd.Parameters.AddWithValue("@reason",  reason.Length == 0 ? "no reason" : reason);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The ban counts now: switched on (where the table has the switch) and either for good or not yet over.</summary>
    private static string InForce(BanTable t, string prefix) =>
        (t.HasActive ? $"{prefix}`active` = 1 AND " : "") +
        $"({prefix}`{t.Until}` = {prefix}`{t.From}` OR {prefix}`{t.Until}` > UNIX_TIMESTAMP())";

    /// <summary>The table with its columns' names, or null when this core has no such table or one Trion cannot read.</summary>
    private async Task<BanTable?> BanTableAsync(MySqlConnection conn, Realm realm, string table, string idColumn, CancellationToken ct)
    {
        var columns = await ColumnsAsync(conn, realm.Login.AuthDatabase, table, ct);
        return BanColumns(table, idColumn, columns.Keys);
    }

    private static BanTable? BanColumns(string table, string idColumn, IEnumerable<string> columns)
    {
        var has = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
        string? Pick(params string[] names) => names.FirstOrDefault(has.Contains);

        // CMaNGOS numbers its bans in `id` and keeps the account in `account_id`
        var id     = idColumn == "id" ? Pick("account_id", "id") : Pick(idColumn);
        var from   = Pick("bandate", "banned_at");
        var until  = Pick("unbandate", "expires_at");
        var by     = Pick("bannedby", "banned_by");
        var reason = Pick("banreason", "reason");
        return id is null || from is null || until is null || by is null || reason is null
            ? null
            : new BanTable(table, id, from, until, by, reason, has.Contains("active"));
    }

    private static string? CheckLength(TimeSpan? length) =>
        length is not { } l                ? null
        : l < TimeSpan.FromMinutes(1)      ? "A ban lasts at least one minute."
        : l > LongestBan                   ? "A ban lasts ten years at most; choose \"For good\" for one that never ends."
        : null;

    /// <summary>The address in its normal form, or null when the text is not one address.</summary>
    public static string? CleanAddress(string? text)
    {
        text = (text ?? "").Trim();
        if (text.Length is 0 or > 45 || text.Contains('/') || text.Contains('%')) return null;
        if (!IPAddress.TryParse(text, out var ip)) return null;
        // "1.2" parses as an address too (0.0.1.2): only the full written form counts
        if (ip.AddressFamily == AddressFamily.InterNetwork && text.Count(c => c == '.') != 3) return null;
        return ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 ? ip.ToString() : null;
    }

    // -- Who is online ----------------------------------------------------------------------

    public Task<OnlinePlayers> GetOnlinePlayersAsync(string serverSlug, CancellationToken ct = default) => Guard(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        await using var conn = await ConnectAsync(realm.Login, ct);

        var columns    = await ColumnsAsync(conn, realm.Login.CharDatabase, "characters", ct);
        var hasLatency = columns.ContainsKey("latency");
        var answers    = await AnswersAsync(await WorldPortAsync(conn, realm, ct), ct);
        // The online flags stay set when a server was killed: they count only while it runs
        if (!answers || !columns.ContainsKey("online")) return new OnlinePlayers(answers, hasLatency, []);

        string Col(string c) => columns.ContainsKey(c) ? $"c.`{c}`" : "0";
        var players = new List<OnlinePlayer>();
        try
        {
            await using var cmd = new MySqlCommand(
                $"SELECT c.name, {Col("race")}, {Col("class")}, {Col("level")}, a.username, {Col("map")}, {Col("zone")}, " +
                $"{(hasLatency ? "c.`latency`" : "NULL")} FROM {Chars(realm, "characters")} c " +
                $"LEFT JOIN {Auth(realm, "account")} a ON a.id = c.account WHERE c.online = 1 ORDER BY c.name LIMIT {MaxRows}", conn);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
                players.Add(new OnlinePlayer(
                    rows.GetString(0), Number(rows, 1), Number(rows, 2), Number(rows, 3),
                    rows.IsDBNull(4) ? "" : rows.GetString(4), Number(rows, 5), Number(rows, 6),
                    rows.IsDBNull(7) ? null : Number(rows, 7)));
        }
        catch (MySqlException e) when (e.Number is 1146 or 1049 or 1054)
        {
            // No characters database yet, or a layout Trion does not know
        }
        return new OnlinePlayers(answers, hasLatency, players);
    });

    private static async Task<int> WorldPortAsync(MySqlConnection conn, Realm realm, CancellationToken ct)
    {
        try
        {
            await using var cmd = new MySqlCommand($"SELECT port FROM {Auth(realm, "realmlist")} ORDER BY id LIMIT 1", conn);
            return await cmd.ExecuteScalarAsync(ct) is { } port and not DBNull ? Convert.ToInt32(port, CultureInfo.InvariantCulture) : 8085;
        }
        catch (MySqlException)
        {
            return 8085;
        }
    }

    // -- Tickets ----------------------------------------------------------------------------

    /// <summary>The tables of TrinityCore master and its forks, by the kind this module calls them.</summary>
    private static readonly (string Kind, string Table)[] SplitTicketTables =
        [("bug", "gm_bug"), ("complaint", "gm_complaint"), ("suggestion", "gm_suggestion")];

    public Task<GameTickets> GetTicketsAsync(string serverSlug, bool includeClosed, CancellationToken ct = default) => Guard(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        await using var conn = await ConnectAsync(realm.Login, ct);
        var canChange = !await AnswersAsync(await WorldPortAsync(conn, realm, ct), ct);
        var tickets   = new List<GameTicket>();
        var supported = false;

        // AzerothCore and TrinityCore 3.3.5: one table, the player's name in it
        var one = await ColumnsAsync(conn, realm.Login.CharDatabase, "gm_ticket", ct);
        if (one.ContainsKey("description") && one.ContainsKey("closedBy"))
        {
            supported = true;
            var open     = OpenCondition(one, "t.");
            var name     = one.ContainsKey("name") ? "t.`name`" : "''";
            var comment  = one.ContainsKey("comment") ? "t.`comment`" : "''";
            var response = one.ContainsKey("response") ? "t.`response`" : "''";
            var created  = one.ContainsKey("createTime") ? "t.`createTime`" : "0";
            await ReadTicketsAsync(conn, tickets, "ticket",
                $"SELECT t.id, {name}, t.`description`, {created}, ({open}), {comment}, {response} FROM {Chars(realm, "gm_ticket")} t " +
                $"{(includeClosed ? "" : $"WHERE {open}")} ORDER BY t.id DESC LIMIT {MaxRows}", ct);
        }

        // TrinityCore master and its forks: three tables, the player by guid
        foreach (var (kind, table) in SplitTicketTables)
        {
            var columns = await ColumnsAsync(conn, realm.Login.CharDatabase, table, ct);
            if (!columns.ContainsKey("note") || !columns.ContainsKey("closedBy")) continue;
            supported = true;
            var open    = OpenCondition(columns, "t.");
            var comment = columns.ContainsKey("comment") ? "t.`comment`" : "''";
            var created = columns.ContainsKey("createTime") ? "t.`createTime`" : "0";
            await ReadTicketsAsync(conn, tickets, kind,
                $"SELECT t.id, c.name, t.`note`, {created}, ({open}), {comment}, '' FROM {Chars(realm, table)} t " +
                $"LEFT JOIN {Chars(realm, "characters")} c ON c.guid = t.playerGuid " +
                $"{(includeClosed ? "" : $"WHERE {open}")} ORDER BY t.id DESC LIMIT {MaxRows}", ct);
        }

        return new GameTickets(supported, canChange,
            tickets.OrderByDescending(t => t.Created ?? DateTime.MinValue).ThenByDescending(t => t.Id).Take(MaxRows).ToList());
    });

    public Task<GameResult> CloseTicketAsync(string serverSlug, string kind, long id, CancellationToken ct = default) =>
        ChangeTicketAsync(serverSlug, kind, id, delete: false, ct);

    public Task<GameResult> DeleteTicketAsync(string serverSlug, string kind, long id, CancellationToken ct = default) =>
        ChangeTicketAsync(serverSlug, kind, id, delete: true, ct);

    private Task<GameResult> ChangeTicketAsync(string serverSlug, string kind, long id, bool delete, CancellationToken ct) => Guard(async () =>
    {
        // Only the tables named here: the kind never becomes part of a statement by itself
        string? table = kind == "ticket" ? "gm_ticket" : SplitTicketTables.FirstOrDefault(t => t.Kind == kind).Table;
        if (table is null) return GameResult.Fail("That kind of ticket is not known.");

        var realm = await RealmAsync(serverSlug, ct);
        await using var conn = await ConnectAsync(realm.Login, ct);
        if (await AnswersAsync(await WorldPortAsync(conn, realm, ct), ct))
            return GameResult.Fail("Stop the world server first: while it runs it keeps the tickets in memory and writes its own copy back.");

        var columns = await ColumnsAsync(conn, realm.Login.CharDatabase, table, ct);
        if (!columns.TryGetValue("closedBy", out var closedByType))
            return GameResult.Fail("This server keeps its tickets in a table Trion does not know.");

        int changed;
        if (delete)
            changed = await ExecuteAsync(conn, $"DELETE FROM {Chars(realm, table)} WHERE id = @v", id, ct);
        else
        {
            // "Closed by the console", as the servers' own command writes it: -1, or 1 where the column takes no minus.
            // AzerothCore also keeps the state in `type` (0 open, 1 closed)
            var closedBy = closedByType.Contains("unsigned", StringComparison.OrdinalIgnoreCase) ? "1" : "-1";
            var type     = columns.ContainsKey("type") && table == "gm_ticket" ? ", `type` = 1" : "";
            changed = await ExecuteAsync(conn,
                $"UPDATE {Chars(realm, table)} SET `closedBy` = {closedBy}{type} WHERE id = @v AND {OpenCondition(columns, "")}", id, ct);
        }
        return changed > 0 ? GameResult.Done() : GameResult.Fail(delete ? "That ticket is no longer there." : "That ticket is closed already or no longer there.");
    });

    private static string OpenCondition(IReadOnlyDictionary<string, string> columns, string prefix) =>
        $"{prefix}`closedBy` = 0" + (columns.ContainsKey("type") && columns.ContainsKey("description") ? $" AND {prefix}`type` = 0" : "");

    private static async Task ReadTicketsAsync(MySqlConnection conn, List<GameTicket> into, string kind, string sql, CancellationToken ct)
    {
        try
        {
            await using var cmd  = new MySqlCommand(sql, conn);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                var created = Unix(rows, 3);
                into.Add(new GameTicket(
                    kind, Convert.ToInt64(rows.GetValue(0), CultureInfo.InvariantCulture),
                    rows.IsDBNull(1) ? "" : rows.GetString(1), rows.IsDBNull(2) ? "" : rows.GetString(2),
                    created > 100_000_000 ? DateTimeOffset.FromUnixTimeSeconds(created).UtcDateTime : null,
                    Number(rows, 4) != 0, rows.IsDBNull(5) ? "" : rows.GetString(5), rows.IsDBNull(6) ? "" : rows.GetString(6)));
            }
        }
        catch (MySqlException e) when (e.Number is 1146 or 1049 or 1054)
        {
            // A layout Trion does not know: this table's tickets are not listed
        }
    }

    // -- Helpers ----------------------------------------------------------------------------

    /// <summary>A table's columns with their types ("int unsigned"); empty when there is no such table. Kept for a minute.</summary>
    private Task<IReadOnlyDictionary<string, string>> ColumnsAsync(MySqlConnection conn, string database, string table, CancellationToken ct) =>
        CachedAsync<IReadOnlyDictionary<string, string>>($"columns:{database}.{table}", TimeSpan.FromMinutes(1), async () =>
        {
            var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await using var cmd = new MySqlCommand(
                "SELECT COLUMN_NAME, COLUMN_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @table", conn);
            cmd.Parameters.AddWithValue("@db",    database);
            cmd.Parameters.AddWithValue("@table", table);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct)) columns[rows.GetString(0)] = rows.GetString(1);
            return columns;
        });

    private static async Task<long> ScalarOrZeroAsync(MySqlConnection conn, string sql, object value, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@v", value);
        return await cmd.ExecuteScalarAsync(ct) is { } found and not DBNull ? Convert.ToInt64(found, CultureInfo.InvariantCulture) : 0;
    }

    private static async Task<int> ExecuteAsync(MySqlConnection conn, string sql, object value, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@v", value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static long Unix(MySqlDataReader rows, int i) =>
        rows.IsDBNull(i) ? 0 : Math.Clamp(Convert.ToInt64(rows.GetValue(i), CultureInfo.InvariantCulture), 0, 253_402_300_799);

    /// <summary>One line of text without control characters, cut to what the column takes.</summary>
    private static string Clean(string? text, int max)
    {
        var clean = new string((text ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..max];
    }
}
