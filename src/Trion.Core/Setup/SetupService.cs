using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using MySqlConnector;
using Trion.Core.Abstractions.Services;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Database;
using Trion.Core.Settings;

namespace Trion.Core.Setup;

/// <summary>
/// Business logic for the first-run setup wizard.
/// Validates connections, creates accounts, and records completion.
/// </summary>
public sealed class SetupService
{
    private readonly ISettingsRepository    _settings;
    private readonly PhoenixIdentityService _phoenixIdentity;
    private readonly ISecretStore           _secrets;

    public SetupService(ISettingsRepository settings, PhoenixIdentityService phoenixIdentity, ISecretStore secrets)
    {
        _settings        = settings;
        _phoenixIdentity = phoenixIdentity;
        _secrets         = secrets;
    }

    // -- Setup state ------------------------------------------------------

    /// <summary>
    /// Returns true when setup has been completed (or a legacy bootstrap account exists).
    /// </summary>
    public async Task<bool> IsCompletedAsync(CancellationToken ct = default)
    {
        var flag = await _settings.GetAsync<bool?>(SetupKeys.Completed, ct);
        if (flag == true) return true;

        // Backward-compat: bootstrap account existed before wizard was added
        var legacy = await _settings.GetAsync<string>("bootstrap_username", ct);
        if (legacy is not null)
        {
            await _settings.SetAsync(SetupKeys.Completed, true, ct);
            return true;
        }

        return false;
    }

    // -- Connection validation --------------------------------------------

