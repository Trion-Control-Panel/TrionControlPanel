using Trion.Plugins.Sdk.Components;
using Trion.Plugins.Sdk.Infrastructure;
using Trion.Plugins.Sdk.Localization;
using Trion.Plugins.Sdk.Monitoring;

namespace Trion.Plugins.Sdk.Orchestration;

/// <summary>A server profile with its current status (null: not started since the host started). SDK 2.6.</summary>
public sealed record ServerView(ServerProfile Profile, OrchestratorStatus? Status)
{
    public string       Id    => Profile.Id;
    public ProcessState State => Status?.State ?? ProcessState.Stopped;

    /// <summary>Running, or on its way there (starting, restarting): stop is the action that applies.</summary>
    public bool IsActive => Status.IsActive();

    /// <summary>"Auth" or "World".</summary>
    public string RoleName => Profile.Role == ServerRole.Auth ? "Auth" : "World";

    /// <summary>"AzerothCore WotLK World".</summary>
    public string Title => $"{Profile.RepackName} {RoleName}";

    /// <summary>The state and the words for it ("Running 2h 5m", "Crashed: ...").</summary>
    public StatusInfo Describe() => Status.Describe();
}

/// <summary>
/// What every module that shows or controls game servers needs, in one place: servers with
/// their status, the state colours and words, and starting or stopping everything in the
/// right order (the database first on start, last on stop). SDK 2.6.
/// </summary>
public static class ServerOrchestratorExtensions
{
    /// <summary>Running, starting or restarting.</summary>
    public static bool IsActive(this OrchestratorStatus? status) =>
        status?.State is ProcessState.Running or ProcessState.Starting or ProcessState.Restarting;

    public static StatusState ToStatus(this ProcessState state) => state switch
    {
        ProcessState.Running                                                       => StatusState.Up,
        ProcessState.Crashed                                                       => StatusState.Down,
        ProcessState.Starting or ProcessState.Stopping or ProcessState.Restarting  => StatusState.Busy,
        _                                                                          => StatusState.Neutral,
    };

    /// <summary>(Up, "Running 2h 5m"), (Busy, "Starting..."), (Down, "Crashed: ..."), (Neutral, "Stopped"), in Trion's language.</summary>
    public static StatusInfo Describe(this OrchestratorStatus? status) => status?.State switch
    {
        ProcessState.Running when status.StartedAt is { } at
            => new(StatusState.Up, SdkText.T("Running {0}", MetricsFormatter.FormatDuration(DateTimeOffset.Now - at))),
        ProcessState.Running => new(StatusState.Up, SdkText.T("Running")),
        ProcessState.Starting   => new(StatusState.Busy, SdkText.T("Starting...")),
        ProcessState.Stopping   => new(StatusState.Busy, SdkText.T("Stopping...")),
        ProcessState.Restarting => new(StatusState.Busy, SdkText.T("Restarting...")),
        ProcessState.Crashed => new(StatusState.Down, string.IsNullOrEmpty(status.LastError) ? SdkText.T("Crashed") : SdkText.T("Crashed: {0}", status.LastError)),
        _                    => new(StatusState.Neutral, SdkText.T("Stopped")),
    };

