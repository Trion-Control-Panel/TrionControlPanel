namespace Trion.Plugins.Sdk.Repack;

/// <summary>A type of core the builder knows how to build and set up.</summary>
/// <param name="Key">"azerothcore", "trinitycore", "cmangos", "vmangos", "ascemu" or "other" (a custom core: its databases and configuration from the server's SqlImports and ConfigValues).</param>
/// <param name="TakesModules">Modules can be cloned into its source (AzerothCore).</param>
/// <param name="NeedsClient">It takes map data: extracted from a WoW client folder on this server, or a zip of it (all but "other").
/// Trion provides no game data.</param>
/// <param name="TakesDbRepo">Its world database comes from a repository of its own (CMaNGOS: classic-db, tbc-db, wotlk-db).</param>
/// <param name="Note">What the builder does for it, in a sentence.</param>
/// <param name="Options">Its CMake options (from the project's own CMake files), with what Trion builds with by default.</param>
public sealed record BuilderKind(string Key, string Name, bool TakesModules, bool NeedsClient, bool TakesDbRepo, string Note,
                                 IReadOnlyList<BuilderOption> Options);

/// <summary>A core's CMake option.</summary>
/// <param name="Type">"switch" (<paramref name="Values"/>: off, on) or "choice" (<paramref name="Values"/>: the choices).</param>
/// <param name="Default">What Trion builds with when it is left alone; one of <paramref name="Values"/>.</param>
public sealed record BuilderOption(string Name, string Label, string Description, string Type, string Default, IReadOnlyList<string> Values);

/// <summary>A core Phoenix suggests, filling in the form: its type, git address and branch.</summary>
public sealed record BuilderPreset(
    string                        Slug,
    string                        Name,
    string                        Kind,
    string                        Expansion,
    string                        RepoUrl,
    string                        Branch,
    string?                       DbRepoUrl,
    string                        Description);

/// <summary>What Phoenix lets this account build.</summary>
/// <param name="Allowed">False for any tier but Legend (then <paramref name="Message"/> says why).</param>
/// <param name="Tier">The account's tier as Phoenix sees it.</param>
public sealed record BuilderCatalog(bool Allowed, string Tier, string? Message, IReadOnlyList<BuilderKind> Kinds, IReadOnlyList<BuilderPreset> Presets);

/// <summary>A module by its git address.</summary>
public sealed record BuildModuleSource(string Name, string RepoUrl);

/// <summary>A server's saved configuration: what is built, and how.</summary>
/// <param name="Name">The server's name: Server Control shows it, and it is the realm's name.</param>
/// <param name="Kind">The core's type (<see cref="BuilderKind.Key"/>): how it is built and set up.</param>
/// <param name="RepoUrl">The core's git address (https), the user's own fork too.</param>
/// <param name="Expansion">"classic", "tbc", "wotlk", and for TrinityCore, AscEmu and custom cores also "cata", "mop", "wod", "legion", "bfa", "sl", "df", "tww", "midnight".</param>
/// <param name="Modules">Modules by git address (AzerothCore only).</param>
/// <param name="DbRepoUrl">CMaNGOS: its world database repository.</param>
/// <param name="ClientPath">A WoW client folder on this server to extract the maps from.</param>
/// <param name="CmakeOptions">CMake options, "NAME=VALUE" each (the core's own and any other); they win over Trion's defaults.
/// Values hold letters, digits and _ . / + : , - only; the install folder is Trion's.</param>
/// <param name="DataZip">Instead of <paramref name="ClientPath"/>: a zip of map data the user made from their own client (dbc, maps,
/// vmaps, mmaps), an https address or a full path on this server. With neither, the maps are copied in later by hand.</param>
/// <param name="SqlImports">SQL run into its databases on the first build, after the core's own, in order (SDK 2.10): "database|source", the
/// database auth, world, characters, logs or hotfixes, the source a file or folder of its source (a relative path: every .sql in a folder,
/// by name) or an https address of a .sql, .gz, .zip or .7z. What a custom core ("other") needs to get its databases.</param>
/// <param name="ConfigValues">Keys set in its .conf files after the build (SDK 2.10): "file.conf|Key|Value", a key that is not there is added.
/// In a value {db:auth}, {db:world}, {db:characters}, {db:logs}, {db:hotfixes} become the database's login ("host;port;user;password;name"),
/// {db} the login alone, {data} the data folder and {logs} the logs folder.</param>
public sealed record BuildServerConfig(
    string                            Name,
    string                            Kind,
    string                            RepoUrl,
    string                            Branch,
    string                            Expansion,
    IReadOnlyList<BuildModuleSource>  Modules,
    string?                           DbRepoUrl,
    string?                           ClientPath,
    IReadOnlyList<string>             CmakeOptions,
    string?                           DataZip = null,
    IReadOnlyList<string>?            SqlImports = null,
    IReadOnlyList<string>?            ConfigValues = null)
{
    /// <summary>The constructor of SDK 2.9 and before, kept for modules built against it.</summary>
    public BuildServerConfig(string Name, string Kind, string RepoUrl, string Branch, string Expansion, IReadOnlyList<BuildModuleSource> Modules,
                             string? DbRepoUrl, string? ClientPath, IReadOnlyList<string> CmakeOptions, string? DataZip)
        : this(Name, Kind, RepoUrl, Branch, Expansion, Modules, DbRepoUrl, ClientPath, CmakeOptions, DataZip, null, null) { }
}

