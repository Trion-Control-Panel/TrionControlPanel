using Trion.Core.Abstractions.Monitoring;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Services.Orchestration;
using CoreServices = Trion.Core.Abstractions.Services;
using SdkOrchestration = Trion.Plugins.Sdk.Orchestration;

namespace Trion.Web.Services;

/// <summary>
/// Exposes the host's <see cref="CoreServices.IEmulatorOrchestrator"/> to plugins
/// through the stable <see cref="SdkOrchestration.IServerOrchestrator"/> contract.
/// Starting is by profile id only: the id is resolved through
/// <see cref="ServerProfileRegistry"/> (installed repacks), so the executable path
/// always comes from the host, never from the plugin. Running servers' processes are
/// tracked by the <see cref="IProcessMonitor"/>, so their CPU and RAM show up in
/// <see cref="Trion.Plugins.Sdk.Monitoring.IMetricsChannelAccessor.LastProcess"/> (by PID).
/// </summary>
public sealed class PluginServerOrchestratorAdapter : SdkOrchestration.IServerOrchestrator
{
    private readonly CoreServices.IEmulatorOrchestrator _inner;
    private readonly ServerProfileRegistry              _registry;
    private readonly IProcessMonitor                    _processes;
    private readonly ISettingsRepository                _settings;

    /// <summary>The repack chosen to run when several are installed (Settings → Server Control).</summary>
    private const string ChosenRepackKey = "servers:active_repack";

    public PluginServerOrchestratorAdapter(CoreServices.IEmulatorOrchestrator inner, ServerProfileRegistry registry,
                                           IProcessMonitor processes, ISettingsRepository settings)
    {
        _inner     = inner;
        _registry  = registry;
        _processes = processes;
        _settings  = settings;
    }

    public Task<string?> GetChosenRepackAsync(CancellationToken ct = default) =>
        _settings.GetAsync<string>(ChosenRepackKey, ct);

    public async Task ChooseRepackAsync(string repackSlug, CancellationToken ct = default)
    {
        if (!(await _registry.GetAllAsync(ct)).Any(s => s.Repack.Slug.Equals(repackSlug, StringComparison.OrdinalIgnoreCase)))
            throw new KeyNotFoundException($"No installed repack '{repackSlug}'.");
        await _settings.SetAsync(ChosenRepackKey, repackSlug, ct);
    }

    public IReadOnlyList<SdkOrchestration.OrchestratorStatus> GetAllStatuses()
    {
        var statuses = _inner.GetAllStatuses().Select(Map).ToArray();
        foreach (var s in statuses)
            if (s.State == SdkOrchestration.ProcessState.Running && s.Pid is { } pid)
                _processes.Track(pid);   // no-op when already tracked; a dead PID drops out by itself
        return statuses;
    }

    public async Task<IReadOnlyList<SdkOrchestration.ServerProfile>> GetProfilesAsync(CancellationToken ct = default) =>
        (await _registry.GetAllAsync(ct)).Select(s => new SdkOrchestration.ServerProfile(
            Id:          s.Id,
            DisplayName: s.Profile.DisplayName,
            Role:        s.Role == ServerRole.World ? SdkOrchestration.ServerRole.World : SdkOrchestration.ServerRole.Auth,
            RepackSlug:  s.Repack.Slug,
            RepackName:  s.Repack.Name)).ToArray();

    public async Task StartAsync(string profileId, CancellationToken ct = default)
    {
        var server = await _registry.FindAsync(profileId, ct)
            ?? throw new KeyNotFoundException($"No registered server profile '{profileId}'.");
        await _inner.StartAsync(server.Profile, ct);
    }

    public Task StopAsync(string profileId, CancellationToken ct = default) =>
        _inner.StopAsync(profileId, ct);

    public async Task RestartAsync(string profileId, CancellationToken ct = default)
    {
        // The orchestrator only knows profiles started at least once -- start fresh ones.
        if (_inner.GetAllStatuses().Any(s => s.ProfileId.Equals(profileId, StringComparison.OrdinalIgnoreCase)))
            await _inner.RestartAsync(profileId, ct);
        else
            await StartAsync(profileId, ct);
    }

    private static SdkOrchestration.OrchestratorStatus Map(CoreServices.OrchestratorStatus s) => new(
        ProfileId:    s.ProfileId,
        State:        MapState(s.State),
        Pid:          s.Pid,
        StartedAt:    s.StartedAt,
        RestartCount: s.RestartCount,
        LastError:    s.LastError);

    private static SdkOrchestration.ProcessState MapState(CoreServices.ProcessState state) => state switch
    {
        CoreServices.ProcessState.Stopped    => SdkOrchestration.ProcessState.Stopped,
        CoreServices.ProcessState.Running    => SdkOrchestration.ProcessState.Running,
        CoreServices.ProcessState.Starting   => SdkOrchestration.ProcessState.Starting,
        CoreServices.ProcessState.Stopping   => SdkOrchestration.ProcessState.Stopping,
        CoreServices.ProcessState.Crashed    => SdkOrchestration.ProcessState.Crashed,
        CoreServices.ProcessState.Restarting => SdkOrchestration.ProcessState.Restarting,
        _                                     => SdkOrchestration.ProcessState.Stopped,
    };
}
