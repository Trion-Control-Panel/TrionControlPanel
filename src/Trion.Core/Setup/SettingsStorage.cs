using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using MySqlConnector;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Database;

namespace Trion.Core.Setup;

/// <summary>Where Trion keeps its settings, as written in trion-db.json.</summary>
/// <param name="DatabaseType">"mysql" or "sqlite".</param>
/// <param name="ConnectionString">The MySQL connection (Trion's own database and user).</param>
/// <param name="Managed">True when it is the MySQL Trion installed and runs itself.</param>
public sealed record SettingsStorageConfig(string DatabaseType, string? ConnectionString, bool Managed = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsMySql => DatabaseType == "mysql" && !string.IsNullOrWhiteSpace(ConnectionString);
}

/// <summary>
/// Trion's settings live in MySQL by default (it needs MySQL for the repacks anyway), or in
/// SQLite (settings.db). trion-db.json in Trion's data folder (<see cref="TrionPaths"/>) says which; without it, SQLite.
/// This class reads and writes that file, gives Trion its own database and user in a MySQL
/// it has admin rights on, copies the settings from SQLite, and at startup brings up the
/// MySQL the settings live in (Windows: Trion's portable MySQL is a child process, started
/// here before anything reads a setting; Linux: a systemd service, waited for).
/// </summary>
public static class SettingsStorage
{
    public const string DatabaseName = "trion";
    public const string UserName     = "trion";
    private const int   Port         = 3306;

    public static string ConfigPath => TrionPaths.Data("trion-db.json");

    // -- trion-db.json ---------------------------------------------------------------------

    public static SettingsStorageConfig Read()
    {
        if (!File.Exists(ConfigPath)) return new("sqlite", null);
        using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
        var root = doc.RootElement;
        return new(
            root.TryGetProperty("DatabaseType", out var t) ? t.GetString() ?? "sqlite" : "sqlite",
            root.TryGetProperty("ConnectionString", out var c) ? c.GetString() : null,
            root.TryGetProperty("Managed", out var m) && m.ValueKind == JsonValueKind.True);
    }

