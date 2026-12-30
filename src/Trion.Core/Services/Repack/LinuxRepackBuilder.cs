using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Trion.Core.Abstractions.Services;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Agent;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Logging;
using Trion.Core.Services.Orchestration;

namespace Trion.Core.Services.Repack;

/// <summary>
/// One server of the Repack Builder: its saved configuration (core, git address, branch, modules, CMake
/// options) and the state of its last build. Its install folder, databases and work folder (source,
/// build) are its own for good, so a later build updates it. Settings key <see cref="LinuxRepackBuilder.Key"/>.
/// </summary>
/// <param name="Id">"s-xxxxxx": the agent's build id too (work folder and unit).</param>
/// <param name="Core">The core's type ("azerothcore", "trinitycore", "cmangos", "vmangos", "ascemu", "other").</param>
/// <param name="Installed">Built once at least: Server Control knows it, and a build is an update.</param>
/// <param name="State">"saved", "queued", "preparing", "building", "succeeded", "failed" or "cancelled".</param>
/// <param name="Updating">The last (or running) build is an update.</param>
/// <param name="DataZip">A zip of map data the user made from their own client (https or a path here); else <see cref="ClientPath"/>.</param>
public sealed record ServerConfig(
    string          Id,
    string          Name,
    string          Core,
    string          RepoUrl,
    string          Branch,
    string          Expansion,
    LinuxRepackBuilder.ModuleSource[] Modules,
    string?         DbRepoUrl,
    string?         ClientPath,
    string[]        Options,
    string          Slug,
    string          InstallDir,
    string          DbPrefix,
    DateTimeOffset  CreatedAt,
    DateTimeOffset  UpdatedAt,
    bool            Installed           = false,
    string          State               = "saved",
    string?         Step                = null,
    DateTimeOffset? QueuedAt            = null,
    DateTimeOffset? StartedAt           = null,
    DateTimeOffset? FinishedAt          = null,
    string?         Error               = null,
    string[]?       Warnings            = null,
    bool            Updating            = false,
    string?         DataZip             = null,
    string[]?       SqlImports          = null,
    string[]?       ConfigValues        = null);

/// <summary>
/// The Repack Builder (Linux): the user's servers, each a saved configuration (any AzerothCore with
/// modules by git address, TrinityCore of any branch and its forks such as ArgusCore, CMaNGOS, vMaNGOS, AscEmu, or another cmake project, from the git address
/// the user gives, with CMake options), built on this machine through Trion Agent's "repack_build" command as the
/// system user trion-games. The first build installs a server; a later one updates it (the newest code of its
/// branch, compiled where it changed, its configuration, maps and characters kept, its database updates applied).
/// Builds wait in a queue and run one at a time (<see cref="TickAsync"/>, also from a background worker).
/// Phoenix's <c>/api/v1/linux-builder/catalog</c> answers every linked account (free): it is the gate, and its cores only
/// fill in the form. Each server gets databases and a user of its own (prefix tb_&lt;id&gt;, a random password kept
/// in the secret store, rights on its databases only), created with Trion's MySQL admin login; once built it is in
/// <see cref="InstalledRepackStore"/> (Custom, Built), so Server Control starts it like a repack.
/// </summary>
public sealed partial class LinuxRepackBuilder
{
    public const string Key = "builder:servers";
    private const int MySqlPort = 3306;

    /// <summary>A CMake option of a core: "switch" (Values: off, on) or "choice" (Values: the choices); Default is one of Values.</summary>
    public sealed record OptionInfo(string Name, string Label, string Description, string Type, string Default, IReadOnlyList<string> Values);

    /// <summary>What the agent's script can build (RepackBuildHandler.Script has a recipe each), with the core's CMake options.</summary>
    public sealed record KindInfo(string Key, string Name, bool TakesModules, bool NeedsClient, bool TakesDbRepo, string Note,
                                  IReadOnlyList<OptionInfo> Options);

    private static OptionInfo BuildType => new("CMAKE_BUILD_TYPE", "Build type",
        "RelWithDebInfo: fast, with symbols for crash reports. Release: fast. Debug: slow, for developers.",
        "choice", "RelWithDebInfo", ["RelWithDebInfo", "Release", "Debug"]);

