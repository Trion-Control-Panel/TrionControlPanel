using Trion.Core.Logging;
using Trion.Core.Plugins;
using Trion.Plugins.Sdk;

namespace Trion.Web.Services;

/// <summary>
/// Runs the background tasks modules register (<see cref="PluginBackgroundTask"/>): those of
/// modules loaded at startup once the app has started, and those of modules installed later
/// as soon as they register. A task is cancelled when its module is removed and when Trion
/// stops.
/// </summary>
public sealed class ModuleTaskRunner : IHostedService
{
    private readonly PluginNavRegistry _registry;
    private readonly IServiceProvider  _services;
    private readonly ILogger           _log;
    private readonly Lock              _gate = new();
    private readonly Dictionary<PluginBackgroundTask, (CancellationTokenSource Cts, Task Task)> _running = [];
    private bool _started;

    public ModuleTaskRunner(PluginNavRegistry registry, IServiceProvider services, TrionLogger trionLogger)
    {
        _registry = registry;
        _services = services;
        _log      = trionLogger.CreateLogger(nameof(ModuleTaskRunner));
    }

    public Task StartAsync(CancellationToken ct)
    {
        lock (_gate) _started = true;
        _registry.Changed += Reconcile;
        Reconcile();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _registry.Changed -= Reconcile;
        List<Task> tasks;
        lock (_gate)
        {
            _started = false;
            foreach (var (cts, _) in _running.Values) cts.Cancel();
            tasks = [.. _running.Values.Select(r => r.Task)];
            _running.Clear();
        }
        await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
    }

    private void Reconcile()
    {
        var wanted = _registry.BackgroundTasks;
        lock (_gate)
        {
            if (!_started) return;

            foreach (var gone in _running.Keys.Where(t => !wanted.Any(w => ReferenceEquals(w.Task, t))).ToList())
            {
                _running[gone].Cts.Cancel();
                _running.Remove(gone);
                _log.LogInformation("Module task stopped: {Name}", gone.Name);
            }

            foreach (var (owner, task) in wanted)
            {
                if (_running.ContainsKey(task)) continue;
                var cts = new CancellationTokenSource();
                _running[task] = (cts, Task.Run(() => RunAsync(owner, task, cts.Token)));
                _log.LogInformation("Module task started: {Name}", task.Name);
            }
        }
    }

    private async Task RunAsync(string? owner, PluginBackgroundTask task, CancellationToken ct)
    {
        try
        {
            await task.Run(_services, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // removed or stopping
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Module task {Name} ({Owner}) failed and stopped.", task.Name, owner ?? "host");
        }
    }
}
