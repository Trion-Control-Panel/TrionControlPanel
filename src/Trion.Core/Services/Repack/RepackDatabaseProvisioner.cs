using MySqlConnector;
using Trion.Core.Abstractions.Settings;

namespace Trion.Core.Services.Repack;

/// <summary>
/// Creates, clears and drops the MySQL databases (and the emulator's DB user) a repack
/// declares in its repack-manifest.json, using the admin credentials stored under
/// <c>mysql:admin_user</c> / <c>mysql:admin_password</c>. Shared by
/// <see cref="RepackInstaller"/> (create on install) and <see cref="RepackManager"/>
/// (clear / drop) -- mirrors Trion.Desktop's EmulatorInstallerService.
/// </summary>
public sealed class RepackDatabaseProvisioner
{
    private static readonly System.Text.RegularExpressions.Regex SafeName     = new(@"\A[A-Za-z0-9_]{1,64}\z");
    private static readonly System.Text.RegularExpressions.Regex SafeUser     = new(@"\A[A-Za-z0-9_]{1,32}\z");
    private static readonly System.Text.RegularExpressions.Regex SafePassword = new(@"\A[^'""\\`\x00-\x1f]{1,128}\z");

    private readonly ISettingsRepository _settings;

    public RepackDatabaseProvisioner(ISettingsRepository settings) => _settings = settings;

    /// <summary>CREATE DATABASE IF NOT EXISTS for each database, then grants the manifest's user.</summary>
    public Task<(bool Success, string Message)> CreateAsync(RepackManifest manifest, CancellationToken ct = default) =>
        RunAsync(manifest, dropFirst: false, recreate: true, ct);

    /// <summary>Drops and recreates each database (all data lost), then re-grants the manifest's user.</summary>
    public Task<(bool Success, string Message)> ClearAsync(RepackManifest manifest, CancellationToken ct = default) =>
        RunAsync(manifest, dropFirst: true, recreate: true, ct);

    /// <summary>Drops each database. The DB user is left in place (other repacks may share it).</summary>
    public Task<(bool Success, string Message)> DropAsync(RepackManifest manifest, CancellationToken ct = default) =>
        RunAsync(manifest, dropFirst: true, recreate: false, ct);

