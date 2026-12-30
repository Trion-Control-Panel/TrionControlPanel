using Trion.Plugins.Sdk.Database;
using Trion.Plugins.Sdk.Orchestration;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MySqlConnector;
using Trion.Plugins.Sdk.Game;

namespace Trion.Plugin.DatabaseAccess.Services;

/// <summary>How a core keeps an account's password, read from the account table's own columns.</summary>
public enum AccountFormat
{
    /// <summary><c>sha_pass_hash</c>: old TrinityCore, old MaNGOS (the server derives v and s itself).</summary>
    Sha1Hash,
    /// <summary>Binary <c>salt</c> + <c>verifier</c>: AzerothCore, TrinityCore 3.3.5.</summary>
    SrpBinary,
    /// <summary>Binary <c>salt</c> + <c>verifier</c>, x read the other way round: Cataclysm and later without Battle.net.</summary>
    SrpBinaryBigEndian,
    /// <summary>Hex text <c>v</c> + <c>s</c>: CMaNGOS, vMaNGOS.</summary>
    SrpHex,
    /// <summary><c>battlenet_accounts</c> with a game account below it: TrinityCore master. Signs in by e-mail.</summary>
    BattleNet,
}

/// <summary>
/// The work on a game server's databases, for every module that asks for <see cref="IGameAccounts"/>: create an
/// account, check a password, change it, and read characters. Every core is handled by what its account table
/// really has (<see cref="AccountFormat"/>), so a custom or self-built server works like a repack from the
/// catalog. Which servers there are and where they are installed comes from the host (<see cref="IGameServers"/>).
/// </summary>
public sealed partial class GameAccountsService(IGameServers servers, IServerConfigs configs) : IGameAccounts
{
    [GeneratedRegex(@"\A[A-Za-z0-9]{3,16}\z")]
    private static partial Regex UsernameRule();

    [GeneratedRegex(@"\A[^@\s]{1,40}@[^@\s]{1,60}\.[^@\s]{2,20}\z")]
    private static partial Regex EmailRule();

    // A server's databases, opened: what the SDK's GameRealm says about it, plus what only this module needs
    private sealed record Realm(GameRealm Info, GameDatabaseLogin Login, AccountFormat Format, IReadOnlySet<string> AccountColumns)
    {
        public string Slug      => Info.Slug;
        public string Name      => Info.Name;
        public string Expansion => Info.Expansion;
    }

    private readonly ConcurrentDictionary<string, (Realm Realm, DateTime At)>  _realms = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (object Value, DateTime At)> _cache  = new();

    // -- Opening a server -------------------------------------------------------------------

