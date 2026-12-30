using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using Trion.Plugins.Sdk.Database;

namespace Trion.Core.Database.Accounts;

/// <summary>Connection to an emulator auth database plus the schema it uses.</summary>
public sealed record AuthDbConnection(
    string     Host,
    int        Port,
    string     User,
    string     Password,
    string     Database,
    AuthSchema Schema,
    bool       ModernAccess = false)
{
    /// <summary>
    /// The layout an emulator's auth database has: ArgusCore has TrinityCore's Battle.net tables, vMaNGOS CMaNGOS'
    /// hex v/s, and TrinityCore 3.3.5 today AzerothCore's salt/verifier (with <see cref="ModernAccess"/> for its
    /// account_access columns AccountID / SecurityLevel).
    /// </summary>
    public static AuthSchema Layout(AuthSchema schema) => schema switch
    {
        AuthSchema.ArgusCore   => AuthSchema.TrinityCoreBnet,
        AuthSchema.VMaNGOS     => AuthSchema.CMaNGOS,
        AuthSchema.TrinityCore => AuthSchema.AzerothCore,
        _                      => schema,
    };

    internal string ConnectionString(string? databaseOverride = null) =>
        new MySqlConnectionStringBuilder
        {
            Server             = Host,
            Port               = Port is > 0 and <= 65535 ? (uint)Port : 3306u,
            UserID             = User,
            Password           = Password,
            Database           = databaseOverride ?? Database,
            ConnectionTimeout  = 10,
            AllowUserVariables = true,
        }.ConnectionString;
}

/// <summary>
/// Realmlist and account management on an emulator auth database, for all five
/// supported schemas (see <see cref="AuthSchema"/>). Shared by Trion.Desktop's
/// DatabaseService and Trion.Web's database-editor plugin adapter.
/// All SQL lives in <see cref="AuthDbQueries"/>; hashing in <see cref="Srp6"/>.
/// </summary>
public sealed class EmulatorAuthDatabase
{
    // -- Connectivity ----------------------------------------------------------

    public async Task<DbConnectionTest> TestConnectionAsync(AuthDbConnection db, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await using var conn = new MySqlConnection(db.ConnectionString("information_schema"));
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = AuthDbQueries.Ping;
            await cmd.ExecuteScalarAsync(ct);
            sw.Stop();
            return new DbConnectionTest(true, $"Connected  ({sw.ElapsedMilliseconds} ms)", sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DbConnectionTest(false, ex.Message, sw.Elapsed);
        }
    }

    // -- Realmlist -------------------------------------------------------------