    /// <summary>Writes trion-db.json; it holds a password, so on Linux only Trion's user can read it.</summary>
    public static void Write(SettingsStorageConfig config)
    {
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        var tmp  = ConfigPath + ".tmp";
        File.WriteAllText(tmp, json);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, ConfigPath, overwrite: true);
    }

    // -- Trion's database and user ------------------------------------------------------------

    /// <summary>
    /// The admin login of the MySQL Trion manages: the one Trion stored when it installed it
    /// (mysql:admin_user / mysql:admin_password), else the first-run logins of the portable
    /// MySQL and of a system MySQL Trion set up (<see cref="MySqlInitSql"/>). Null when none works.
    /// </summary>
    public static async Task<string?> FindAdminConnectionAsync(ISettingsRepository settings, CancellationToken ct = default)
    {
        var user = await settings.GetAsync<string>("mysql:admin_user", ct);
        var pass = await settings.GetAsync<string>("mysql:admin_password", ct);

        var candidates = new List<(string User, string Password)>();
        if (!string.IsNullOrEmpty(pass)) candidates.Add((string.IsNullOrWhiteSpace(user) ? "root" : user, pass));
        candidates.Add(("root", MySqlInitSql.RootPassword));
        candidates.Add(("root", MySqlInitSql.SystemRootPassword));

        foreach (var (u, p) in candidates)
        {
            var cs = Connection(u, p, database: null);
            try
            {
                await using var conn = new MySqlConnection(cs);
                await conn.OpenAsync(ct);
                return cs;
            }
            catch (MySqlException) { /* next login */ }
        }
        return null;
    }

    /// <summary>
    /// Creates (or reuses) the database "trion" and a user "trion" that may only use it, with a
    /// new random password, and returns the connection string for that user. Runs the
    /// settings migrations in it.
    /// </summary>
    public static async Task<string> ProvisionAsync(string adminConnectionString, CancellationToken ct = default)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        await using (var admin = new MySqlConnection(adminConnectionString))
        {
            await admin.OpenAsync(ct);
            // Both host names: TCP to 127.0.0.1 is not 'localhost' when MySQL skips name resolution
            var sql = $"""
                CREATE DATABASE IF NOT EXISTS `{DatabaseName}` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;
                CREATE USER IF NOT EXISTS '{UserName}'@'localhost' IDENTIFIED BY '{password}';
                CREATE USER IF NOT EXISTS '{UserName}'@'127.0.0.1' IDENTIFIED BY '{password}';
                ALTER USER '{UserName}'@'localhost' IDENTIFIED BY '{password}';
                ALTER USER '{UserName}'@'127.0.0.1' IDENTIFIED BY '{password}';
                GRANT ALL PRIVILEGES ON `{DatabaseName}`.* TO '{UserName}'@'localhost';
                GRANT ALL PRIVILEGES ON `{DatabaseName}`.* TO '{UserName}'@'127.0.0.1';
                FLUSH PRIVILEGES;
                """;
            await using var cmd = new MySqlCommand(sql, admin);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var cs = Connection(UserName, password, DatabaseName);
        await using (var conn = new MySqlConnection(cs))
        {
            await conn.OpenAsync(ct);
            await MySqlSettingsMigrations.RunAsync(conn);
        }
        return cs;
    }

    /// <summary>
    /// Gives MySQL's administrator (root) a new random password and returns it. Setup shows it
    /// once; Trion stores it as mysql:admin_password for the repacks' databases. Replaces the
    /// fixed password the portable MySQL starts with.
    /// </summary>
    public static async Task<string> SetRootPasswordAsync(string adminConnectionString, CancellationToken ct = default)
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        await using var admin = new MySqlConnection(adminConnectionString);
        await admin.OpenAsync(ct);
        var sql = $"""
            ALTER USER 'root'@'localhost' IDENTIFIED BY '{password}';
            ALTER USER IF EXISTS 'root'@'127.0.0.1' IDENTIFIED BY '{password}';
            ALTER USER IF EXISTS 'root'@'::1' IDENTIFIED BY '{password}';
            FLUSH PRIVILEGES;
            """;
        await using var cmd = new MySqlCommand(sql, admin);
        await cmd.ExecuteNonQueryAsync(ct);
        return password;
    }

    /// <summary>Copies every setting from <paramref name="source"/> into <paramref name="target"/>, as stored.</summary>
    public static async Task<int> CopyAllAsync(Settings.SettingsRepository source, MySqlSettingsRepository target, CancellationToken ct = default)
    {
        var all = await source.GetAllRawAsync(ct);
        foreach (var (key, json) in all)
            await target.SetRawAsync(key, json, ct);
        return all.Count;
    }

    // -- Startup ------------------------------------------------------------------------------

    /// <summary>
    /// Before the settings are read: makes sure their MySQL answers. Starts Trion's portable
    /// MySQL on Windows when it is the managed one and not running, then waits until it
    /// accepts the settings login (MySQL as a service may still be starting after a reboot).
    /// Throws with a clear message when it does not come up.
    /// </summary>
    public static async Task WaitUntilReachableAsync(SettingsStorageConfig config, Action<string> log, TimeSpan timeout)
    {
        if (config.Managed && OperatingSystem.IsWindows() && !PortAnswers())
            StartPortableMySql(log);

        var until = DateTime.UtcNow + timeout;
        Exception? last = null;
        while (DateTime.UtcNow < until)
        {
            try
            {
                await using var conn = new MySqlConnection(config.ConnectionString);
                await conn.OpenAsync();
                await MySqlSettingsMigrations.RunAsync(conn);
                return;
            }
            catch (Exception e) when (e is MySqlException or SocketException or InvalidOperationException)
            {
                last = e;
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
        throw new InvalidOperationException(
            $"Trion's settings are in MySQL, but MySQL did not answer within {timeout.TotalSeconds:0} s ({last?.Message}). " +
            (OperatingSystem.IsWindows()
                ? "Check database\\ next to Trion (its log is in logs\\database)."
                : "Start it (sudo systemctl start mysql, or mysqld on Fedora/RHEL/Arch) and restart Trion."), last);
    }

    /// <summary>The portable mysqld this class started during startup, for MySqlSetupService to take over.</summary>
    public static int? StartedPortablePid { get; private set; }

    private static void StartPortableMySql(Action<string> log)
    {
        var dir    = AppDomain.CurrentDomain.BaseDirectory;
        var mysqld = Path.Combine(dir, "database", "bin", "mysqld.exe");
        var ini    = Path.Combine(dir, "my.ini");
        if (!File.Exists(mysqld) || !File.Exists(ini))
        {
            log($"Trion's MySQL is not installed ({mysqld}); the settings cannot be read.");
            return;
        }
        // The same command MySqlSetupService.StartAsync uses (hidden window, no built-in monitor)
        var proc = Process.Start(new ProcessStartInfo
        {
            FileName        = mysqld,
            Arguments       = $"--defaults-file=\"{ini}\" --no-monitor",
            UseShellExecute = false,
            CreateNoWindow  = true,
        });
        StartedPortablePid = proc?.Id;
        log($"Started Trion's MySQL for the settings (PID {proc?.Id}).");
    }

    private static bool PortAnswers()
    {
        try
        {
            using var tcp = new TcpClient();
            return tcp.ConnectAsync("127.0.0.1", Port).Wait(TimeSpan.FromSeconds(1)) && tcp.Connected;
        }
        catch (Exception e) when (e is SocketException or AggregateException) { return false; }
    }

    private static string Connection(string user, string password, string? database) =>
        new MySqlConnectionStringBuilder
        {
            Server            = "127.0.0.1",
            Port              = Port,
            UserID            = user,
            Password          = password,
            Database          = database ?? "",
            ConnectionTimeout = 10,
        }.ConnectionString;
}
