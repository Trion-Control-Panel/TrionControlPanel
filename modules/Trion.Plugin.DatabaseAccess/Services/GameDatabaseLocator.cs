using System.Text.Json;
using System.Text.RegularExpressions;

namespace Trion.Plugin.DatabaseAccess.Services;

/// <summary>Where a game server keeps its accounts and characters, and the login it uses itself. An empty
/// <see cref="User"/> means Trion's own MySQL admin login is used.</summary>
public sealed record GameDatabaseLogin(string Host, int Port, string User, string Password, string AuthDatabase, string CharDatabase);

/// <summary>
/// Finds a server's databases from what is in its install folder: <c>repack-manifest.json</c> (repacks from
/// the catalog), else the servers' own configuration (<c>LoginDatabaseInfo = "host;port;user;password;name"</c>,
/// vMaNGOS <c>LoginDatabase.Info</c>), which is what custom and self-built servers have.
/// </summary>
public static partial class GameDatabaseLocator
{
    [GeneratedRegex(@"\A[A-Za-z0-9_]{1,64}\z")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"^\s*(Login|Character)Database\.?Info\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex InfoLine();

    public static bool IsSafeName(string? name) => name is not null && SafeName().IsMatch(name);

    /// <param name="mySqlPort">The port of the MySQL on this machine (Trion's own login's), used wherever the
    /// folder names none that counts.</param>
    public static GameDatabaseLogin? FromInstall(string installDirectory, int mySqlPort)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(installDirectory)) return null;

        var config = new Lazy<GameDatabaseLogin?>(() => FromConfig(ConfigFiles(installDirectory).SelectMany(ReadLines), mySqlPort));

        if (ReadManifest(installDirectory) is { } m)
        {
            // A package built for a core with no database names set has them empty in its manifest, while its
            // configuration files name the databases the servers open
            var auth  = m.AuthDatabase.Length > 0 ? m.AuthDatabase : config.Value?.AuthDatabase;
            var chars = m.CharDatabase.Length > 0 ? m.CharDatabase : config.Value?.CharDatabase;
            // The manifest names the build machine's MySQL port; this machine's is the one that counts
            if (IsSafeName(auth) && IsSafeName(chars))
                return new GameDatabaseLogin(Host(m.DbHost), mySqlPort, m.DbUser.Trim(), m.DbPass, auth!, chars!);
        }

        return config.Value;
    }

    /// <summary>The login and character database lines of the servers' configuration files.</summary>
    public static GameDatabaseLogin? FromConfig(IEnumerable<string> lines, int mySqlPort = 3306)
    {
        string[]? login = null, chars = null;
        foreach (var line in lines)
        {
            if (InfoLine().Match(line) is not { Success: true } m) continue;
            var parts = m.Groups[2].Value.Split(';');
            if (parts.Length < 5 || !IsSafeName(parts[4])) continue;
            if (m.Groups[1].Value.Equals("Login", StringComparison.OrdinalIgnoreCase)) login ??= parts;
            else chars ??= parts;
            if (login is not null && chars is not null) break;
        }
        if (login is null || chars is null) return null;
        // A socket path or pipe name instead of a port: the server is on this machine, on MySQL's port
        var port = int.TryParse(login[1], out var p) && p is > 0 and <= 65535 ? p : mySqlPort;
        return new GameDatabaseLogin(Host(login[0]), port, login[2], login[3], login[4], chars[4]);
    }

    private sealed record Manifest(string DbHost, string DbUser, string DbPass, string AuthDatabase, string CharDatabase);

    // repack-manifest.json, written by the build service into every repack: only its database fields
    private static Manifest? ReadManifest(string installDirectory)
    {
        var path = Path.Combine(installDirectory, "repack-manifest.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            string Text(string key, string missing = "") =>
                json.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? missing : missing;
            return new Manifest(Text("dbHost", "127.0.0.1"), Text("dbUser"), Text("dbPass"), Text("authDatabase"), Text("charDatabase"));
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Host(string? host) =>
        string.IsNullOrWhiteSpace(host) || host.Trim() is "." or "localhost" ? "127.0.0.1" : host.Trim();

    // The folder, and up to two folders below it (etc/, configs/, bin/etc/); the world server's file first
    private static IEnumerable<string> ConfigFiles(string root)
    {
        var found = new List<string>();
        void Scan(string dir, int depth)
        {
            try
            {
                found.AddRange(Directory.EnumerateFiles(dir, "*.conf"));
                if (depth < 2)
                    foreach (var sub in Directory.EnumerateDirectories(dir).Take(40)) Scan(sub, depth + 1);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        Scan(root, 0);
        return found.OrderBy(f => Path.GetFileName(f).ToLowerInvariant() is "worldserver.conf" or "mangosd.conf" ? 0 : 1)
                    .ThenBy(f => f.Length).Take(20);
    }

    private static IEnumerable<string> ReadLines(string file)
    {
        try { return File.ReadAllLines(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }
}
