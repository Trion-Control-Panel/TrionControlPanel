using System.Threading.Channels;

namespace Trion.Plugins.Sdk.Repack;

/// <summary>A repack installed on the host (recorded when <see cref="IRepackInstaller"/> installs it).</summary>
/// <param name="LatestVersion">Latest published version, or null when Phoenix could not be reached.</param>
/// <param name="GameDataReady">True once client data (maps, vmaps, mmaps) has been extracted for this repack.</param>
public sealed record InstalledRepackInfo(
    string         Slug,
    string         Name,
    string         EmulatorName,
    string         Expansion,
    string         InstalledVersion,
    string?        LatestVersion,
    string         InstallDirectory,
    DateTimeOffset InstalledAt,
    bool           HasWorldServer,
    bool           HasAuthServer,
    bool           GameDataReady)
{
    public bool HasUpdate =>
        LatestVersion is { Length: > 0 } latest && !latest.Equals(InstalledVersion, StringComparison.OrdinalIgnoreCase);
}

/// <summary>One build's changelog.</summary>
/// <param name="Entries">Category ("Bug Fixes", ...) to its lines.</param>
/// <param name="PageUrl">The full changelog page on the Phoenix website, when available.</param>
public sealed record RepackChangelog(
    string                                             Slug,
    string                                             DisplayName,
    string                                             Version,
    string?                                            BuiltAt,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Entries,
    IReadOnlyList<string>                              Modules,
    string?                                            PageUrl);

/// <summary>Where the WoW client for an expansion lives, and where extracted data goes.</summary>
public sealed record GameClientSettings(string Expansion, string ClientPath, string? DataPath);

public sealed record RepackOperationResult(bool Ok, string Message);

/// <summary>Where game data the user already has comes from, instead of an extraction from the WoW client.</summary>
public enum GameDataSourceKind
{
    /// <summary>A zip uploaded in the browser (the SDK's ZipUpload): <see cref="GameDataSource.Value"/> is the upload id.</summary>
    Upload,
    /// <summary>A zip on the machine Trion runs on: its full path.</summary>
    File,
    /// <summary>A zip the host downloads: its https address.</summary>
    Url,
}

/// <summary>A zip of extracted game data: the folders dbc and maps (and vmaps, mmaps), at its top or up to two folders down.</summary>
public sealed record GameDataSource(GameDataSourceKind Kind, string Value);

/// <summary>
/// Lifecycle management for installed repacks -- update/repair, database reset,
/// uninstall, changelogs, and WoW client data extraction. Ports the actions of
/// Trion.Desktop's Single Player emulator cards. Repacks are always referred to
/// by slug; the host resolves paths from its own install records.
/// </summary>
public interface IRepackManager
{
    Task<IReadOnlyList<InstalledRepackInfo>> GetInstalledAsync(CancellationToken ct = default);

    /// <summary>
    /// Active Phoenix account tier ("guest", "free", "support", "guardian", "champion", "legend").
    /// Compare with <see cref="RepackCatalogEntry.AccessType"/> to show locked repacks.
    /// </summary>
    Task<string> GetAccountTierAsync(CancellationToken ct = default);

    /// <summary>Changelog of the latest build of <paramref name="slug"/>, or null when none is published.</summary>
    Task<RepackChangelog?> GetChangelogAsync(string slug, CancellationToken ct = default);

    /// <summary>
    /// Re-downloads the latest build into the existing install directory -- used for
    /// both "Update" and "Repair" (repacks ship as one package, so there is no per-file repair).
    /// Running servers of the repack are stopped first.
    /// </summary>
    Task ReinstallAsync(string slug, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct = default);

    /// <summary>
    /// Update and repair by file: the host compares every file of the install with the build's list of SHA-256
    /// hashes and downloads only the ones that are missing or changed (the whole package where that is not
    /// possible). <paramref name="keepConfigs"/> leaves the configuration files as they are; false replaces them
    /// with the package's. SDK 2.6.
    /// </summary>
    Task ReinstallAsync(string slug, bool keepConfigs, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct = default);

    /// <summary>Drops and recreates the repack's databases -- all characters and accounts are lost.</summary>
    Task<RepackOperationResult> ClearDatabasesAsync(string slug, CancellationToken ct = default);

    /// <summary>Stops the repack's servers, optionally drops its databases, and deletes its files.</summary>
    Task UninstallAsync(string slug, bool dropDatabases, ChannelWriter<RepackInstallProgress> progress,
        CancellationToken ct = default);

    // -- Game client data ----------------------------------------------------------

    Task<GameClientSettings?> GetGameClientAsync(string expansion, CancellationToken ct = default);

    /// <summary>A null <see cref="GameClientSettings.DataPath"/> uses the host's default location.</summary>
    Task SaveGameClientAsync(GameClientSettings settings, CancellationToken ct = default);

    /// <summary>
    /// Runs the repack's extraction tools against the configured client for its expansion,
    /// then points the world server's DataDir at the result.
    /// </summary>
    Task ExtractClientDataAsync(string slug, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct = default);

    /// <summary>
    /// Takes the game data from a zip the user has (uploaded, on the machine, or at an https address) instead of
    /// extracting it, then points the world server's DataDir at it. The host offers no game data of its own.
    /// </summary>
    Task ImportGameDataAsync(string slug, GameDataSource source, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct = default);

    /// <summary>
    /// Game data is kept once per core and shared by its repacks: when another repack of the same core has it
    /// already, this one is pointed at it. True when the repack has its data afterwards.
    /// </summary>
    Task<bool> UseSharedGameDataAsync(string slug, CancellationToken ct = default);

    // -- Realm address -------------------------------------------------------------

    /// <summary>
    /// The address the repack's realm announces to game clients (127.0.0.1 = only this machine can play); null
    /// when it cannot be read (databases still empty, MySQL stopped). SDK 2.6.
    /// </summary>
    Task<string?> GetRealmAddressAsync(string slug, CancellationToken ct = default);

    /// <summary>
    /// Opens the repack's servers for other machines or closes them again: the realm announces
    /// <paramref name="address"/>, an IPv4 address of this machine (<c>INetworkInfo.GetLocalIpv4Addresses</c>;
    /// 127.0.0.1 = this machine only), and on Windows the host lets the login and world port through the firewall
    /// (from private networks only for a private address), or removes that rule again. SDK 2.6.
    /// </summary>
    Task<RepackOperationResult> SetRealmAddressAsync(string slug, string address, CancellationToken ct = default);
}