    /// <summary>
    /// Tries the connection string of "a server I already have" and returns the one setup will use. A string that
    /// names no database gets Trion's own (<see cref="SettingsStorage.DatabaseName"/>), created when it is missing:
    /// without one the connection opens fine and setup only fails at its end with MySQL's "No database selected".
    /// </summary>
    public async Task<(bool Ok, string? Error, string ConnectionString)> TestMySqlAsync(
        string connStr, CancellationToken ct = default)
    {
        if (await IsCompletedAsync(ct)) return (false, AlreadyCompleted, connStr);
        try
        {
            var builder = new MySqlConnectionStringBuilder(connStr);
            if (string.IsNullOrWhiteSpace(builder.Database))
            {
                await using (var admin = new MySqlConnection(builder.ConnectionString))
                {
                    await admin.OpenAsync(ct);
                    await using var create = new MySqlCommand(
                        $"CREATE DATABASE IF NOT EXISTS `{SettingsStorage.DatabaseName}` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;", admin);
                    await create.ExecuteNonQueryAsync(ct);
                }
                builder.Database = SettingsStorage.DatabaseName;
            }
            await using var conn = new MySqlConnection(builder.ConnectionString);
            await conn.OpenAsync(ct);
            return (true, null, builder.ConnectionString);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, connStr);
        }
    }

    public async Task<(bool Ok, string? Error)> ValidatePhoenixAccountAsync(
        string username, string password, EmulatorType emulatorType,
        string connStr, CancellationToken ct = default)
    {
        if (await IsCompletedAsync(ct)) return (false, AlreadyCompleted);
        try
        {
            await using var conn = new MySqlConnection(connStr);
            await conn.OpenAsync(ct);

            var hash = ComputeWowHash(username, password);

            var storedHash = await conn.QuerySingleOrDefaultAsync<string?>(
                "SELECT sha_pass_hash FROM account WHERE username = @u",
                new { u = username.ToUpperInvariant() });

            if (storedHash is null)
                return (false, "Account not found in the emulator database.");

            if (!storedHash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                return (false, "Invalid password.");

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Validates credentials against the Flying-Phoenix API. No emulator database
    /// connection is required. On success also stores the returned Phoenix API key
    /// and tier (<see cref="SetupKeys.PhoenixApiKey"/>/<see cref="SetupKeys.PhoenixApiTier"/>)
    /// so the Plugin Store step of the wizard can show tier-appropriate plugins
    /// immediately, without waiting for the first post-restart login.
    /// </summary>
    public async Task<PhoenixLoginResult> ValidatePhoenixApiAccountAsync(
        string username, string password, CancellationToken ct = default)
    {
        // A Phoenix sign-in stores that account as the linked one, which may sign in as owner:
        // after setup only a signed-in owner links an account, never the anonymous wizard
        if (await IsCompletedAsync(ct)) return PhoenixLoginResult.Fail(AlreadyCompleted);
        return await _phoenixIdentity.LoginAsync(username, password, ct);
    }

    /// <summary>Second step when <see cref="ValidatePhoenixApiAccountAsync"/> asked for a 2FA code.</summary>
    public async Task<PhoenixLoginResult> VerifyPhoenixTwoFactorAsync(
        string challengeToken, string code, CancellationToken ct = default)
    {
        if (await IsCompletedAsync(ct)) return PhoenixLoginResult.Fail(AlreadyCompleted);
        return await _phoenixIdentity.VerifyTwoFactorAsync(challengeToken, code, ct);
    }

    public async Task CompleteWithPhoenixApiAccountAsync(
        string username,
        bool useMySql, string? mysqlConnStr,
        CancellationToken ct = default)
    {
        await EnsureNotCompletedAsync(ct);
        // Store only the username -- no password hash.
        // Every login will re-verify live against the Phoenix API.
        await _settings.SetAsync("bootstrap_username",  username,      ct);
        await _settings.SetAsync(SetupKeys.AccountType, "phoenix_api", ct);

        await FinalizeOrUndoAsync(useMySql, mysqlConnStr, ct);
    }

    // -- Completion -------------------------------------------------------

    public async Task CompleteWithLocalAccountAsync(
        string username, string password,
        bool useMySql, string? mysqlConnStr,
        CancellationToken ct = default)
    {
        await EnsureNotCompletedAsync(ct);
        var hash = BCrypt.Net.BCrypt.HashPassword(password, workFactor: 12);

        await _settings.SetAsync("bootstrap_username",    username, ct);
        await _settings.SetAsync("bootstrap_password_hash", hash,   ct);
        await _settings.SetAsync(SetupKeys.AccountType,   "local",  ct);

        await FinalizeOrUndoAsync(useMySql, mysqlConnStr, ct);
    }

    public async Task CompleteWithPhoenixAccountAsync(
        string username, string password,
        EmulatorType emulatorType, string emulatorConnStr,
        bool useMySql, string? mysqlConnStr,
        CancellationToken ct = default)
    {
        await EnsureNotCompletedAsync(ct);
        // Store BCrypt of the Phoenix password -- user logs into panel with their game password.
        var hash = BCrypt.Net.BCrypt.HashPassword(password, workFactor: 12);

        await _settings.SetAsync("bootstrap_username",    username,                  ct);
        await _settings.SetAsync("bootstrap_password_hash", hash,                   ct);
        await _settings.SetAsync(SetupKeys.AccountType,   "phoenix",                ct);
        await _settings.SetAsync(SetupKeys.PhoenixType,   emulatorType.ToString(),  ct);
        await _settings.SetAsync(SetupKeys.PhoenixConn,   emulatorConnStr,          ct);

        await FinalizeOrUndoAsync(useMySql, mysqlConnStr, ct);
    }

    // -- Private helpers --------------------------------------------------

    // Setup runs once: afterwards it must never replace the owner account, even from a
    // setup page that was left open in a browser
    /// <summary>
    /// Set by the wizard when the MySQL connection is to the MySQL Trion installed (and on
    /// Windows starts) itself; written to trion-db.json so startup brings it up first.
    /// </summary>
    public bool ManagedMySql { get; set; }

    private const string AlreadyCompleted = "Setup has already been completed.";

    private async Task EnsureNotCompletedAsync(CancellationToken ct)
    {
        if (await IsCompletedAsync(ct))
            throw new InvalidOperationException(AlreadyCompleted);
    }

    // The owner account is saved before FinalizeAsync, and IsCompletedAsync counts a saved
    // owner as a finished setup (installs from before the Completed flag). So when finalizing
    // fails, the account goes again: otherwise a half-done setup could never be retried.
    private async Task FinalizeOrUndoAsync(bool useMySql, string? mysqlConnStr, CancellationToken ct)
    {
        try
        {
            await FinalizeAsync(useMySql, mysqlConnStr, ct);
        }
        catch
        {
            foreach (var key in new[] { "bootstrap_username", "bootstrap_password_hash",
                                        SetupKeys.AccountType, SetupKeys.PhoenixType, SetupKeys.PhoenixConn })
            {
                try { await _settings.DeleteAsync(key, CancellationToken.None); } catch { /* undo the rest */ }
            }
            throw;
        }
    }

    private async Task FinalizeAsync(bool useMySql, string? mysqlConnStr, CancellationToken ct)
    {
        // Generate the HMAC shared key used between Trion.Web and Trion.Agent.
        // Write it to the platform secrets file; also keep a backup in the secret store.
        var existingKey = await AgentKeyBackup.GetAsync(_settings, _secrets, ct);
        if (string.IsNullOrWhiteSpace(existingKey) && AgentSecretsFile.ReadKey() is { Length: > 0 } fileKey)
        {
            // The install script created the key before the agent started (Linux): keep it,
            // or the running agent would not accept Trion's commands until it restarts
            AgentKeyBackup.Set(_secrets, fileKey);
        }
        else if (string.IsNullOrWhiteSpace(existingKey))
        {
            var hmacKey = AgentSecretsFile.GenerateAndWrite();
            AgentKeyBackup.Set(_secrets, hmacKey);
        }
        else if (!AgentSecretsFile.Exists)
        {
            // Secrets file was deleted but key is still in DB — restore the file.
            AgentSecretsFile.Write(existingKey);
        }

        if (useMySql && !string.IsNullOrWhiteSpace(mysqlConnStr))
        {
            // Run MySQL migrations and seed the completed flag there before writing config.
            await using var conn = new MySqlConnection(mysqlConnStr);
            await conn.OpenAsync(ct);
            await MySqlSettingsMigrations.RunAsync(conn);

            await _settings.SetAsync(SetupKeys.DbType,    "mysql",     ct);
            await _settings.SetAsync(SetupKeys.DbConnStr, mysqlConnStr, ct);

            // Everything setup stored so far (account, MySQL admin login, Phoenix identity...)
            var mysqlRepo = new MySqlSettingsRepository(mysqlConnStr);
            if (_settings is SettingsRepository sqlite)
                await SettingsStorage.CopyAllAsync(sqlite, mysqlRepo, ct);
            else
                await CopySettingsToMySqlAsync(mysqlRepo, ct);
            await mysqlRepo.SetAsync(SetupKeys.Completed, true, ct);

            SettingsStorage.Write(new SettingsStorageConfig("mysql", mysqlConnStr, ManagedMySql));
        }
        else
        {
            await _settings.SetAsync(SetupKeys.DbType, "sqlite", ct);
        }

        await _settings.SetAsync(SetupKeys.Completed, true, ct);
    }

    /// <summary>Copies bootstrap + setup keys from SQLite to MySQL after switching.</summary>
    private async Task CopySettingsToMySqlAsync(ISettingsRepository target, CancellationToken ct)
    {
        var keysToMigrate = new[]
        {
            "bootstrap_username", "bootstrap_password_hash",
            SetupKeys.AccountType, SetupKeys.PhoenixType, SetupKeys.PhoenixConn,
            SetupKeys.DbType, SetupKeys.DbConnStr,
            SetupKeys.PhoenixApiTier, SetupKeys.PhoenixAccountUsername,
            SetupKeys.InstallUuid,                              // the API key itself is in ISecretStore
        };

        foreach (var key in keysToMigrate)
        {
            var value = await _settings.GetAsync<string>(key, ct);
            if (value is not null)
                await target.SetAsync(key, value, ct);
        }
    }

    private static string ComputeWowHash(string username, string password)
    {
        var input = $"{username.ToUpperInvariant()}:{password.ToUpperInvariant()}";
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes);
    }

    // -- DTOs -----------------------------------------------------------------

}