    /// <summary>
    /// The servers' configuration read through the host (SDK 2.11): a server the Server Builder built on Linux keeps it
    /// readable by its own user only, which the host reads through Trion Agent. The world server's file first.
    /// </summary>
    private async Task<GameDatabaseLogin?> FromHostConfigsAsync(string slug, int mySqlPort, CancellationToken ct)
    {
        try
        {
            var files = (await configs.ListAsync(slug, ct))
                .OrderBy(f => f.Name is "worldserver.conf" or "mangosd.conf" ? 0 : f.Name is "authserver.conf" or "bnetserver.conf" or "realmd.conf" ? 1 : 2)
                .Take(6);
            var lines = new List<string>();
            foreach (var f in files)
            {
                lines.AddRange((await configs.ReadAsync(slug, f.Path, ct)).Split('\n'));
                if (GameDatabaseLocator.FromConfig(lines, mySqlPort) is { } found) return found;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { }
        return null;
    }


    /// <summary>The server's databases and its account format. Kept for a minute.</summary>
    public async Task<GameRealm> OpenAsync(string serverSlug, CancellationToken ct = default) =>
        (await RealmAsync(serverSlug, ct)).Info;

    public async Task<GameAuthConnection> GetAuthConnectionAsync(string serverSlug, CancellationToken ct = default)
    {
        var realm  = await RealmAsync(serverSlug, ct);
        var server = await servers.FindAsync(serverSlug, ct);
        var named  = AuthSchemas.For(server?.CoreId, server?.Expansion, $"{server?.Name} {server?.Core}");
        var schema = realm.Format switch
        {
            AccountFormat.Sha1Hash           => AuthSchema.TrinityCore335,
            AccountFormat.SrpBinary          => named == AuthSchema.AzerothCore ? AuthSchema.AzerothCore : AuthSchema.TrinityCore,
            AccountFormat.SrpBinaryBigEndian => AuthSchema.GruntSrp6,
            AccountFormat.SrpHex             => named == AuthSchema.VMaNGOS ? AuthSchema.VMaNGOS : AuthSchema.CMaNGOS,
            _                                => named == AuthSchema.ArgusCore ? AuthSchema.ArgusCore : AuthSchema.TrinityCoreBnet,
        };
        var l = realm.Login;
        return new GameAuthConnection(l.Host, l.Port, l.User, l.Password, l.AuthDatabase, schema);
    }

    private Task<Realm> RealmAsync(string slug, CancellationToken ct) => Guard(async () =>
    {
        if (_realms.TryGetValue(slug, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(1)) return hit.Realm;

        var server = await servers.FindAsync(slug, ct)
            ?? throw new GameDataUnavailableException("That server is no longer installed.");
        var admin = await servers.GetMySqlAdminAsync(ct);
        var login = GameDatabaseLocator.FromInstall(server.InstallDirectory, admin.Port)
            ?? await FromHostConfigsAsync(slug, admin.Port, ct)
            ?? throw new GameDataUnavailableException(
                $"Trion could not find the databases of {server.Name}: its folder has no repack-manifest.json and no " +
                "configuration file with LoginDatabaseInfo and CharacterDatabaseInfo that Trion can read.");
        if (login.Host is not ("127.0.0.1" or "::1"))
            throw new GameDataUnavailableException($"{server.Name} keeps its databases on another machine ({login.Host}); the website works with databases on this machine only.");

        if (login.User.Length == 0) login = login with { User = admin.User, Password = admin.Password };

        HashSet<string> columns;
        bool bnet;
        try
        {
            (columns, bnet) = await ReadSchemaAsync(login, ct);
        }
        catch (MySqlException e) when (e.Number is 1045 or 1044 or 1698 && login.User != admin.User)
        {
            // The login from the server's configuration is refused: Trion's own works on every database here
            login = login with { User = admin.User, Password = admin.Password };
            (columns, bnet) = await ReadSchemaAsync(login, ct);
        }

        if (columns.Count == 0)
            throw new GameDataUnavailableException($"The login database of {server.Name} is still empty: start its servers once, so they fill their databases.");

        var format =
            bnet                                                       ? AccountFormat.BattleNet
            : columns.Contains("salt") && columns.Contains("verifier") ? (IsUpToWrath(server) ? AccountFormat.SrpBinary : AccountFormat.SrpBinaryBigEndian)
            : columns.Contains("sha_pass_hash")                        ? AccountFormat.Sha1Hash
            : columns.Contains("v") && columns.Contains("s")           ? AccountFormat.SrpHex
            : throw new GameDataUnavailableException($"Trion does not know how {server.Core} keeps its passwords (no salt/verifier, sha_pass_hash or v/s column in its account table).");

        var info  = new GameRealm(server.Slug, server.Name, server.Core, server.Expansion, Words(format),
            SignsInByEmail: format == AccountFormat.BattleNet, MaxPassword: format == AccountFormat.BattleNet ? 128 : 16);
        var realm = new Realm(info, login, format, columns);
        _realms[slug] = (realm, DateTime.UtcNow);
        return realm;
    });

    /// <summary>Forgets what is known about the servers (after a setting changed).</summary>
    public void Reset()
    {
        _realms.Clear();
        _cache.Clear();
    }

    /// <summary>A format in words, as <see cref="GameRealm.AccountFormat"/> carries it.</summary>
    public static string Words(AccountFormat f) => f switch
    {
        AccountFormat.SrpBinary          => "salt and verifier (AzerothCore, TrinityCore 3.3.5)",
        AccountFormat.SrpBinaryBigEndian => "salt and verifier (Cataclysm and later)",
        AccountFormat.SrpHex             => "v and s (CMaNGOS, vMaNGOS)",
        AccountFormat.Sha1Hash           => "password hash (sha_pass_hash)",
        AccountFormat.BattleNet          => "Battle.net accounts (sign-in by e-mail)",
        _                                => f.ToString(),
    };

    private static async Task<(HashSet<string> Columns, bool BattleNet)> ReadSchemaAsync(GameDatabaseLogin login, CancellationToken ct)
    {
        await using var conn = await ConnectAsync(login, ct);
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new MySqlCommand(
            "SELECT COLUMN_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = 'account'", conn))
        {
            cmd.Parameters.AddWithValue("@db", login.AuthDatabase);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct)) columns.Add(rows.GetString(0));
        }
        await using var tables = new MySqlCommand(
            "SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = 'battlenet_accounts' AND COLUMN_NAME = 'srp_version'", conn);
        tables.Parameters.AddWithValue("@db", login.AuthDatabase);
        return (columns, Convert.ToInt64(await tables.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0);
    }

    private static bool IsUpToWrath(GameServerInfo s) =>
        ExpansionNumber(s.Expansion) <= 2 || s.Core.Contains("azeroth", StringComparison.OrdinalIgnoreCase)
                                          || s.CoreId.Contains("azeroth", StringComparison.OrdinalIgnoreCase);

    /// <summary>The number the account table's <c>expansion</c> column takes: 0 Classic, 1 TBC, 2 WotLK, ...</summary>
    public static int ExpansionNumber(string? expansion) => expansion?.Trim().ToLowerInvariant() switch
    {
        "classic" or "vanilla" => 0, "tbc" => 1, "wotlk" => 2, "cata" => 3, "mop" => 4, "wod" => 5,
        "legion" => 6, "bfa" => 7, "sl" => 8, "df" => 9, "tww" => 10,
        _ => 2,
    };

    // -- Accounts ---------------------------------------------------------------------------

    /// <summary>What is wrong with the values of a new account, or null.</summary>
    public static string? CheckNewAccount(GameRealm realm, string username, string password, string email, bool requireEmail)
    {
        if (!realm.SignsInByEmail && !UsernameRule().IsMatch(username))
            return "The account name needs 3 to 16 letters and digits (no spaces or other characters).";
        if (CheckPassword(realm, password) is { } wrong) return wrong;
        if (email.Length == 0)
            return requireEmail || realm.SignsInByEmail ? "Please enter your e-mail address." : null;
        return email.Length <= 64 && EmailRule().IsMatch(email) ? null : "That e-mail address does not look right.";
    }

    public static string? CheckPassword(GameRealm realm, string password)
    {
        if (password.Length < 6) return "The password needs at least 6 characters.";
        if (password.Length > realm.MaxPassword) return $"The password can have {realm.MaxPassword} characters at most (the game takes no more).";
        return password.All(c => c is > ' ' and <= '~') ? null : "The password can have letters, digits and common symbols only (no spaces or accented letters).";
    }

    public Task<GameResult> RegisterAsync(
        string serverSlug, string username, string password, string email, bool requireEmail, CancellationToken ct = default) => Guard(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        username = username.Trim().ToUpperInvariant();
        email    = email.Trim();
        if (CheckNewAccount(realm.Info, username, password, email, requireEmail) is { } wrong) return GameResult.Fail(wrong);

        await using var conn = await ConnectAsync(realm.Login, ct);
        if (realm.Format == AccountFormat.BattleNet) return await RegisterBattleNetAsync(conn, realm, password, email, ct);

        try
        {
            if (await ScalarAsync(conn, $"SELECT COUNT(*) FROM {Auth(realm, "account")} WHERE username = @v", username, ct) > 0)
                return GameResult.Fail("That account name is taken.");
            if (email.Length > 0 && realm.AccountColumns.Contains("email")
                && await ScalarAsync(conn, $"SELECT COUNT(*) FROM {Auth(realm, "account")} WHERE email = @v", email, ct) > 0)
                return GameResult.Fail("That e-mail address already has an account.");

            // Only the name, the password and the e-mail: an account made here never gets a game master level
            var values = PasswordColumns(realm, username, password);
            values["username"] = username;
            if (realm.AccountColumns.Contains("email"))     values["email"]     = email;
            if (realm.AccountColumns.Contains("reg_mail"))  values["reg_mail"]  = email;
            if (realm.AccountColumns.Contains("expansion")) values["expansion"] = ExpansionNumber(realm.Expansion);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"INSERT INTO {Auth(realm, "account")} ({string.Join(", ", values.Keys.Select(k => $"`{k}`"))}) " +
                              $"VALUES ({string.Join(", ", values.Keys.Select(k => "@" + k))})";
            foreach (var (k, v) in values) cmd.Parameters.AddWithValue("@" + k, v);
            await cmd.ExecuteNonQueryAsync(ct);

            await TryAsync(conn,
                $"INSERT INTO {Auth(realm, "realmcharacters")} (realmid, acctid, numchars) " +
                $"SELECT r.id, a.id, 0 FROM {Auth(realm, "realmlist")} r JOIN {Auth(realm, "account")} a ON a.username = @v " +
                $"LEFT JOIN {Auth(realm, "realmcharacters")} c ON c.acctid = a.id AND c.realmid = r.id WHERE c.acctid IS NULL", username, ct);
            return GameResult.Done();
        }
        catch (MySqlException e) when (e.Number == 1062)
        {
            return GameResult.Fail("That account name is taken.");
        }
    });