    private static OptionInfo Switch(string name, string label, string description, bool on, bool onOff = false) =>
        new(name, label, description, "switch", onOff ? (on ? "ON" : "OFF") : (on ? "1" : "0"), onOff ? ["OFF", "ON"] : ["0", "1"]);

    // From each project's own CMake files (cmake/options.cmake, CMakeLists.txt); the defaults are what Trion builds with
    public static readonly IReadOnlyList<KindInfo> Kinds =
    [
        new("azerothcore", "AzerothCore", true, true, false,
            "Built with your modules and its databases filled with dbimport; the maps come from your WoW 3.3.5a client (or a zip of them).",
            [
                BuildType,
                new("SCRIPTS", "Scripts", "How the game scripts are built: static into the server, dynamic as libraries, minimal for tests.",
                    "choice", "static", ["static", "dynamic", "minimal-static", "minimal-dynamic", "none"]),
                new("MODULES", "Modules", "How modules are built in: static into the server, or dynamic as libraries.",
                    "choice", "static", ["static", "dynamic", "none"]),
                new("TOOLS_BUILD", "Tools", "db-only builds dbimport, which fills the databases (keep it, or all); all adds the map extractors.",
                    "choice", "db-only", ["db-only", "all", "maps-only", "none"]),
                new("APPS_BUILD", "Servers", "Which servers to build.", "choice", "all", ["all", "auth-only", "world-only"]),
                Switch("WITH_WARNINGS", "Compiler warnings", "Show every compiler warning (a longer output).", false),
                Switch("WITH_COREDEBUG", "Core debug code", "Extra checks in the core, for developers.", false),
            ]),
        new("trinitycore", "TrinityCore", false, true, false,
            "Any branch (3.3.5, wotlk_classic, cata_classic, master); ArgusCore builds with it too: its world (and hotfixes) database is the release its source names, downloaded from GitHub; the maps come from the matching WoW client (or a zip of them).",
            [
                BuildType,
                new("SCRIPTS", "Scripts", "How the game scripts are built: static into the server, dynamic as libraries, minimal for tests.",
                    "choice", "static", ["static", "dynamic", "minimal-static", "minimal-dynamic", "none"]),
                Switch("SERVERS", "Servers", "Build worldserver and authserver.", true),
                Switch("TOOLS", "Map tools", "The map, vmap and mmap extractors: needed to extract the maps from a client.", true),
                Switch("USE_COREPCH", "Precompiled headers (core)", "Faster to build.", true),
                Switch("USE_SCRIPTPCH", "Precompiled headers (scripts)", "Faster to build.", true),
                Switch("WITH_WARNINGS", "Compiler warnings", "Show every compiler warning (a longer output).", false),
                Switch("WITH_COREDEBUG", "Core debug code", "Extra checks in the core, for developers.", false),
                Switch("WITHOUT_METRICS", "Without metrics", "Leave out the InfluxDB / Grafana metrics.", false),
            ]),
        new("cmangos", "CMaNGOS", false, true, true,
            "Its world database comes from the matching classic-db, tbc-db or wotlk-db repository; the maps from a WoW client on this server.",
            [
                BuildType,
                Switch("BUILD_EXTRACTORS", "Map tools", "The map, vmap and mmap extractors: needed to extract the maps from a client.", true, onOff: true),
                Switch("BUILD_SCRIPTDEV", "ScriptDev2", "The game scripts (off only to build faster).", true, onOff: true),
                Switch("BUILD_PLAYERBOTS", "Playerbots", "The Playerbots mod; its tables are added to the databases.", false, onOff: true),
                Switch("BUILD_AHBOT", "AuctionHouse Bot", "The AuctionHouse Bot mod; its data is added to the databases.", false, onOff: true),
                Switch("PCH", "Precompiled headers", "Faster to build.", true, onOff: true),
                Switch("DEBUG", "Core debug code", "Extra checks in the core, for developers.", false, onOff: true),
                Switch("WARNINGS", "Compiler warnings", "Show every compiler warning (a longer output).", false, onOff: true),
                Switch("BUILD_METRICS", "Metrics", "Data for Grafana.", false, onOff: true),
            ]),
        new("vmangos", "vMaNGOS", false, true, false,
            "Its databases come from vMaNGOS' db_latest release; the maps from a WoW 1.12 client on this server.",
            [
                BuildType,
                Switch("BUILD_EXTRACTORS", "Map tools", "The map, vmap and mmap extractors: needed to extract the maps from a client.", true, onOff: true),
                Switch("USE_SCRIPTS", "Scripts", "The game scripts.", true, onOff: true),
                Switch("BUILD_FOR_HOST_CPU", "For this CPU only", "Faster, but the programs may not run on another machine.", false, onOff: true),
                Switch("BUILD_REALMMERGE", "Realm merge tool", "A tool for merging character databases.", false, onOff: true),
                Switch("ENABLE_MAILSENDER", "Mail sender", "Sends mail through sendgrid.com.", false, onOff: true),
            ]),
        new("ascemu", "AscEmu", false, true, false,
            "One build serves every expansion, Classic to Midnight: the expansion you pick is the one its realm runs. Its world database is AscEmu's OneDB, downloaded from GitHub, and its servers apply their database updates themselves each time they start; the maps come from the matching WoW client (or a zip of them).",
            [
                BuildType,
                Switch("BUILD_TOOLS", "Map tools", "The map, vmap and mmap extractors; built anyway when the maps come from a client.", false, onOff: true),
                Switch("BUILD_ASCEMUSCRIPTS", "Scripts", "The game scripts (instances, quests, events, gossip, spells).", true, onOff: true),
                Switch("BUILD_LUAENGINE", "Lua engine", "Scripts written in Lua.", true, onOff: true),
                Switch("AE_USE_PCH", "Precompiled headers", "Faster to build.", true, onOff: true),
                Switch("BUILD_WITH_WARNINGS", "Compiler warnings", "Show every compiler warning (a longer output).", false, onOff: true),
            ]),
        new("other", "Custom core", false, true, false,
            "Built and installed with cmake; nothing else is known about it, so its databases (SQL imports) and configuration (values for its .conf files) are what you add.",
            [BuildType]),
    ];