    private async Task<(bool Success, string Message)> RunAsync(
        RepackManifest manifest, bool dropFirst, bool recreate, CancellationToken ct)
    {
        var dbUser    = manifest.DbUser;
        var dbPass    = manifest.DbPass;
        var databases = manifest.AllDatabases().ToList();

        if (databases.Count == 0)
            return (false, "repack-manifest.json: no database names defined.");

        // The manifest is a file in the install folder: its values go into SQL run as MySQL's admin,
        // so only plain names pass, and the admin login is only ever used on this machine.
        if (databases.Any(d => !SafeName.IsMatch(d)))
            return (false, "repack-manifest.json: a database name has characters that are not allowed (letters, digits, _).");
        if (!string.IsNullOrWhiteSpace(dbUser) && !SafeUser.IsMatch(dbUser))
            return (false, "repack-manifest.json: the database user has characters that are not allowed (letters, digits, _).");
        if (!string.IsNullOrEmpty(dbPass) && !SafePassword.IsMatch(dbPass))
            return (false, "repack-manifest.json: the database password has characters that are not allowed (quotes, backslash).");
        if (!string.IsNullOrWhiteSpace(manifest.DbHost) && manifest.DbHost.Trim() is not ("127.0.0.1" or "localhost" or "::1"))
            return (false, "repack-manifest.json: the database must be on this machine (127.0.0.1).");

        try
        {
            await using var conn = await OpenAdminConnectionAsync(manifest, ct);

            foreach (var db in databases)
            {
                ct.ThrowIfCancellationRequested();
                if (dropFirst)
                    await ExecAsync(conn, $"DROP DATABASE IF EXISTS `{db}`;", ct);
                if (recreate)
                    await ExecAsync(conn,
                        $"CREATE DATABASE IF NOT EXISTS `{db}` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;", ct);
            }

            // Two accounts (127.0.0.1 and localhost) since MySQL treats them as distinct
            // and emulators may connect via either.
            if (recreate && !string.IsNullOrWhiteSpace(dbUser))
            {
                foreach (var host in new[] { "127.0.0.1", "localhost" })
                {
                    ct.ThrowIfCancellationRequested();
                    await ExecAsync(conn, $"CREATE USER IF NOT EXISTS '{dbUser}'@'{host}' IDENTIFIED BY '{dbPass}';", ct);
                    foreach (var db in databases)
                        await ExecAsync(conn, $"GRANT ALL PRIVILEGES ON `{db}`.* TO '{dbUser}'@'{host}';", ct);
                }

                await ExecAsync(conn, "FLUSH PRIVILEGES;", ct);
            }

            var list = string.Join(", ", databases);
            var verb = (dropFirst, recreate) switch
            {
                (false, _)    => "Created",
                (true, true)  => "Cleared and recreated",
                (true, false) => "Dropped",
            };
            return (true, $"{verb} {databases.Count} database(s): {list}.");
        }
        catch (MySqlException ex)
        {
            return (false, $"MySQL error {ex.Number}: {ex.Message}. Check the MySQL admin credentials.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"Could not connect to MySQL: {ex.Message}.");
        }
    }

    // -- Realm address -----------------------------------------------------------------

    /// <summary>The address and ports the repack's realms announce to game clients; null when it has no realm yet.</summary>
    public async Task<(string Address, IReadOnlyList<int> Ports)?> GetRealmAsync(RepackManifest manifest, CancellationToken ct = default)
    {
        if (!SafeName.IsMatch(manifest.AuthDatabase)) return null;
        await using var conn = await OpenAdminConnectionAsync(manifest, ct);
        await using var cmd  = new MySqlCommand($"SELECT address, port FROM `{manifest.AuthDatabase}`.realmlist ORDER BY id", conn);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        string? address = null;
        var ports = new List<int>();
        while (await rows.ReadAsync(ct))
        {
            address ??= rows.GetString(0);
            var port = Convert.ToInt32(rows.GetValue(1));
            if (port is >= 1 and <= 65535 && !ports.Contains(port)) ports.Add(port);
        }
        return address is null ? null : (address, ports);
    }

    /// <summary>
    /// Sets the address every realm of the repack announces. Game clients on the machine itself keep being sent
    /// to the realm's local address (127.0.0.1), which this leaves alone.
    /// </summary>
    public async Task<(bool Success, string Message, IReadOnlyList<int> Ports)> SetRealmAddressAsync(
        RepackManifest manifest, string address, CancellationToken ct = default)
    {
        if (!SafeName.IsMatch(manifest.AuthDatabase))
            return (false, "repack-manifest.json names no login database.", []);
        try
        {
            await using (var conn = await OpenAdminConnectionAsync(manifest, ct))
            await using (var cmd  = new MySqlCommand($"UPDATE `{manifest.AuthDatabase}`.realmlist SET address = @address", conn))
            {
                cmd.Parameters.AddWithValue("@address", address);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            var realm = await GetRealmAsync(manifest, ct);
            return realm is null
                ? (false, "The login database has no realm yet: start the servers once, so they fill their databases.", [])
                : (true, $"Realm address set to {address}.", realm.Value.Ports);
        }
        catch (MySqlException ex) when (ex.Number is 1146 or 1049)
        {
            return (false, "The login database is still empty: start the servers once, so they fill their databases.", []);
        }
        catch (MySqlException ex)
        {
            return (false, $"MySQL error {ex.Number}: {ex.Message}.", []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"Could not connect to MySQL: {ex.Message}.", []);
        }
    }

    private async Task<MySqlConnection> OpenAdminConnectionAsync(RepackManifest manifest, CancellationToken ct)
    {
        var (adminUser, adminPass) = await Trion.Core.Setup.LocalMySql.AdminLoginAsync(_settings, ct);
        var port      = int.TryParse(manifest.DbPort, out var p) ? p : 3306;

        var conn = new MySqlConnection(new MySqlConnectionStringBuilder
        {
            Server            = string.IsNullOrWhiteSpace(manifest.DbHost) ? "127.0.0.1" : manifest.DbHost,
            Port              = (uint)port,
            UserID            = adminUser,
            Password          = adminPass,
            ConnectionTimeout = 10,
        }.ConnectionString);

        await conn.OpenAsync(ct);
        return conn;
    }

    private static async Task ExecAsync(MySqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