    // Battle.net cores keep two rows: the Battle.net account (the e-mail and its own password scheme) and a game
    // account below it, named "<Battle.net id>#1", whose password is the first 16 characters in capitals
    private static async Task<GameResult> RegisterBattleNetAsync(MySqlConnection conn, Realm realm, string password, string email, CancellationToken ct)
    {
        try
        {
            if (await ScalarAsync(conn, $"SELECT COUNT(*) FROM {Auth(realm, "battlenet_accounts")} WHERE email = @v", email, ct) > 0)
                return GameResult.Fail("That e-mail address already has an account.");

            var (bnetSalt, bnetVerifier) = Srp6.BNet.MakeRegistrationData(Srp6.BNet.GetSrpUsername(email), password);
            await using (var bnet = conn.CreateCommand())
            {
                bnet.CommandText = $"INSERT INTO {Auth(realm, "battlenet_accounts")} (email, srp_version, salt, verifier) VALUES (@Email, 2, @Salt, @Verifier)";
                bnet.Parameters.AddWithValue("@Email",    email);
                bnet.Parameters.AddWithValue("@Salt",     bnetSalt);
                bnet.Parameters.AddWithValue("@Verifier", bnetVerifier);
                await bnet.ExecuteNonQueryAsync(ct);
            }

            var bnetId       = await ScalarAsync(conn, $"SELECT id FROM {Auth(realm, "battlenet_accounts")} WHERE email = @v", email, ct);
            var gameUsername = $"{bnetId}#1";
            var (gameSalt, gameVerifier) = Srp6.GruntSRP6.MakeRegistrationData(gameUsername, GamePassword(password));

            await using var game = conn.CreateCommand();
            game.CommandText =
                $"INSERT INTO {Auth(realm, "account")} (username, salt, verifier, reg_mail, email, joindate, battlenet_account, battlenet_index) " +
                "VALUES (@Username, @Salt, @Verifier, @RegMail, @Email, NOW(), @BnetId, 1)";
            game.Parameters.AddWithValue("@Username", gameUsername);
            game.Parameters.AddWithValue("@Salt",     gameSalt);
            game.Parameters.AddWithValue("@Verifier", gameVerifier);
            game.Parameters.AddWithValue("@RegMail",  email);
            game.Parameters.AddWithValue("@Email",    email);
            game.Parameters.AddWithValue("@BnetId",   bnetId);
            await game.ExecuteNonQueryAsync(ct);
            return GameResult.Done();
        }
        catch (MySqlException e)
        {
            // The database's own message names tables and SQL: visitors get one of ours
            return GameResult.Fail(e.Number == 1062 ? "That e-mail address already has an account." : "The account could not be created.");
        }
    }