    /// <summary>
    /// Every server the host can start, with its status, sorted by repack, then auth before
    /// world. Empty when no orchestration is available (instead of throwing).
    /// </summary>
    public static async Task<IReadOnlyList<ServerView>> GetServersAsync(this IServerOrchestrator orchestrator, CancellationToken ct = default)
    {
        try
        {
            var statuses = orchestrator.GetAllStatuses()
                .ToDictionary(s => s.ProfileId, StringComparer.OrdinalIgnoreCase);
            var profiles = await orchestrator.GetProfilesAsync(ct);
            return [.. profiles.OrderBy(p => p.RepackName, StringComparer.OrdinalIgnoreCase)
                               .ThenBy(p => p.Role == ServerRole.Auth ? 0 : 1)
                               .Select(p => new ServerView(p, statuses.GetValueOrDefault(p.Id)))];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>
    /// The repack that runs: the chosen one while it is installed, else the first; null when none
    /// is installed. With more than one repack, Start all starts this one only. SDK 2.6.
    /// </summary>
    public static async Task<string?> GetActiveRepackAsync(this IServerOrchestrator orchestrator, CancellationToken ct = default) =>
        ActiveRepack(await orchestrator.GetServersAsync(ct), await ChosenAsync(orchestrator, ct));

    /// <summary>The repack that runs among <paramref name="servers"/> (see <see cref="GetActiveRepackAsync"/>).</summary>
    public static string? ActiveRepack(IReadOnlyList<ServerView> servers, string? chosen) =>
        chosen is not null && servers.Any(s => s.Profile.RepackSlug == chosen) ? chosen
        : servers.FirstOrDefault()?.Profile.RepackSlug;

    private static async Task<string?> ChosenAsync(IServerOrchestrator orchestrator, CancellationToken ct)
    {
        try
        {
            return await orchestrator.GetChosenRepackAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Starts everything that is not running: the database (when Trion manages it and it is
    /// installed), then the auth and world servers of the repack that runs (<see cref="GetActiveRepackAsync"/>): repacks share their ports. One failure
    /// does not stop the rest; each is handed to <paramref name="onError"/>.
    /// </summary>
    public static async Task StartAllAsync(this IServerOrchestrator orchestrator, IInfrastructureServices? infra = null,
                                           Action<string, Exception>? onError = null, CancellationToken ct = default)
    {
        if (infra?.GetStatuses().FirstOrDefault(s => s.Service == InfraService.Database && s.IsManaged && s.IsInstalled)
                is { IsProcessRunning: false } db)
        {
            if (await TryAsync(() => infra.StartAsync(InfraService.Database, ct), db.DisplayName, onError))
                await Task.Delay(1500, ct);   // give mysqld a moment to accept connections
        }

        var servers = await orchestrator.GetServersAsync(ct);
        var active  = ActiveRepack(servers, await ChosenAsync(orchestrator, ct));
        // Auth first: AzerothCore's authserver marks every realm offline as it starts, and one whose world server is
        // still loading (flag 1) then has flag 3, which it skips; with no realm left it exits
        foreach (var s in servers.OrderBy(s => s.Profile.Role == ServerRole.Auth ? 0 : 1).Where(s => !s.IsActive && s.Profile.RepackSlug == active))
            await TryAsync(() => orchestrator.StartAsync(s.Id, ct), s.Title, onError);
    }

    /// <summary>Stops every running server (world, then auth), then the database when Trion manages it.</summary>
    public static async Task StopAllAsync(this IServerOrchestrator orchestrator, IInfrastructureServices? infra = null,
                                          Action<string, Exception>? onError = null, CancellationToken ct = default)
    {
        foreach (var s in (await orchestrator.GetServersAsync(ct)).OrderBy(s => s.Profile.Role == ServerRole.World ? 0 : 1).Where(s => s.IsActive))
            await TryAsync(() => orchestrator.StopAsync(s.Id, ct), s.Title, onError);

        // Not the database Trion keeps its own settings in: that would stop Trion too
        if (infra?.GetStatuses().FirstOrDefault(s => s.Service == InfraService.Database && s.IsManaged)
                is { IsProcessRunning: true, HoldsTrionSettings: false } db)
        {
            await Task.Delay(500, ct);
            await TryAsync(() => infra.StopAsync(InfraService.Database, ct), db.DisplayName, onError);
        }
    }

    private static async Task<bool> TryAsync(Func<Task> action, string what, Action<string, Exception>? onError)
    {
        try
        {
            await action();
            return true;
        }
        catch (Exception e) when (onError is not null && e is not OperationCanceledException)
        {
            onError(what, e);
            return false;
        }
    }
}