    private readonly PhoenixIdentityService    _identity;
    private readonly IAgentClient              _agent;
    private readonly ISettingsRepository       _settings;
    private readonly InstalledRepackStore      _repacks;
    private readonly RepackDatabaseProvisioner _databases;
    private readonly IEmulatorOrchestrator     _orchestrator;
    private readonly ISecretStore              _secrets;
    private readonly ILogger                   _log;
    private readonly HttpClient                _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly SemaphoreSlim             _gate = new(1, 1);
    private readonly SemaphoreSlim             _tick = new(1, 1);   // one TickAsync at a time (page and worker), so a queued build starts once

    public LinuxRepackBuilder(PhoenixIdentityService identity, IAgentClient agent, ISettingsRepository settings,
                              InstalledRepackStore repacks, RepackDatabaseProvisioner databases,
                              IEmulatorOrchestrator orchestrator, ISecretStore secrets, TrionLogger trionLogger)
    {
        _secrets      = secrets;
        _identity     = identity;
        _agent        = agent;
        _settings     = settings;
        _repacks      = repacks;
        _databases    = databases;
        _orchestrator = orchestrator;
        _log          = trionLogger.CreateLogger(nameof(LinuxRepackBuilder));
    }

    public static bool IsSupported => OperatingSystem.IsLinux();

    // -- Catalog ---------------------------------------------------------------------------

    public sealed record Preset(
        [property: JsonPropertyName("slug")]        string Slug,
        [property: JsonPropertyName("name")]        string Name,
        [property: JsonPropertyName("kind")]        string Kind,
        [property: JsonPropertyName("expansion")]   string Expansion,
        [property: JsonPropertyName("git_url")]     string RepoUrl,
        [property: JsonPropertyName("branch")]      string Branch,
        /// <summary>CMaNGOS: its world database repository; Phoenix does not send it (see <see cref="CmangosDbRepo"/>).</summary>
        [property: JsonPropertyName("db_repo_url")] string? DbRepoUrl,
        [property: JsonPropertyName("description")] string? Description);

