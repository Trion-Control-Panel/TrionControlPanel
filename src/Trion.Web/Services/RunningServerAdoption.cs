using Trion.Core.Logging;
using Trion.Core.Services.Orchestration;

namespace Trion.Web.Services;

/// <summary>
/// Windows: game servers keep running while Trion restarts (an update, a restart of its service), and the new
/// Trion knows nothing of them: they showed as stopped, could not be stopped, and an update or uninstall of
/// their repack met files in use. At start every known server that already runs is taken back
/// (<see cref="EmulatorOrchestrator.AdoptRunningAsync"/>). Linux needs none of this: each server is a system
/// unit the agent hands back.
/// </summary>
public sealed class RunningServerAdoption : BackgroundService
{
    private readonly ServerProfileRegistry _registry;
    private readonly EmulatorOrchestrator  _orchestrator;
    private readonly ILogger               _log;

    public RunningServerAdoption(ServerProfileRegistry registry, EmulatorOrchestrator orchestrator, TrionLogger trionLogger)
    {
        _registry     = registry;
        _orchestrator = orchestrator;
        _log          = trionLogger.CreateLogger(nameof(RunningServerAdoption));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The list of installed repacks is in the settings, which may not answer in the first seconds
        for (var attempt = 1; attempt <= 10 && !stoppingToken.IsCancellationRequested; attempt++)
        {
            try
            {
                foreach (var server in await _registry.GetAllAsync(stoppingToken))
                    await _orchestrator.AdoptRunningAsync(server.Profile, stoppingToken);
                return;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _log.LogWarning("Could not look for running game servers (attempt {Attempt}): {Message}", attempt, ex.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(6), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