    private static string GamePassword(string password) => password[..Math.Min(16, password.Length)].ToUpperInvariant();

    /// <summary>The account when the name (Battle.net: e-mail) and password are right, else null.</summary>
    public Task<GameAccount?> SignInAsync(string serverSlug, string login, string password, CancellationToken ct = default) => Guard<GameAccount?>(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        login = login.Trim();
        if (login.Length is 0 or > 64 || password.Length is 0 or > 128) return null;
        await using var conn = await ConnectAsync(realm.Login, ct);
        var row = realm.Format == AccountFormat.BattleNet
            ? await ReadRowAsync(conn, realm, "email = @v", login, ct)
            : await ReadRowAsync(conn, realm, "username = @v", login.ToUpperInvariant(), ct);
        return row is not null && Matches(realm, row, password) ? await AccountAsync(conn, realm, row.Id, ct) : null;
    });

    public Task<GameAccount?> GetAccountAsync(string serverSlug, long accountId, CancellationToken ct = default) => Guard<GameAccount?>(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        await using var conn = await ConnectAsync(realm.Login, ct);
        return await AccountAsync(conn, realm, accountId, ct);
    });

    public Task<GameResult> ChangePasswordAsync(
        string serverSlug, long accountId, string current, string replacement, CancellationToken ct = default) => Guard(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        if (CheckPassword(realm.Info, replacement) is { } wrong) return GameResult.Fail(wrong);
        await using var conn = await ConnectAsync(realm.Login, ct);
        var row = await ReadRowAsync(conn, realm, "id = @v", accountId, ct);
        if (row is null || !Matches(realm, row, current)) return GameResult.Fail("The current password is not right.");

        if (realm.Format == AccountFormat.BattleNet)
        {
            var game = await TextAsync(conn,
                $"SELECT username FROM {Auth(realm, "account")} WHERE battlenet_account = @v ORDER BY id LIMIT 1", accountId, ct);
            if (game is null) return GameResult.Fail("This account has no game account yet.");
            return await ChangeBattleNetPasswordAsync(conn, realm, accountId, row.Name, game, replacement, ct);
        }

        var values = PasswordColumns(realm, row.Name, replacement);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"UPDATE {Auth(realm, "account")} SET {string.Join(", ", values.Keys.Select(k => $"`{k}` = @{k}"))} WHERE id = @id";
        foreach (var (k, v) in values) cmd.Parameters.AddWithValue("@" + k, v);
        cmd.Parameters.AddWithValue("@id", accountId);
        await cmd.ExecuteNonQueryAsync(ct);
        return GameResult.Done();
    });

    // The Battle.net account and the game account below it each keep a password of their own: both are replaced
    private static async Task<GameResult> ChangeBattleNetPasswordAsync(
        MySqlConnection conn, Realm realm, long bnetId, string email, string gameUsername, string replacement, CancellationToken ct)
    {
        try
        {
            var (bnetSalt, bnetVerifier) = Srp6.BNet.MakeRegistrationData(Srp6.BNet.GetSrpUsername(email), replacement);
            await using (var bnet = conn.CreateCommand())
            {
                bnet.CommandText = $"UPDATE {Auth(realm, "battlenet_accounts")} SET srp_version = 2, salt = @Salt, verifier = @Verifier WHERE id = @BnetId";
                bnet.Parameters.AddWithValue("@Salt",     bnetSalt);
                bnet.Parameters.AddWithValue("@Verifier", bnetVerifier);
                bnet.Parameters.AddWithValue("@BnetId",   bnetId);
                await bnet.ExecuteNonQueryAsync(ct);
            }

            var (gameSalt, gameVerifier) = Srp6.GruntSRP6.MakeRegistrationData(gameUsername, GamePassword(replacement));
            await using var game = conn.CreateCommand();
            game.CommandText = $"UPDATE {Auth(realm, "account")} SET salt = @Salt, verifier = @Verifier WHERE username = @Username";
            game.Parameters.AddWithValue("@Salt",     gameSalt);
            game.Parameters.AddWithValue("@Verifier", gameVerifier);
            game.Parameters.AddWithValue("@Username", gameUsername.ToUpperInvariant());
            await game.ExecuteNonQueryAsync(ct);
            return GameResult.Done();
        }
        catch (MySqlException)
        {
            return GameResult.Fail("The password could not be changed.");
        }
    }

    // The columns that hold a password in this format, filled for this name and password
    private static Dictionary<string, object> PasswordColumns(Realm realm, string username, string password)
    {
        var values = new Dictionary<string, object>();
        switch (realm.Format)
        {
            case AccountFormat.SrpBinary:
            {
                var salt = Srp6.GenerateSalt();
                values["salt"]     = salt;
                values["verifier"] = Srp6.LegacySha1.CreateVerifier(username, password, salt);
                break;
            }
            case AccountFormat.SrpBinaryBigEndian:
            {
                var (salt, verifier) = Srp6.GruntSRP6.MakeRegistrationData(username, password);
                values["salt"]     = salt;
                values["verifier"] = verifier;
                break;
            }
            case AccountFormat.Sha1Hash:
                values["sha_pass_hash"] = Sha1Hex(username, password);
                goto case AccountFormat.SrpHex;   // v and s too where the table has them: a server that reads them finds them right
            case AccountFormat.SrpHex:
                if (realm.AccountColumns.Contains("v") && realm.AccountColumns.Contains("s"))
                {
                    var (salt, verifier) = Srp6.CMaNGos.MakeRegistrationData(username, password);
                    values["v"] = verifier;
                    values["s"] = salt;
                }
                break;
        }
        return values;
    }

    private sealed record Row(long Id, string Name, string? Sha, byte[]? Salt, byte[]? Verifier, string? V, string? S, int SrpVersion);

    private static async Task<Row?> ReadRowAsync(MySqlConnection conn, Realm realm, string where, object value, CancellationToken ct)
    {
        string[] wanted = realm.Format switch
        {
            AccountFormat.BattleNet                                     => ["salt", "verifier", "srp_version"],
            AccountFormat.SrpBinary or AccountFormat.SrpBinaryBigEndian => ["salt", "verifier"],
            _ => [.. new[] { "sha_pass_hash", "v", "s" }.Where(realm.AccountColumns.Contains)],
        };
        var table = realm.Format == AccountFormat.BattleNet ? "battlenet_accounts" : "account";
        var name  = realm.Format == AccountFormat.BattleNet ? "email" : "username";
        await using var cmd = new MySqlCommand(
            $"SELECT id, `{name}` AS name, {string.Join(", ", wanted.Select(c => $"`{c}`"))} FROM {Auth(realm, table)} WHERE {where} LIMIT 1", conn);
        cmd.Parameters.AddWithValue("@v", value);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return null;

        TValue? Get<TValue>(string column) where TValue : class =>
            wanted.Contains(column) && !rows.IsDBNull(rows.GetOrdinal(column)) ? rows.GetValue(rows.GetOrdinal(column)) as TValue : null;
        return new Row(
            Convert.ToInt64(rows.GetValue(0), CultureInfo.InvariantCulture), rows.IsDBNull(1) ? "" : rows.GetString(1),
            Get<string>("sha_pass_hash"), Get<byte[]>("salt"), Get<byte[]>("verifier"), Get<string>("v"), Get<string>("s"),
            wanted.Contains("srp_version") && !rows.IsDBNull(rows.GetOrdinal("srp_version"))
                ? Convert.ToInt32(rows.GetValue(rows.GetOrdinal("srp_version")), CultureInfo.InvariantCulture) : 0);
    }

    private static bool Matches(Realm realm, Row row, string password)
    {
        try
        {
            switch (realm.Format)
            {
                case AccountFormat.SrpBinary:
                    return row.Salt is { Length: 32 } s1 && Same(Srp6.LegacySha1.CreateVerifier(row.Name, password, s1), row.Verifier);
                case AccountFormat.SrpBinaryBigEndian:
                    return row.Salt is { Length: 32 } s2 && Same(Srp6.GruntSRP6.CalculateVerifier(row.Name, password, s2), row.Verifier);
                case AccountFormat.BattleNet:
                    // Only the current scheme (2); an account still on the old one signs in to the game once to move
                    return row.SrpVersion == 2 && row.Salt is { } s3
                        && Same(Srp6.BNet.CalculateVerifier(Srp6.BNet.GetSrpUsername(row.Name), password, s3), row.Verifier);
                default:
                    if (!string.IsNullOrWhiteSpace(row.Sha))
                        return CryptographicOperations.FixedTimeEquals(
                            Encoding.ASCII.GetBytes(Sha1Hex(row.Name, password)), Encoding.ASCII.GetBytes(row.Sha.Trim().ToUpperInvariant()));
                    return !string.IsNullOrWhiteSpace(row.S) && !string.IsNullOrWhiteSpace(row.V)
                        && Srp6.CMaNGos.SameNumber(Srp6.CMaNGos.CalculateVerifierHex(row.Name, password, row.S), row.V);
            }
        }
        catch (FormatException)
        {
            return false;   // a salt that is not hex
        }
    }

    // Two verifiers as numbers (least significant byte first), whatever zeros they were stored with
    private static bool Same(byte[] computed, byte[]? stored) =>
        stored is { Length: > 0 }
        && new BigInteger(computed, isUnsigned: true) == new BigInteger(stored, isUnsigned: true);

    private static string Sha1Hex(string username, string password) =>