    public sealed record Catalog(bool Allowed, string Tier, string? Message, IReadOnlyList<Preset> Presets);

    private sealed record CatalogDto(
        [property: JsonPropertyName("message")] string? Message,
        [property: JsonPropertyName("cores")]   List<Preset>? Cores);

    /// <summary>CMaNGOS keeps each expansion's world database in a repository of its own: classic-db, tbc-db, wotlk-db.</summary>
    public static string? CmangosDbRepo(string kind, string expansion) =>
        kind == "cmangos" && expansion is "classic" or "tbc" or "wotlk"
            ? $"https://github.com/cmangos/{expansion}-db.git"
            : null;

    public async Task<Catalog> GetCatalogAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{PhoenixBackend.Host}{ApiEndpoints.LinuxBuilderCatalog}");
            await _identity.AddKeyAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);
            var dto = await resp.Content.ReadFromJsonAsync<CatalogDto>(ct);
            if (resp.StatusCode == HttpStatusCode.Forbidden)
                return new(false, await _identity.GetActiveTierAsync(ct), dto?.Message ?? "The Server Builder needs a Phoenix account (free): link yours under Modules, Browse.", []);
            resp.EnsureSuccessStatusCode();
            var presets = (dto?.Cores ?? [])
                .Select(p => p with
                {
                    Slug      = string.IsNullOrEmpty(p.Slug) ? p.Name.ToLowerInvariant().Replace(' ', '-') : p.Slug,
                    DbRepoUrl = p.DbRepoUrl ?? CmangosDbRepo(p.Kind, p.Expansion),
                })
                .ToList();
            return new(true, "legend", null, presets);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Repack builder catalog: {Error}", ex.Message);
            return new(false, "unknown", $"Phoenix could not be reached: {ex.Message}", []);
        }
    }

    // -- Build tools ---------------------------------------------------------------------------

    public async Task<(bool Supported, string Message, RepackBuildPackage[] Packages)> GetToolsAsync(CancellationToken ct = default)
    {
        var r = await _agent.RunRepackBuildCommandAsync(new RepackBuildCommand("check"), ct);
        return r is null ? (false, "Trion Agent is not running.", []) : (r.Success, r.Output, r.Packages ?? []);
    }

    public async Task<(bool Supported, string Message, RepackBuildPackage[] Packages)> InstallToolsAsync(CancellationToken ct = default)
    {
        var r = await _agent.RunRepackBuildCommandAsync(new RepackBuildCommand("deps"), ct)
                ?? throw new InvalidOperationException("Trion Agent is not running.");
        if (!r.Success) throw new InvalidOperationException($"Installing the build tools failed: {r.Output}");
        return (true, r.Output, r.Packages ?? []);
    }

    // -- Servers ----------------------------------------------------------------------------

    public sealed record ModuleSource(string Name, string RepoUrl);

    /// <summary>What the user sets for a server.</summary>
    public sealed record ServerInput(string Name, string Kind, string RepoUrl, string Branch, string Expansion,
                                     IReadOnlyList<ModuleSource> Modules, string? DbRepoUrl, string? ClientPath,
                                     IReadOnlyList<string> Options, string? DataZip = null,
                                     IReadOnlyList<string>? SqlImports = null, IReadOnlyList<string>? ConfigValues = null);

    public async Task<IReadOnlyList<ServerConfig>> GetServersAsync(CancellationToken ct = default) =>
        [.. (await LoadAsync(ct)).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Saves a new server (<paramref name="id"/> null) or changes one that is not building.</summary>
    public async Task<ServerConfig> SaveAsync(string? id, ServerInput input, CancellationToken ct = default)
    {
        if (!IsSupported) throw new InvalidOperationException("The Server Builder runs on Linux only.");
        var name       = input.Name.Trim();
        var info       = Kinds.FirstOrDefault(k => k.Key == input.Kind) ?? throw new InvalidOperationException($"Unknown core type '{input.Kind}'.");
        var modules    = info.TakesModules ? input.Modules.Select(m => new ModuleSource(m.Name.Trim(), m.RepoUrl.Trim())).ToArray() : [];
        var dbRepoUrl  = info.TakesDbRepo && !string.IsNullOrWhiteSpace(input.DbRepoUrl) ? input.DbRepoUrl.Trim() : null;
        var dataZip    = info.NeedsClient && !string.IsNullOrWhiteSpace(input.DataZip) ? input.DataZip.Trim() : null;
        var clientPath = info.NeedsClient && dataZip is null && !string.IsNullOrWhiteSpace(input.ClientPath) ? input.ClientPath.Trim().TrimEnd('/') : null;
        var options    = input.Options.Select(o => o.Trim()).Where(o => o.Length > 0).Select(o => o.StartsWith("-D") ? o[2..] : o).ToArray();
        var imports    = (input.SqlImports ?? []).Select(i => i.Trim()).Where(i => i.Length > 0).ToArray();
        var values     = (input.ConfigValues ?? []).Select(v => v.Trim()).Where(v => v.Length > 0).ToArray();
        if (!RealmName().IsMatch(name))
            throw new InvalidOperationException("Give the server a name: letters, digits, spaces and . _ - (up to 32).");
        if (input.Modules.Count > 0 && !info.TakesModules)
            throw new InvalidOperationException($"{info.Name} takes no modules: build a fork that has them.");

        var list = await LoadAsync(ct);
        var old  = id is null ? null : list.FirstOrDefault(c => c.Id == id) ?? throw new InvalidOperationException($"No server '{id}'.");
        if (old is { State: "queued" or "preparing" or "building" })
            throw new InvalidOperationException($"{old.Name} is building: change it once the build has ended.");
        if (list.Any(c => c.Id != id && c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            || (await _repacks.GetAllAsync(ct)).Any(r => r.Slug != old?.Slug && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A server or repack named '{name}' already exists.");

        var hex    = old?.Id[2..] ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));
        var server = (old ?? new ServerConfig($"s-{hex}", name, input.Kind, "", "", "", [], null, null, [],
                                              $"build-{Safe(name)}-{hex}", "", $"tb_{hex}", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)) with
        {
            Name = name, Core = input.Kind, RepoUrl = input.RepoUrl.Trim(), Branch = input.Branch.Trim(), Expansion = input.Expansion,
            Modules = modules, DbRepoUrl = dbRepoUrl, ClientPath = clientPath, DataZip = dataZip, Options = options, UpdatedAt = DateTimeOffset.UtcNow,
            SqlImports = imports.Length > 0 ? imports : null, ConfigValues = values.Length > 0 ? values : null,
        };
        server = server with { InstallDir = $"/var/lib/trion/repacks/{server.Slug}" };
        if (old is { Installed: true } && old.Core != server.Core)
            throw new InvalidOperationException("A built server keeps its core's type: remove it, or save a new server.");

        // The same checks as the agent's, so a mistake shows now and not when it builds
        if (RepackBuildChecks.Validate(server.Id, Spec(server, "Check12345678901234", update: false)) is { } problem)
            throw new InvalidOperationException(problem);

        await UpdateAsync(server, ct);
        if (old is { Installed: true } && old.Name != name && await _repacks.GetAsync(server.Slug, ct) is { } repack)
            await _repacks.UpsertAsync(repack with { Name = name }, ct);   // Server Control shows the new name
        return server;
    }

    /// <summary>Queues a build of the server: an install the first time, an update after. It starts as soon as nothing else builds.</summary>
    public async Task<ServerConfig> BuildAsync(string id, CancellationToken ct = default)
    {
        var server = await RequireAsync(id, ct);
        if (server.State is "queued" or "preparing" or "building")
            throw new InvalidOperationException($"{server.Name} is building already.");
        var catalog = await GetCatalogAsync(ct);
        if (!catalog.Allowed) throw new InvalidOperationException(catalog.Message ?? "The Server Builder needs a Phoenix account (free): link yours under Modules, Browse.");

        server = await UpdateAsync(server with
        {
            State = "queued", Step = null, QueuedAt = DateTimeOffset.UtcNow, StartedAt = null, FinishedAt = null,
            Error = null, Warnings = null, Updating = server.Installed,
        }, ct);
        await TickAsync(ct);
        return (await LoadAsync(ct)).First(c => c.Id == id);
    }

    /// <summary>
    /// Follows the build that runs (finishing it once the agent says it ended) and, when none runs, starts the
    /// first queued one. Called by the page and by a background worker, so the queue moves with the page closed.
    /// </summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        await _tick.WaitAsync(ct);
        try
        {
            foreach (var running in (await LoadAsync(ct)).Where(c => c.State == "building"))
                await FollowAsync(running, ct);

            var list = await LoadAsync(ct);
            if (list.Any(c => c.State is "preparing" or "building")) return;
            if (list.Where(c => c.State == "queued").OrderBy(c => c.QueuedAt).FirstOrDefault() is not { } next) return;

            await UpdateAsync(next with { State = "preparing", Step = "tools", StartedAt = DateTimeOffset.UtcNow }, ct);
            _ = Task.Run(() => PrepareAndStartAsync(next));
        }
        finally
        {
            _tick.Release();
        }
    }

    /// <summary>A server with its build's step and percent live from the agent.</summary>
    public async Task<(ServerConfig Server, int? Percent, string Log)> GetLiveAsync(string id, CancellationToken ct = default)
    {
        var server = await RequireAsync(id, ct);
        var status = (await _agent.RunRepackBuildCommandAsync(new RepackBuildCommand("status", id), ct))?.Status;
        if (server.State == "building") server = await FollowAsync(server, ct, status);
        return (server, server.State == "building" ? status?.Percent : null, status?.LogTail ?? "");
    }

    private async Task<ServerConfig> FollowAsync(ServerConfig s, CancellationToken ct, RepackBuildStatus? status = null)
    {
        status ??= (await _agent.RunRepackBuildCommandAsync(new RepackBuildCommand("status", s.Id), ct))?.Status;
        if (status is null) return s;   // agent not reachable: keep what we know
        return status.State switch
        {
            "running"   => s with { Step = status.Step ?? s.Step, Warnings = status.Warnings ?? s.Warnings },
            "succeeded" => await FinishAsync(s with { Warnings = status.Warnings }, ct),
            _           => await UpdateAsync(s with
            {
                State = "failed", Step = status.Step ?? s.Step, FinishedAt = DateTimeOffset.UtcNow, Warnings = status.Warnings,
                Error = $"The {(s.Updating ? "update" : "build")} stopped at the {status.Step ?? "first"} step. Its output shows why.",
            }, ct),
        };
    }

    // Built: register it (again) so Server Control starts it, as the games user that owns the programs
    private async Task<ServerConfig> FinishAsync(ServerConfig s, CancellationToken ct)
    {
        var world = InstalledRepackStore.FindExecutable(s.InstallDir, null, InstalledRepackStore.WorldFallbacks);
        var auth  = InstalledRepackStore.FindExecutable(s.InstallDir, null, InstalledRepackStore.AuthFallbacks);
        await _repacks.UpsertAsync(new InstalledRepack(
            Slug:             s.Slug,
            EmulatorId:       s.Core,
            Name:             s.Name,
            EmulatorName:     EmulatorNameOf(s),
            Expansion:        s.Expansion,
            Version:          "built",
            AccessType:       "legend",
            InstallDirectory: s.InstallDir,
            WorldExecutable:  world,
            AuthExecutable:   auth,
            InstalledAt:      DateTimeOffset.UtcNow,
            Custom:           true,
            Built:            true), ct);
        var warnings = s.Warnings ?? [];
        if (world is null || auth is null)
            warnings = [.. warnings, "No world or auth server program was found in the install folder, so Server Control cannot start it."];
        _log.LogInformation("Server {Name} ({Id}) {What}", s.Name, s.Id, s.Updating ? "updated" : "built");
        var done = await UpdateAsync(s with
        {
            Installed = true, State = "succeeded", Step = "done", FinishedAt = DateTimeOffset.UtcNow, Error = null, Warnings = warnings,
        }, ct);
        _ = Task.Run(() => TickAsync());   // the next one in the queue
        return done;
    }

    private async Task PrepareAndStartAsync(ServerConfig s)
    {
        var ct = CancellationToken.None;
        try
        {
            // Missing build tools first (a no-op when every one is there)
            var tools = await GetToolsAsync(ct);
            if (!tools.Supported) throw new InvalidOperationException(tools.Message);
            if (tools.Packages.Any(p => !p.Installed)) await InstallToolsAsync(ct);

            // An update installs over the programs: its servers stop first
            if (s.Installed)
            {
                s = await UpdateAsync(s with { Step = "stopping" }, ct);
                foreach (var role in new[] { ServerRole.World, ServerRole.Auth })
                    await _orchestrator.StopAsync(ServerProfileRegistry.IdFor(s.Slug, role), ct);
            }

            // Its databases (created once, kept by updates) with the password kept in the secret store
            s = await UpdateAsync(s with { Step = "databases" }, ct);
            var password = _secrets.GetSecret(SecretKey(s.Id));
            if (string.IsNullOrEmpty(password))
            {
                password = Password();
                _secrets.SetSecret(SecretKey(s.Id), password);
            }
            var (ok, message) = await _databases.CreateAsync(Manifest(s, password), ct);
            if (!ok) throw new InvalidOperationException($"Creating the databases failed: {message}");

            var started = await _agent.RunRepackBuildCommandAsync(
                              new RepackBuildCommand("start", s.Id, Spec(s, password, s.Installed)), ct)
                          ?? throw new InvalidOperationException("Trion Agent is not running.");
            if (!started.Success) throw new InvalidOperationException(started.Output);

            await UpdateAsync(s with { State = "building", Step = "clone" }, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Server {Id} could not start building", s.Id);
            await UpdateAsync(s with { State = "failed", FinishedAt = DateTimeOffset.UtcNow, Error = ex.Message }, ct);
            _ = Task.Run(() => TickAsync());
        }
    }

    private static RepackBuildSpec Spec(ServerConfig s, string password, bool update)
    {
        var m = Manifest(s, password);
        return new RepackBuildSpec(
            s.Core, s.RepoUrl, s.Branch, s.Expansion,
            [.. s.Modules.Select(x => new RepackBuildModuleSource(x.Name, x.RepoUrl))], s.DbRepoUrl, s.ClientPath,
            s.InstallDir, "127.0.0.1", MySqlPort, m.DbUser, password,
            m.AuthDatabase, m.WorldDatabase, m.CharDatabase, $"{s.DbPrefix}_logs", s.Name, Jobs(), s.Options, update, s.DataZip,
            HotfixDatabase(s), s.SqlImports, s.ConfigValues);
    }

    public async Task<string> GetLogAsync(string id, CancellationToken ct = default) =>
        (await _agent.RunRepackBuildCommandAsync(new RepackBuildCommand("status", id), ct))?.Status?.LogTail ?? "";

    /// <summary>Stops a running build, or takes a queued one out of the queue.</summary>
    public async Task CancelAsync(string id, CancellationToken ct = default)
    {
        var s = await RequireAsync(id, ct);
        if (s.State == "queued")
        {
            await UpdateAsync(s with { State = s.Installed ? "succeeded" : "saved", QueuedAt = null }, ct);
            return;
        }
        var r = await _agent.RunRepackBuildCommandAsync(new RepackBuildCommand("cancel", id), ct);
        if (r is { Success: false }) throw new InvalidOperationException(r.Output);
        await UpdateAsync(s with { State = "cancelled", FinishedAt = DateTimeOffset.UtcNow }, ct);
        _ = Task.Run(() => TickAsync());
    }

    /// <summary>Stops its servers, drops its databases, deletes its files and forgets it.</summary>
    public async Task RemoveAsync(string id, CancellationToken ct = default)
    {
        var s = await RequireAsync(id, ct);
        if (s.State is "preparing" or "building") throw new InvalidOperationException($"{s.Name} is building: cancel it first.");
        foreach (var role in new[] { ServerRole.World, ServerRole.Auth })
            await _orchestrator.StopAsync(ServerProfileRegistry.IdFor(s.Slug, role), ct);
        var r = await _agent.RunRepackBuildCommandAsync(new RepackBuildCommand("remove", id, InstallDir: s.InstallDir), ct);
        if (r is { Success: false }) throw new InvalidOperationException(r.Output);
        var (ok, message) = await _databases.DropAsync(Manifest(s, ""), ct);
        if (!ok) _log.LogWarning("Server {Id}: dropping its databases failed: {Message}", id, message);
        _secrets.DeleteSecret(SecretKey(id));
        await _repacks.RemoveAsync(s.Slug, ct);
        await ChangeAsync(list => list.RemoveAll(x => x.Id == id), ct);
    }

    private static string SecretKey(string id) => $"builder_db_{id}";

    private async Task<ServerConfig> RequireAsync(string id, CancellationToken ct) =>
        (await LoadAsync(ct)).FirstOrDefault(c => c.Id == id) ?? throw new InvalidOperationException($"No server '{id}'.");

    // -- Helpers ---------------------------------------------------------------------------

    /// <summary>The emulator a server is shown as: ArgusCore is its own, though it builds with TrinityCore's recipe.</summary>
    public static string EmulatorNameOf(ServerConfig s) =>
        s.RepoUrl.Contains("arguscore", StringComparison.OrdinalIgnoreCase) ? "ArgusCore"
        : Kinds.FirstOrDefault(k => k.Key == s.Core)?.Name ?? s.Core;

    /// <summary>TrinityCore's hotfixes database (cata_classic, master, ArgusCore; created for 3.3.5 too, where it stays empty); a custom core may use one.</summary>
    public static string? HotfixDatabase(ServerConfig s) => s.Core is "trinitycore" or "other" ? $"{s.DbPrefix}_hotfixes" : null;

    // CMaNGOS and vMaNGOS have a logs database too, TrinityCore a hotfixes database
    private static RepackManifest Manifest(ServerConfig s, string password) => new()
    {
        EmulatorId     = s.Core,
        BaseType       = s.Core,
        RealmName      = s.Name,
        DbHost         = "127.0.0.1",
        DbPort         = MySqlPort.ToString(),
        DbUser         = s.DbPrefix,
        DbPass         = password,
        AuthDatabase   = $"{s.DbPrefix}_auth",
        WorldDatabase  = $"{s.DbPrefix}_world",
        CharDatabase   = $"{s.DbPrefix}_characters",
        ExtraDatabases = s.Core is "cmangos" or "vmangos" ? [$"{s.DbPrefix}_logs"]
                       : s.Core == "other" ? [$"{s.DbPrefix}_logs", $"{s.DbPrefix}_hotfixes"]
                       : HotfixDatabase(s) is { } hotfixes ? [hotfixes] : [],
    };

    /// <summary>Compile jobs: one per core, but no more than one per 2 GB of memory (a C++ compiler needs that much).</summary>
    public static int Jobs(int? cores = null, long? memoryBytes = null)
    {
        var cpu = cores ?? Environment.ProcessorCount;
        var mem = memoryBytes ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return Math.Clamp(Math.Min(cpu, (int)(mem / (2L * 1024 * 1024 * 1024))), 1, 16);
    }

    public static string Safe(string name)
    {
        var s = new string(name.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        while (s.Contains("--")) s = s.Replace("--", "-");
        return s.Length == 0 ? "repack" : s.Length > 24 ? s[..24].Trim('-') : s;
    }

    private static string Password()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return new string(RandomNumberGenerator.GetItems<char>(chars, 24));
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 ._-]{0,31}$")]
    private static partial Regex RealmName();

    private async Task<List<ServerConfig>> LoadAsync(CancellationToken ct) =>
        await _settings.GetAsync<List<ServerConfig>>(Key, ct) ?? [];

    private async Task<ServerConfig> UpdateAsync(ServerConfig s, CancellationToken ct)
    {
        await ChangeAsync(list =>
        {
            list.RemoveAll(x => x.Id == s.Id);
            list.Add(s);
        }, ct);
        return s;
    }

    private async Task ChangeAsync(Action<List<ServerConfig>> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var list = await LoadAsync(ct);
            change(list);
            await _settings.SetAsync(Key, list, ct);
        }
        finally
        {
            _gate.Release();
        }
    }
}
