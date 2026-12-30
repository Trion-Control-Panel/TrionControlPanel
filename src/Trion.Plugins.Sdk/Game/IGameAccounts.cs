using Trion.Plugins.Sdk.Database;

namespace Trion.Plugins.Sdk.Game;

// Game servers' accounts and characters (SDK 2.8). The host only says which servers there are and where they
// are installed (IGameServers); everything about their databases is the Database Access module's
// (slug "database-access"), which registers IGameAccounts. A module that needs it names "database-access" in
// ITrionPlugin.Requires and asks for IGameAccounts; it is null while that module is not loaded.

/// <summary>A game server installed on this machine: a repack, a server the owner added, or one built here.</summary>
/// <param name="Slug">Its id everywhere in Trion (IServerOrchestrator's RepackSlug).</param>
/// <param name="Core">"AzerothCore", "TrinityCore", "CMaNGOS"... as shown to people.</param>
/// <param name="CoreId">The core's id ("azerothcore", "cmangos").</param>
/// <param name="Expansion">"classic", "tbc", "wotlk", "cata", "mop"...</param>
public sealed record GameServerInfo(string Slug, string Name, string Core, string CoreId, string Expansion, string InstallDirectory);

/// <summary>The MySQL on this machine and Trion's own login for it (the one Trion creates databases with).</summary>
public sealed record LocalMySqlLogin(string Host, int Port, string User, string Password);

/// <summary>What the host knows about game servers. Host-provided.</summary>
public interface IGameServers
{
    Task<IReadOnlyList<GameServerInfo>> GetAsync(CancellationToken ct = default);

    Task<GameServerInfo?> FindAsync(string slug, CancellationToken ct = default);

    /// <summary>
    /// Trion's own MySQL login. For the Database Access module, when a server's own login (from its manifest or
    /// configuration) is missing or refused, and for the Backup module, which reads every database with it. Never
    /// show it, never store it.
    /// </summary>
    Task<LocalMySqlLogin> GetMySqlAdminAsync(CancellationToken ct = default);
}

/// <summary>A game server's databases, opened.</summary>
/// <param name="AccountFormat">How the core keeps passwords, in words ("salt and verifier (AzerothCore, TrinityCore 3.3.5)").</param>
/// <param name="SignsInByEmail">Battle.net cores: the login is the e-mail address, not an account name.</param>
/// <param name="MaxPassword">The longest password the game takes (16; 128 for Battle.net cores).</param>
public sealed record GameRealm(string Slug, string Name, string Core, string Expansion, string AccountFormat, bool SignsInByEmail, int MaxPassword);

public sealed record GameResult(bool Ok, string Message)
{
    public static GameResult Done(string message = "") => new(true, message);
    public static GameResult Fail(string message)      => new(false, message);
}

/// <param name="Id">The account's id; with Battle.net accounts the Battle.net account's.</param>
public sealed record GameAccount(long Id, string Name, string? Email, DateTime? Joined, DateTime? LastLogin);

public sealed record GameCharacter(string Name, int Race, int Class, int Gender, int Level, bool Online);

public sealed record GameRealmSummary(string Name, string Address, int Port, bool Online, int PlayersOnline, long Accounts, long Characters);

/// <summary>
/// A game server's auth database as Database Access found it (SDK 2.12), with the emulator it is: what the Database
/// Editor connects with. The password is the server's own login, or Trion's own MySQL login when only that works:
/// never show it; keep it only in the host (IEmulatorDatabase.SaveSettingsAsync stores it in the secret store).
/// </summary>
public sealed record GameAuthConnection(string Host, int Port, string User, string Password, string AuthDatabase, AuthSchema Schema);

/// <summary>A server's databases cannot be used right now; the message is for the owner, never for visitors.</summary>
public sealed class GameDataUnavailableException(string message) : Exception(message);

/// <summary>
/// Accounts and characters of a game server, in the format that server's core really uses (read from its account
/// table). Implemented by the Database Access module. Accounts made here are plain player accounts: never a game
/// master level. Methods throw <see cref="GameDataUnavailableException"/> when the server's databases cannot be
/// found or opened.
/// </summary>
public interface IGameAccounts
{
    Task<GameRealm> OpenAsync(string serverSlug, CancellationToken ct = default);

    /// <summary>Checks the values (name 3-16 letters and digits, password 6 to the realm's maximum, e-mail) and creates the account.</summary>
    Task<GameResult> RegisterAsync(string serverSlug, string username, string password, string email, bool requireEmail, CancellationToken ct = default);

    /// <summary>The account when the name (Battle.net: e-mail) and password are right, else null.</summary>
    Task<GameAccount?> SignInAsync(string serverSlug, string login, string password, CancellationToken ct = default);

    Task<GameAccount?> GetAccountAsync(string serverSlug, long accountId, CancellationToken ct = default);

    Task<GameResult> ChangePasswordAsync(string serverSlug, long accountId, string current, string replacement, CancellationToken ct = default);

    Task<IReadOnlyList<GameCharacter>> GetCharactersAsync(string serverSlug, long accountId, CancellationToken ct = default);

    /// <summary>Who is in the world right now (100 at most).</summary>
    Task<IReadOnlyList<GameCharacter>> GetOnlineAsync(string serverSlug, CancellationToken ct = default);

    /// <summary>The highest characters (50).</summary>
    Task<IReadOnlyList<GameCharacter>> GetTopAsync(string serverSlug, CancellationToken ct = default);

    Task<GameRealmSummary> GetSummaryAsync(string serverSlug, CancellationToken ct = default);

    /// <summary>Forgets what is cached about the servers (after a setting changed).</summary>
    void Reset();

    /// <summary>The server's auth database and its emulator (SDK 2.12). Throws <see cref="GameDataUnavailableException"/> like the others.</summary>
    Task<GameAuthConnection> GetAuthConnectionAsync(string serverSlug, CancellationToken ct = default) =>
        throw new GameDataUnavailableException("This version of Database Access cannot hand out a connection: update it.");
}
