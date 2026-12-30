namespace Trion.Plugins.Sdk.Orchestration;

/// <summary>
/// Access to the host's emulator process orchestrator.
/// Plugins start servers <b>by profile id only</b>: the host resolves the id
/// against the profiles it registered itself (one world + one auth server per
/// installed repack) and launches through the Agent's command allowlist. There
/// is deliberately no way to pass an executable path or arguments.
/// </summary>
public interface IServerOrchestrator
{
    /// <summary>Statuses of profiles started at least once since the host started.</summary>
    IReadOnlyList<OrchestratorStatus> GetAllStatuses();

    /// <summary>Every profile the host can start, whether or not it has been started yet.</summary>
    Task<IReadOnlyList<ServerProfile>> GetProfilesAsync(CancellationToken ct = default);

    /// <summary>Starts a registered profile. Throws <see cref="KeyNotFoundException"/> for an unknown id.</summary>
    Task StartAsync(string profileId, CancellationToken ct = default);

    Task StopAsync(string profileId, CancellationToken ct = default);

    /// <summary>Restarts a profile, or starts it when it has not been started yet.</summary>
    Task RestartAsync(string profileId, CancellationToken ct = default);

    /// <summary>
    /// The repack (slug) chosen to run when more than one is installed: Start all starts its servers
    /// only (repacks share their ports) and the bottom bar shows it. Null when none is chosen; use
    /// <see cref="ServerOrchestratorExtensions.GetActiveRepackAsync"/>, which falls back to the first. SDK 2.6.
    /// </summary>
    Task<string?> GetChosenRepackAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>Chooses the repack to run (an installed repack's slug). SDK 2.6.</summary>
    Task ChooseRepackAsync(string repackSlug, CancellationToken ct = default) => Task.CompletedTask;
}
