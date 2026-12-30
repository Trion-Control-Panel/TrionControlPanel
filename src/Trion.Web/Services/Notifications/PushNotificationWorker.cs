using Microsoft.Extensions.Logging;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Logging;
using Trion.Plugins.Sdk.Infrastructure;
using Trion.Plugins.Sdk.Orchestration;

namespace Trion.Web.Services.Notifications;

/// <summary>
/// Watches game servers, the bundled services and the update checks, and turns
/// changes into push notifications through <see cref="PushNotificationService"/>.
/// </summary>
public sealed class PushNotificationWorker : BackgroundService
{
    private const string NotifiedUpdatesKey = "notifications:updates-sent";

    private readonly PushNotificationService _push;
    private readonly IServerOrchestrator     _servers;
    private readonly IInfrastructureServices _infra;
    private readonly UpdateStatusService     _updates;
    private readonly ISettingsRepository     _settings;
    private readonly ILogger                 _log;
    private readonly Trion.Core.Services.Phoenix.PhoenixMaintenance _maintenance;
    private bool _maintenanceTold;

    private readonly Dictionary<string, ProcessState> _serverStates  = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<InfraService, bool>   _serviceUp     = [];
    private readonly Dictionary<string, string>       _serverNames   = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim                    _updatesGate   = new(1, 1);

    public PushNotificationWorker(
        PushNotificationService push, IServerOrchestrator servers, IInfrastructureServices infra,
        UpdateStatusService updates, ISettingsRepository settings, TrionLogger trionLogger,
        Trion.Core.Services.Phoenix.PhoenixMaintenance maintenance)
    {
        _maintenance = maintenance;
        _push     = push;
        _servers  = servers;
        _infra    = infra;
        _updates  = updates;
        _settings = settings;
        _log      = trionLogger.CreateLogger(nameof(PushNotificationWorker));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _updates.Changed += OnUpdatesChanged;
        _maintenance.Changed += OnMaintenanceChanged;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            do
            {
                try
                {
                    await CheckServersAsync(stoppingToken);
                    await CheckServicesAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Push notification check failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        finally
        {
            _updates.Changed -= OnUpdatesChanged;
            _maintenance.Changed -= OnMaintenanceChanged;
        }
    }

    // -- Flying Phoenix in maintenance ---------------------------------------------

    private void OnMaintenanceChanged() => _ = NotifyMaintenanceAsync();

    /// <summary>One notice when Phoenix's API goes into maintenance and one when it is back (not for the website alone).</summary>
    private async Task NotifyMaintenanceAsync()
    {
        try
        {
            var paused = _maintenance.Kind == Trion.Core.Services.Phoenix.PhoenixMaintenanceKind.Api;
            if (paused == _maintenanceTold) return;
            _maintenanceTold = paused;
            if (paused)
                await _push.NotifyTopicAsync("phoenix-maintenance", true, "Flying Phoenix is in maintenance",
                    (_maintenance.Message is { } text ? text + " " : "") + "The store, downloads and update checks are back when it is done. Your servers are not affected.");
            else
                await _push.NotifyTopicAsync("phoenix-maintenance", true, "Flying Phoenix is back",
                    "The store, downloads and update checks work again.");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Maintenance notification failed");
        }
    }

    // -- Game servers ------------------------------------------------------------

    private async Task CheckServersAsync(CancellationToken ct)
    {
        foreach (var s in _servers.GetAllStatuses())
        {
            var had = _serverStates.TryGetValue(s.ProfileId, out var before);
            _serverStates[s.ProfileId] = s.State;
            if (!had || before == s.State) continue;

            var name = await ServerNameAsync(s.ProfileId, ct);
            switch (s.State)
            {
                case ProcessState.Crashed:
                    await _push.NotifyAsync(NotificationKind.ServerCrashed, $"{name} crashed",
                        s.LastError ?? "The server process exited unexpectedly.", "/", ct);
                    break;
                case ProcessState.Running when before is ProcessState.Starting or ProcessState.Restarting:
                    await _push.NotifyAsync(NotificationKind.ServerStartStop, $"{name} is online",
                        "The server started.", "/", ct);
                    break;
                case ProcessState.Stopped when before is ProcessState.Running or ProcessState.Stopping:
                    await _push.NotifyAsync(NotificationKind.ServerStartStop, $"{name} stopped",
                        "The server was stopped.", "/", ct);
                    break;
            }
        }
    }

    private async Task<string> ServerNameAsync(string profileId, CancellationToken ct)
    {
        if (!_serverNames.ContainsKey(profileId))
        {
            foreach (var p in await _servers.GetProfilesAsync(ct))
                _serverNames[p.Id] = $"{p.RepackName} {(p.Role == ServerRole.Auth ? "Auth" : "World")}";
        }
        return _serverNames.GetValueOrDefault(profileId, profileId);
    }

    // -- MySQL / web server --------------------------------------------------------

    private async Task CheckServicesAsync(CancellationToken ct)
    {
        foreach (var s in _infra.GetStatuses().Where(s => s.IsManaged && s.IsInstalled && !s.IsBusy))
        {
            var had = _serviceUp.TryGetValue(s.Service, out var wasUp);
            _serviceUp[s.Service] = s.IsProcessRunning;
            if (had && wasUp && !s.IsProcessRunning)
                await _push.NotifyAsync(NotificationKind.ServiceStopped, $"{s.DisplayName} stopped",
                    "Game servers that need it will not work until it runs again.", "/", ct);
        }
    }

    // -- Updates -------------------------------------------------------------------

    private void OnUpdatesChanged() => _ = NotifyUpdatesAsync();

    /// <summary>One notification per new version; versions already announced are remembered across restarts.</summary>
    private async Task NotifyUpdatesAsync()
    {
        await _updatesGate.WaitAsync();
        try
        {
            var available = new List<(string Key, string Text)>();
            if (_updates.TrionRelease is { } r)
                available.Add(($"trion:{r.Version}", $"Trion Control Panel v{r.Version}"));
            foreach (var m in _updates.ModuleUpdates)
                available.Add(($"module:{m.Slug}:{m.NewVersion}", $"{m.Name} v{m.NewVersion}"));
            if (available.Count == 0) return;

            var sent  = (await _settings.GetAsync<List<string>>(NotifiedUpdatesKey) ?? []).ToHashSet();
            var fresh = available.Where(a => !sent.Contains(a.Key)).ToList();
            if (fresh.Count == 0) return;

            var title = fresh.Count == 1 ? "Update available" : $"{fresh.Count} updates available";
            await _push.NotifyAsync(NotificationKind.UpdatesAvailable, title,
                string.Join(", ", fresh.Select(f => f.Text)), "/settings");

            // Keep only keys still on offer so the list does not grow forever
            await _settings.SetAsync(NotifiedUpdatesKey, available.Select(a => a.Key).ToList());
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Update notification failed");
        }
        finally
        {
            _updatesGate.Release();
        }
    }
}