public sealed record BuildTool(string Name, bool Installed);

/// <summary>A WoW client the user uploaded (as a zip, with the SDK's ZipUpload): its folder holds Data/ for the map extractors.</summary>
public sealed record UploadedClient(string Name, string Path, long SizeBytes, DateTimeOffset UploadedAt);

/// <summary>The build tools on this server.</summary>
public sealed record BuildTools(bool Supported, string Message, IReadOnlyList<BuildTool> Tools)
{
    public bool Ready => Supported && Tools.Count > 0 && Tools.All(t => t.Installed);
}

/// <summary>Where a server's build stands; Saved: not built since it was saved.</summary>
public enum RepackBuildState { Saved, Queued, Preparing, Building, Succeeded, Failed, Cancelled }

/// <summary>One server of the builder: its saved configuration and its last build.</summary>
/// <param name="Id">The server's id ("s-xxxxxx").</param>
/// <param name="Installed">Built once at least: Server Control knows it, and the next build is an update.</param>
/// <param name="Step">The build's step: tools, stopping, databases, clone, configure, compile, install, config, data, database, done.</param>
/// <param name="Percent">The compile's percent while it shows one.</param>
/// <param name="Updating">The last (or running) build is an update.</param>
/// <param name="Warnings">What it could not do but did not fail on (no maps without a client folder, ...).</param>
/// <param name="RepackId">Its id in Server Control, once built.</param>
public sealed record BuildServer(
    string                 Id,
    BuildServerConfig      Config,
    bool                   Installed,
    RepackBuildState       State,
    string?                Step,
    int?                   Percent,
    bool                   Updating,
    DateTimeOffset?        StartedAt,
    DateTimeOffset?        FinishedAt,
    string?                Error,
    IReadOnlyList<string>  Warnings,
    string?                RepackId,
    DateTimeOffset         UpdatedAt);

/// <summary>
/// Builds WoW servers from git on this Linux server (Repack Builder module, Legend only). The user keeps a list
/// of servers, each a saved configuration (any AzerothCore with modules by git address, TrinityCore 3.3.5,
/// CMaNGOS or vMaNGOS from the git address they give, their own fork too, or another cmake project, with CMake
/// options). Building one installs it; building it again updates it (the newest code of its branch, compiled
/// where it changed, its configuration, maps and characters kept, its database updates applied). Builds wait in
/// a queue and run one at a time; a built server is a repack Server Control starts. Runs through Trion Agent as
/// the system user trion-games, never root. Actions throw <see cref="InvalidOperationException"/> with the
/// reason. SDK 2.6.
/// </summary>
public interface IRepackBuilder
{
    /// <summary>False where it cannot build (not Linux, or no Trion Agent).</summary>
    bool IsSupported { get; }

    /// <summary>Whether this account may build (Legend), the core types, and Phoenix's suggested cores (modules are the user's own, by git address).</summary>
    Task<BuilderCatalog> GetCatalogAsync(CancellationToken ct = default);

    /// <summary>Which build tools are installed.</summary>
    Task<BuildTools> GetToolsAsync(CancellationToken ct = default);

    /// <summary>Installs the missing build tools (minutes; a large download).</summary>
    Task<BuildTools> InstallToolsAsync(CancellationToken ct = default);

    /// <summary>Every server, by name, with its build's state read from the agent.</summary>
    Task<IReadOnlyList<BuildServer>> GetServersAsync(CancellationToken ct = default);

    /// <summary>Saves a new server (<paramref name="id"/> null) or changes one that is not building.</summary>
    Task<BuildServer> SaveServerAsync(string? id, BuildServerConfig config, CancellationToken ct = default);

    /// <summary>Queues a build of the server: an install the first time, an update after (missing build tools are installed first).</summary>
    Task<BuildServer> BuildAsync(string id, CancellationToken ct = default);

    /// <summary>The last lines of the server's last build output.</summary>
    Task<string> GetLogAsync(string id, CancellationToken ct = default);

    /// <summary>Stops its running build, or takes it out of the queue.</summary>
    Task CancelAsync(string id, CancellationToken ct = default);

    /// <summary>Stops its game servers, drops its databases, deletes its files and forgets it.</summary>
    Task RemoveAsync(string id, CancellationToken ct = default);

    /// <summary>The WoW clients the user uploaded, to extract the maps from (their <see cref="UploadedClient.Path"/> is a ClientPath).</summary>
    Task<IReadOnlyList<UploadedClient>> GetClientsAsync(CancellationToken ct = default);

    /// <summary>Unpacks an uploaded zip of a WoW client (the whole client, its Data folder or the MPQs alone; minutes for 15 GB).</summary>
    Task<UploadedClient> ImportClientAsync(string uploadId, string name, CancellationToken ct = default);

    /// <summary>Deletes an uploaded client (servers that named it need another client or their maps already extracted).</summary>
    Task RemoveClientAsync(string name, CancellationToken ct = default);

    /// <summary>Keeps an uploaded map data zip; its path, for <see cref="BuildServerConfig.DataZip"/>.</summary>
    Task<string> ImportDataZipAsync(string uploadId, CancellationToken ct = default);
}