    public async Task<IReadOnlyList<RealmInfo>> GetRealmsAsync(AuthDbConnection db, CancellationToken ct = default)
    {
        var sql    = db.Schema == AuthSchema.CMaNGOS ? AuthDbQueries.GetRealmsCmangos : AuthDbQueries.GetRealms;
        var result = new List<RealmInfo>();

        await using var conn = await OpenAsync(db, ct);
        await using var cmd  = conn.CreateCommand();
        cmd.CommandText = sql;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new RealmInfo(
                Id:              reader.GetInt32("id"),
                Name:            reader.GetString("name"),
                Address:         reader.GetString("address"),
                LocalAddress:    reader.IsDBNull(reader.GetOrdinal("localAddress"))
                                     ? string.Empty : reader.GetString("localAddress"),
                LocalSubnetMask: reader.IsDBNull(reader.GetOrdinal("localSubnetMask"))
                                     ? "255.255.255.0" : reader.GetString("localSubnetMask"),
                Port:            reader.GetInt32("port"),
                GameBuild:       reader.GetInt32("gamebuild")));
        }

        return result;
    }

    public Task<DbResult> SaveRealmAsync(AuthDbConnection db, RealmInfo realm, CancellationToken ct = default) =>
        ExecuteAsync(db, db.Schema == AuthSchema.CMaNGOS ? AuthDbQueries.SaveRealmCmangos : AuthDbQueries.SaveRealm,
            cmd => { AddRealmParameters(cmd, realm); cmd.Parameters.AddWithValue("@Id", realm.Id); }, ct);

    public Task<DbResult> CreateRealmAsync(AuthDbConnection db, RealmInfo realm, CancellationToken ct = default) =>
        ExecuteAsync(db, db.Schema == AuthSchema.CMaNGOS ? AuthDbQueries.CreateRealmCmangos : AuthDbQueries.CreateRealm,
            cmd => AddRealmParameters(cmd, realm), ct);

    public Task<DbResult> DeleteRealmAsync(AuthDbConnection db, int realmId, CancellationToken ct = default) =>
        ExecuteAsync(db, AuthDbQueries.DeleteRealm,
            cmd => cmd.Parameters.AddWithValue("@Id", realmId), ct);

    public Task<DbResult> UpdateRealmAddressAsync(
        AuthDbConnection db, int realmId, string address, CancellationToken ct = default) =>
        ExecuteAsync(db, AuthDbQueries.UpdateRealmAddress, cmd =>
        {
            cmd.Parameters.AddWithValue("@Address", address);
            cmd.Parameters.AddWithValue("@Id",      realmId);
        }, ct);

    // -- Accounts ----------------------------------------------------------------

    public async Task<DbResult> CreateAccountAsync(
        AuthDbConnection db, string username, string password, string email, int expansion,
        CancellationToken ct = default)
    {
        if (username.Length > 16) return DbResult.Fail("Username too long (max 16 chars).");
        // TC4 BNet passwords have no 16-char limit; the game account password is auto-truncated.
        var schema = db.Schema;
        if (password.Length > 16 && schema != AuthSchema.TrinityCoreBnet)
            return DbResult.Fail("Password too long (max 16 chars).");
        if (email.Length > 64) return DbResult.Fail("Email too long (max 64 chars).");

        try
        {
            await using var conn = await OpenAsync(db, ct);

            // TrinityCore 4.x uses a two-table BattleNet system -- handled separately below.
            if (schema == AuthSchema.TrinityCoreBnet)
                return await CreateTc4AccountAsync(conn, password, email, ct);

            if (await UsernameExistsAsync(conn, username, ct))
                return DbResult.Fail($"Account '{username}' already exists.");
            if (await EmailExistsAsync(conn, email, ct))
                return DbResult.Fail($"Email '{email}' is already registered.");

            await using var cmd = conn.CreateCommand();

            switch (schema)
            {
                case AuthSchema.AzerothCore:
                {
                    byte[] salt     = Srp6.GenerateSalt();
                    byte[] verifier = Srp6.LegacySha1.CreateVerifier(username, password, salt);
                    cmd.CommandText = AuthDbQueries.CreateAccountAzerothCore;
                    cmd.Parameters.AddWithValue("@Username",  username.ToUpperInvariant());
                    cmd.Parameters.AddWithValue("@Salt",      salt);
                    cmd.Parameters.AddWithValue("@Verifier",  verifier);
                    cmd.Parameters.AddWithValue("@Email",     email);
                    cmd.Parameters.AddWithValue("@RegMail",   email);
                    cmd.Parameters.AddWithValue("@JoinDate",  DateTime.UtcNow);
                    cmd.Parameters.AddWithValue("@Expansion", expansion);
                    break;
                }

                case AuthSchema.TrinityCore335:
                {
                    string hash = Sha1HexPassHash(username, password);
                    cmd.CommandText = AuthDbQueries.CreateAccountTc335;
                    cmd.Parameters.AddWithValue("@Username",    username.ToUpperInvariant());
                    cmd.Parameters.AddWithValue("@ShaPassHash", hash);
                    cmd.Parameters.AddWithValue("@Email",       email);
                    cmd.Parameters.AddWithValue("@JoinDate",    DateTime.UtcNow);
                    cmd.Parameters.AddWithValue("@Expansion",   expansion);
                    break;
                }

                case AuthSchema.CMaNGOS:
                {
                    var (salt, verifier) = Srp6.CMaNGos.MakeRegistrationData(username, password);
                    cmd.CommandText = AuthDbQueries.CreateAccountCmangos;
                    cmd.Parameters.AddWithValue("@Username", username.ToUpperInvariant());
                    cmd.Parameters.AddWithValue("@Verifier", verifier);
                    cmd.Parameters.AddWithValue("@Salt",     salt);
                    cmd.Parameters.AddWithValue("@Email",    email);
                    cmd.Parameters.AddWithValue("@JoinDate", DateTime.UtcNow);
                    break;
                }

                case AuthSchema.GruntSrp6:
                {
                    // TC-Cata bnetserver and SkyFire MoP bnetserver both store GruntSRP6
                    // credentials directly in the account table (big-endian x, same prime/g as AC).
                    (byte[] salt, byte[] verifier) = Srp6.GruntSRP6.MakeRegistrationData(
                        username.ToUpperInvariant(), password.ToUpperInvariant());
                    cmd.CommandText = AuthDbQueries.CreateAccountGruntSrp6;
                    cmd.Parameters.AddWithValue("@Username",  username.ToUpperInvariant());
                    cmd.Parameters.AddWithValue("@Salt",      salt);
                    cmd.Parameters.AddWithValue("@Verifier",  verifier);
                    cmd.Parameters.AddWithValue("@Email",     email);
                    cmd.Parameters.AddWithValue("@RegMail",   email);
                    cmd.Parameters.AddWithValue("@JoinDate",  DateTime.UtcNow);
                    cmd.Parameters.AddWithValue("@Expansion", expansion);
                    break;
                }
            }

            await cmd.ExecuteNonQueryAsync(ct);
            return DbResult.Success;
        }
        catch (Exception ex) { return DbResult.Fail(ex.Message); }
    }

    public async Task<DbResult> SetGmLevelAsync(
        AuthDbConnection db, string username, int gmLevel, CancellationToken ct = default)
    {
        try
        {
            await using var conn = await OpenAsync(db, ct);

            int accountId = await GetAccountIdAsync(conn, username, ct);
            if (accountId == 0)
                return DbResult.Fail($"Account '{username}' not found.");

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = db.Schema switch
            {
                AuthSchema.CMaNGOS         => AuthDbQueries.SetGmLevelCmangos,
                // ArgusCore / TC-master and TC-Cata use AccountID + SecurityLevel
                AuthSchema.TrinityCoreBnet => AuthDbQueries.SetGmLevelModernTc,
                AuthSchema.GruntSrp6       => AuthDbQueries.SetGmLevelModernTc,
                _ when db.ModernAccess     => AuthDbQueries.SetGmLevelModernTc,
                _                          => AuthDbQueries.SetGmLevelAcTc,
            };
            cmd.Parameters.AddWithValue("@Id",      accountId);
            cmd.Parameters.AddWithValue("@GmLevel", gmLevel);
            await cmd.ExecuteNonQueryAsync(ct);
            return DbResult.Success;
        }
        catch (Exception ex) { return DbResult.Fail(ex.Message); }
    }

    public async Task<DbResult> ChangePasswordAsync(
        AuthDbConnection db, string username, string newPassword, CancellationToken ct = default)
    {
        // TC4 BNet passwords have no 16-char limit; the game account password is auto-truncated.
        var schema = db.Schema;
        if (newPassword.Length > 16 && schema != AuthSchema.TrinityCoreBnet)
            return DbResult.Fail("Password too long (max 16 chars).");

        try
        {
            await using var conn = await OpenAsync(db, ct);

            if (!await UsernameExistsAsync(conn, username, ct))
                return DbResult.Fail($"Account '{username}' not found.");

            await using var cmd = conn.CreateCommand();

            switch (schema)
            {
                case AuthSchema.AzerothCore:
                {
                    byte[] salt     = Srp6.GenerateSalt();
                    byte[] verifier = Srp6.LegacySha1.CreateVerifier(username, newPassword, salt);
                    cmd.CommandText = AuthDbQueries.ChangePasswordAzerothCore;
                    cmd.Parameters.AddWithValue("@Salt",     salt);
                    cmd.Parameters.AddWithValue("@Verifier", verifier);
                    cmd.Parameters.AddWithValue("@Username", username.ToUpperInvariant());
                    break;
                }

                case AuthSchema.TrinityCore335:
                {
                    string hash = Sha1HexPassHash(username, newPassword);
                    cmd.CommandText = AuthDbQueries.ChangePasswordTc335;
                    cmd.Parameters.AddWithValue("@Hash",     hash);
                    cmd.Parameters.AddWithValue("@Username", username.ToUpperInvariant());
                    break;
                }

                case AuthSchema.CMaNGOS:
                {
                    var (salt, verifier) = Srp6.CMaNGos.MakeRegistrationData(username, newPassword);
                    cmd.CommandText = AuthDbQueries.ChangePasswordCmangos;
                    cmd.Parameters.AddWithValue("@Verifier", verifier);
                    cmd.Parameters.AddWithValue("@Salt",     salt);
                    cmd.Parameters.AddWithValue("@Username", username.ToUpperInvariant());
                    break;
                }

                case AuthSchema.GruntSrp6:
                {
                    (byte[] salt, byte[] verifier) = Srp6.GruntSRP6.MakeRegistrationData(
                        username.ToUpperInvariant(), newPassword.ToUpperInvariant());
                    cmd.CommandText = AuthDbQueries.ChangePasswordGruntSrp6;
                    cmd.Parameters.AddWithValue("@Salt",     salt);
                    cmd.Parameters.AddWithValue("@Verifier", verifier);
                    cmd.Parameters.AddWithValue("@Username", username.ToUpperInvariant());
                    break;
                }

                case AuthSchema.TrinityCoreBnet:
                {
                    // Password lives on battlenet_accounts. Both the BNet account and the
                    // linked game account store independent SRP6 credentials and must each
                    // be updated on a password change.
                    var (bnetId, bnetEmail) = await GetBnetIdAndEmailByGameUsernameAsync(conn, username, ct);
                    if (bnetId == 0)
                        return DbResult.Fail("Battle.net account linked to this game account was not found.");

                    // 1. Recompute and persist BNet SRP6v2 credentials.
                    string srpUsername = Srp6.BNet.GetSrpUsername(bnetEmail);
                    (byte[] bnetSalt, byte[] bnetVerifier) = Srp6.BNet.MakeRegistrationData(srpUsername, newPassword);
                    await using var bnetCmd = conn.CreateCommand();
                    bnetCmd.CommandText = AuthDbQueries.ChangePasswordBnet;
                    bnetCmd.Parameters.AddWithValue("@SrpVersion", 2);
                    bnetCmd.Parameters.AddWithValue("@Salt",       bnetSalt);
                    bnetCmd.Parameters.AddWithValue("@Verifier",   bnetVerifier);
                    bnetCmd.Parameters.AddWithValue("@BnetId",     bnetId);
                    await bnetCmd.ExecuteNonQueryAsync(ct);

                    // 2. Recompute and persist GruntSRP6 credentials on the game account row.
                    string gamePassword = newPassword[..Math.Min(16, newPassword.Length)].ToUpperInvariant();
                    (byte[] gameSalt, byte[] gameVerifier) = Srp6.GruntSRP6.MakeRegistrationData(username, gamePassword);
                    await using var gameCmd = conn.CreateCommand();
                    gameCmd.CommandText = AuthDbQueries.ChangePasswordAzerothCore;
                    gameCmd.Parameters.AddWithValue("@Salt",     gameSalt);
                    gameCmd.Parameters.AddWithValue("@Verifier", gameVerifier);
                    gameCmd.Parameters.AddWithValue("@Username", username.ToUpperInvariant());
                    await gameCmd.ExecuteNonQueryAsync(ct);

                    return DbResult.Success;
                }
            }

            await cmd.ExecuteNonQueryAsync(ct);
            return DbResult.Success;
        }
        catch (Exception ex) { return DbResult.Fail(ex.Message); }
    }

    // -- Private helpers -------------------------------------------------------

    private static async Task<MySqlConnection> OpenAsync(AuthDbConnection db, CancellationToken ct)
    {
        var conn = new MySqlConnection(db.ConnectionString());
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static async Task<DbResult> ExecuteAsync(
        AuthDbConnection db, string sql, Action<MySqlCommand> bind, CancellationToken ct)
    {
        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var cmd  = conn.CreateCommand();
            cmd.CommandText = sql;
            bind(cmd);
            await cmd.ExecuteNonQueryAsync(ct);
            return DbResult.Success;
        }
        catch (Exception ex) { return DbResult.Fail(ex.Message); }
    }

    private static void AddRealmParameters(MySqlCommand cmd, RealmInfo realm)
    {
        cmd.Parameters.AddWithValue("@Name",            realm.Name);
        cmd.Parameters.AddWithValue("@Address",         realm.Address);
        cmd.Parameters.AddWithValue("@LocalAddress",    realm.LocalAddress);
        cmd.Parameters.AddWithValue("@LocalSubnetMask", realm.LocalSubnetMask);
        cmd.Parameters.AddWithValue("@Port",            realm.Port);
        cmd.Parameters.AddWithValue("@GameBuild",       realm.GameBuild);
    }

    private static async Task<bool> UsernameExistsAsync(
        MySqlConnection conn, string username, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = AuthDbQueries.UsernameExists;
        cmd.Parameters.AddWithValue("@Username", username.ToUpperInvariant());
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(result) > 0;
    }

    private static async Task<bool> EmailExistsAsync(
        MySqlConnection conn, string email, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = AuthDbQueries.EmailExists;
        cmd.Parameters.AddWithValue("@Email", email);
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(result) > 0;
    }

    private static async Task<int> GetAccountIdAsync(
        MySqlConnection conn, string username, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = AuthDbQueries.GetAccountId;
        cmd.Parameters.AddWithValue("@Username", username.ToUpperInvariant());
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? 0 : Convert.ToInt32(result);
    }

    // -- TrinityCore 4.x / CypherCore BattleNet account creation -------------

    /// <summary>
    /// Creates a TrinityCore 4.x / CypherCore Battle.net account
    /// (battlenet_accounts row) and the linked in-game account (account row).
    ///
    /// Matches CypherCore BNetAccountManager.CreateBattlenetAccount exactly:
    ///   * battlenet_accounts gets SRP6v2 credentials (PBKDF2-SHA512, 2048-bit prime)
    ///   * account.username = "{bnetId}#1"
    ///   * account salt/verifier = GruntSRP6 (SHA1, big-endian, 32-byte WoW prime)
    ///   * game password = first 16 chars of the BNet password, uppercased
    /// </summary>
    private static async Task<DbResult> CreateTc4AccountAsync(
        MySqlConnection conn,
        string password, string email,
        CancellationToken ct)
    {
        if (await BnetEmailExistsAsync(conn, email, ct))
            return DbResult.Fail($"Battle.net email '{email}' is already registered.");

        // 1. Compute and insert Battle.net SRP6v2 credentials.
        string srpUsername = Srp6.BNet.GetSrpUsername(email);
        (byte[] bnetSalt, byte[] bnetVerifier) = Srp6.BNet.MakeRegistrationData(srpUsername, password);
        await using var bnetCmd = conn.CreateCommand();
        bnetCmd.CommandText = AuthDbQueries.CreateBnetAccount;
        bnetCmd.Parameters.AddWithValue("@Email",      email);
        bnetCmd.Parameters.AddWithValue("@SrpVersion", 2);
        bnetCmd.Parameters.AddWithValue("@Salt",       bnetSalt);
        bnetCmd.Parameters.AddWithValue("@Verifier",   bnetVerifier);
        await bnetCmd.ExecuteNonQueryAsync(ct);

        // 2. Retrieve the auto-generated BNet account ID.
        long bnetId = await GetBnetAccountIdAsync(conn, email, ct);

        // 3. Build game account credentials (GruntSRP6, big-endian x).
        string gameUsername = $"{bnetId}#1";
        string gamePassword = password[..Math.Min(16, password.Length)].ToUpperInvariant();
        (byte[] gameSalt, byte[] gameVerifier) = Srp6.GruntSRP6.MakeRegistrationData(gameUsername, gamePassword);

        await using var gameCmd = conn.CreateCommand();
        gameCmd.CommandText = AuthDbQueries.CreateTc4GameAccount;
        gameCmd.Parameters.AddWithValue("@Username", gameUsername);
        gameCmd.Parameters.AddWithValue("@Salt",     gameSalt);
        gameCmd.Parameters.AddWithValue("@Verifier", gameVerifier);
        gameCmd.Parameters.AddWithValue("@RegMail",  email);
        gameCmd.Parameters.AddWithValue("@Email",    email);
        gameCmd.Parameters.AddWithValue("@BnetId",   bnetId);
        await gameCmd.ExecuteNonQueryAsync(ct);

        return DbResult.Success;
    }

    // -- Shared helpers --------------------------------------------------------

    private static string Sha1HexPassHash(string username, string password)
    {
        var data = Encoding.UTF8.GetBytes(
            $"{username.ToUpperInvariant()}:{password.ToUpperInvariant()}");
#pragma warning disable CA5350 // SHA1 required by the TrinityCore 3.3.5a sha_pass_hash format
        return Convert.ToHexString(SHA1.HashData(data));
#pragma warning restore CA5350
    }

    private static async Task<bool> BnetEmailExistsAsync(
        MySqlConnection conn, string email, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = AuthDbQueries.BnetEmailExists;
        cmd.Parameters.AddWithValue("@Email", email);
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(result) > 0;
    }

    private static async Task<long> GetBnetAccountIdAsync(
        MySqlConnection conn, string email, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = AuthDbQueries.GetBnetAccountId;
        cmd.Parameters.AddWithValue("@Email", email);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? 0 : Convert.ToInt64(result);
    }

    private static async Task<(long Id, string Email)> GetBnetIdAndEmailByGameUsernameAsync(
        MySqlConnection conn, string username, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = AuthDbQueries.GetBnetIdAndEmailByGameUsername;
        cmd.Parameters.AddWithValue("@Username", username.ToUpperInvariant());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return (0, string.Empty);
        return (reader.GetInt64(0), reader.GetString(1));
    }
}
