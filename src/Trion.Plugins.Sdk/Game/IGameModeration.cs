namespace Trion.Plugins.Sdk.Game;

// Bans, tickets and who is online on a game server (SDK 2.14). Like IGameAccounts it is the Database Access
// module's (slug "database-access"): a module that needs it names "database-access" in ITrionPlugin.Requires and
// asks for IGameModeration; it is null while that module is not loaded or is older than 1.3.

/// <summary>What a ban is on: a game account, a Battle.net account (cores that sign in by e-mail), or an address.</summary>
public enum GameBanKind { Account, BattleNetAccount, Address }

/// <param name="Target">The account's name, the Battle.net account's e-mail address, or the address.</param>
/// <param name="AccountId">The account's id; 0 for an address.</param>
/// <param name="Until">When it ends; null = it never does.</param>
public sealed record GameBan(GameBanKind Kind, string Target, long AccountId, DateTime From, DateTime? Until, string By, string Reason);

/// <param name="LatencyMs">The player's latency as the world server last wrote it; null when the core keeps none.</param>
public sealed record OnlinePlayer(string Name, int Race, int Class, int Level, string Account, int Map, int Zone, int? LatencyMs);

/// <param name="ServerAnswers">The world server answers on its port. While it does not, nobody counts as online
/// (the flags in the database stay set when a server was killed).</param>
/// <param name="HasLatency">This core writes latency into its characters table.</param>
public sealed record OnlinePlayers(bool ServerAnswers, bool HasLatency, IReadOnlyList<OnlinePlayer> Players);

/// <param name="Kind">"ticket", "bug", "complaint" or "suggestion".</param>
public sealed record GameTicket(string Kind, long Id, string Player, string Text, DateTime? Created, bool Open, string Comment, string Response);

/// <param name="Supported">False when this core keeps its tickets in tables Trion does not know.</param>
/// <param name="CanChange">Tickets can be closed and deleted here only while the world server is stopped: a running
/// one keeps them in memory and writes its own copy back.</param>
public sealed record GameTickets(bool Supported, bool CanChange, IReadOnlyList<GameTicket> Items);

/// <summary>
/// Game master work on a server's databases. Implemented by the Database Access module. Methods throw
/// <see cref="GameDataUnavailableException"/> when the server's databases cannot be found or opened; what a person
/// did wrong (an unknown account, an address that is none) comes back as a <see cref="GameResult"/>.
/// </summary>
public interface IGameModeration
{
    /// <summary>Bans in force now, newest first (500 at most).</summary>
    Task<IReadOnlyList<GameBan>> GetBansAsync(string serverSlug, CancellationToken ct = default);

    /// <summary>
    /// Bans an account by its name (Battle.net cores: its e-mail address). <paramref name="length"/> null = for good.
    /// The login server refuses the account from then on; a player who is in the world stays until they leave.
    /// </summary>
    Task<GameResult> BanAccountAsync(string serverSlug, string login, TimeSpan? length, string reason, CancellationToken ct = default);

    /// <summary>Bans an IPv4 or IPv6 address (never this machine's own loopback address).</summary>
    Task<GameResult> BanAddressAsync(string serverSlug, string address, TimeSpan? length, string reason, CancellationToken ct = default);

    /// <summary>Lifts a ban read with <see cref="GetBansAsync"/>.</summary>
    Task<GameResult> UnbanAsync(string serverSlug, GameBan ban, CancellationToken ct = default);

    /// <summary>Who is in the world right now (500 at most), read afresh.</summary>
    Task<OnlinePlayers> GetOnlinePlayersAsync(string serverSlug, CancellationToken ct = default);

    /// <summary>The tickets players wrote, newest first (500 at most).</summary>
    Task<GameTickets> GetTicketsAsync(string serverSlug, bool includeClosed, CancellationToken ct = default);

    /// <summary>Marks a ticket closed. Refused while the world server runs.</summary>
    Task<GameResult> CloseTicketAsync(string serverSlug, string kind, long id, CancellationToken ct = default);

    /// <summary>Deletes a ticket. Refused while the world server runs.</summary>
    Task<GameResult> DeleteTicketAsync(string serverSlug, string kind, long id, CancellationToken ct = default);
}