#pragma warning disable CA5350 // the format the game servers use
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{username.ToUpperInvariant()}:{password.ToUpperInvariant()}")));
#pragma warning restore CA5350

    private static async Task<GameAccount?> AccountAsync(MySqlConnection conn, Realm realm, long id, CancellationToken ct)
    {
        var bnet  = realm.Format == AccountFormat.BattleNet;
        var table = bnet ? "battlenet_accounts" : "account";
        // Battle.net's table has the same three columns; the game account's are read from the list above
        string Col(string c) => bnet || realm.AccountColumns.Contains(c) ? $"`{c}`" : "NULL";
        await using var cmd = new MySqlCommand(
            $"SELECT `{(bnet ? "email" : "username")}`, {Col("email")}, {Col("joindate")}, {Col("last_login")} FROM {Auth(realm, table)} WHERE id = @v", conn);
        cmd.Parameters.AddWithValue("@v", id);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return null;
        return new GameAccount(id, rows.GetString(0),
            rows.IsDBNull(1) ? null : Convert.ToString(rows.GetValue(1), CultureInfo.InvariantCulture), Date(rows, 2), Date(rows, 3));
    }

    // -- Characters and the realm -----------------------------------------------------------

    public Task<IReadOnlyList<GameCharacter>> GetCharactersAsync(string serverSlug, long accountId, CancellationToken ct = default) => Guard(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        await using var conn = await ConnectAsync(realm.Login, ct);
        var owner = realm.Format == AccountFormat.BattleNet
            ? $"account IN (SELECT id FROM {Auth(realm, "account")} WHERE battlenet_account = @v)"
            : "account = @v";
        return await CharactersAsync(conn, realm, $"WHERE {owner} ORDER BY level DESC, name LIMIT 60", accountId, ct);
    });

    /// <summary>Who is in the world right now (100 at most). Kept for 20 seconds.</summary>
    public Task<IReadOnlyList<GameCharacter>> GetOnlineAsync(string serverSlug, CancellationToken ct = default) => Guard(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        return await CachedAsync($"online:{realm.Slug}", TimeSpan.FromSeconds(20), async () =>
        {
            await using var conn = await ConnectAsync(realm.Login, ct);
            return await CharactersAsync(conn, realm, "WHERE online = 1 ORDER BY level DESC, name LIMIT 100", null, ct);
        });
    });

    /// <summary>The highest characters (50). Kept for two minutes.</summary>
    public Task<IReadOnlyList<GameCharacter>> GetTopAsync(string serverSlug, CancellationToken ct = default) => Guard(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        return await CachedAsync($"top:{realm.Slug}", TimeSpan.FromMinutes(2), async () =>
        {
            await using var conn = await ConnectAsync(realm.Login, ct);
            return await CharactersAsync(conn, realm, "ORDER BY level DESC, totaltime DESC, name LIMIT 50", null, ct);
        });
    });

    /// <summary>The realm's name and address, whether its world server answers, and its numbers. Kept for 20 seconds.</summary>
    public Task<GameRealmSummary> GetSummaryAsync(string serverSlug, CancellationToken ct = default) => Guard(async () =>
    {
        var realm = await RealmAsync(serverSlug, ct);
        return await CachedAsync($"summary:{realm.Slug}", TimeSpan.FromSeconds(20), async () =>
        {
            await using var conn = await ConnectAsync(realm.Login, ct);
            string name = realm.Name, address = "127.0.0.1";
            var port = 8085;
            try
            {
                await using var cmd  = new MySqlCommand($"SELECT name, address, port FROM {Auth(realm, "realmlist")} ORDER BY id LIMIT 1", conn);
                await using var rows = await cmd.ExecuteReaderAsync(ct);
                if (await rows.ReadAsync(ct))
                {
                    name    = rows.GetString(0);
                    address = rows.GetString(1);
                    port    = Convert.ToInt32(rows.GetValue(2), CultureInfo.InvariantCulture);
                }
            }
            catch (MySqlException) { }

            var online   = await AnswersAsync(port, ct);
            var accounts = await CountAsync(conn, $"SELECT COUNT(*) FROM {Auth(realm, "account")}", ct);
            var chars    = await CountAsync(conn, $"SELECT COUNT(*) FROM {Chars(realm, "characters")}", ct);
            // The online flags stay set when a server was killed: they count only while it runs
            var playing  = online ? await CountAsync(conn, $"SELECT COUNT(*) FROM {Chars(realm, "characters")} WHERE online = 1", ct) : 0;
            return new GameRealmSummary(name, address, port, online, (int)playing, accounts, chars);
        });
    });

    private static async Task<IReadOnlyList<GameCharacter>> CharactersAsync(
        MySqlConnection conn, Realm realm, string tail, object? value, CancellationToken ct)
    {
        var list = new List<GameCharacter>();
        try
        {
            await using var cmd = new MySqlCommand($"SELECT name, race, class, gender, level, online FROM {Chars(realm, "characters")} {tail}", conn);
            if (value is not null) cmd.Parameters.AddWithValue("@v", value);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
                list.Add(new GameCharacter(rows.GetString(0), Number(rows, 1), Number(rows, 2), Number(rows, 3), Number(rows, 4), Number(rows, 5) != 0));
        }
        catch (MySqlException e) when (e.Number is 1146 or 1049 or 1054)
        {
            // No characters database yet (the world server has not run), or a table Trion does not know
        }
        return list;
    }

    private static int Number(MySqlDataReader rows, int i) => Convert.ToInt32(rows.GetValue(i), CultureInfo.InvariantCulture);

    private static async Task<bool> AnswersAsync(int port, CancellationToken ct)
    {
        if (port is < 1 or > 65535) return false;
        try
        {
            using var client  = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(600));
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    // -- Helpers ----------------------------------------------------------------------------

    // A MySQL that is down or refuses reaches the caller as the SDK's own exception, so no module that asks for
    // IGameAccounts needs to know MySqlConnector
    private static async Task<TResult> Guard<TResult>(Func<Task<TResult>> work)
    {
        try
        {
            return await work();
        }
        catch (MySqlException e)
        {
            throw new GameDataUnavailableException($"MySQL did not answer: {e.Message}");
        }
    }

    private async Task<TValue> CachedAsync<TValue>(string key, TimeSpan life, Func<Task<TValue>> read) where TValue : notnull
    {
        if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < life) return (TValue)hit.Value;
        var value = await read();
        _cache[key] = (value, DateTime.UtcNow);
        return value;
    }

    private static async Task<MySqlConnection> ConnectAsync(GameDatabaseLogin login, CancellationToken ct)
    {
        if (!GameDatabaseLocator.IsSafeName(login.AuthDatabase) || !GameDatabaseLocator.IsSafeName(login.CharDatabase))
            throw new GameDataUnavailableException("A database name has characters that are not allowed.");
        var conn = new MySqlConnection(new MySqlConnectionStringBuilder
        {
            Server = login.Host, Port = (uint)login.Port, UserID = login.User, Password = login.Password,
            ConnectionTimeout = 5, DefaultCommandTimeout = 10,
        }.ConnectionString);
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

    // Table names with their database; both names passed IsSafeName
    private static string Auth(Realm realm, string table)  => $"`{realm.Login.AuthDatabase}`.`{table}`";
    private static string Chars(Realm realm, string table) => $"`{realm.Login.CharDatabase}`.`{table}`";

    private static async Task<long> ScalarAsync(MySqlConnection conn, string sql, object value, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@v", value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<string?> TextAsync(MySqlConnection conn, string sql, object value, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@v", value);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<long> CountAsync(MySqlConnection conn, string sql, CancellationToken ct)
    {
        try
        {
            await using var cmd = new MySqlCommand(sql, conn);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
        catch (MySqlException)
        {
            return 0;
        }
    }

    // A statement the core may not have the table for: the account works without it
    private static async Task TryAsync(MySqlConnection conn, string sql, object value, CancellationToken ct)
    {
        try
        {
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@v", value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (MySqlException) { }
    }

    private static DateTime? Date(MySqlDataReader rows, int i)
    {
        if (rows.IsDBNull(i)) return null;
        try
        {
            // cores keep these as DATETIME / TIMESTAMP, a few as unix seconds
            return rows.GetValue(i) switch
            {
                DateTime d                  => d.Year > 1971 ? d : null,
                long n when n > 100_000_000 => DateTimeOffset.FromUnixTimeSeconds(n).UtcDateTime,
                _                           => null,
            };
        }
        catch (Exception e) when (e is MySqlConversionException or FormatException or InvalidCastException)
        {
            return null;   // 0000-00-00 00:00:00
        }
    }
}
