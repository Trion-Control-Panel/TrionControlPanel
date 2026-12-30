using Microsoft.Extensions.Logging;
using Trion.Core.Logging;
using Trion.Core.Plugins;

namespace Trion.Web.Services;

/// <summary>
/// Keeps installed Modules up to date, as set in Settings → Updates:
/// <list type="bullet">
///   <item>Automatic: downloads every newer version except excluded modules.</item>
///   <item>Notify only: checks and lists what is available, installs nothing.</item>
///   <item>Manual: never checks by itself.</item>
/// </list>
/// Each download is signature-verified by <see cref="PluginInstaller"/>, which swaps the
/// module while Trion Control Panel runs (ModuleRuntime).
/// </summary>
public sealed class ModuleAutoUpdateWorker : BackgroundService
{
    private readonly PluginStoreService     _store;
    private readonly PluginInstaller        _installer;
    private readonly UpdatePreferencesStore _prefs;
    private readonly UpdateStatusService    _status;
    private readonly ILogger                _log;

    public ModuleAutoUpdateWorker(
        PluginStoreService store, PluginInstaller installer, UpdatePreferencesStore prefs,
        UpdateStatusService status, TrionLogger trionLogger)
    {
        _store     = store;
        _installer = installer;
        _prefs     = prefs;
        _status    = status;
        _log       = trionLogger.CreateLogger(nameof(ModuleAutoUpdateWorker));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Give startup (and the guest-key fetch) time to finish
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);

            // Ticks every minute so a changed mode or interval applies without a restart
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            do
            {
                var prefs = await _prefs.GetAsync(stoppingToken);
                if (prefs.ModulesMode == UpdateMode.Manual) continue;

                var due = _status.ModulesCheckedAt is not { } last
                       || DateTimeOffset.Now - last >= TimeSpan.FromHours(prefs.CheckIntervalHours);
                if (due)
                    await CheckAsync(install: prefs.ModulesMode == UpdateMode.Automatic, prefs.ModulesExcluded, stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    /// <summary>Finds module updates and records them; nothing is installed.</summary>
    public async Task<IReadOnlyList<ModuleUpdateInfo>> CheckOnlyAsync(CancellationToken ct = default) =>
        (await CheckAsync(install: false, excluded: [], ct)).Available;

    /// <summary>Downloads every module update available now. Returns how many were staged.</summary>
    public async Task<int> CheckOnceAsync(CancellationToken ct = default) =>
        (await CheckAsync(install: true, excluded: [], ct)).Installed;

    /// <summary>Installs one module update. Returns null on success, else the error.</summary>
    public async Task<string?> UpdateModuleAsync(string slug, CancellationToken ct = default)
    {
        var result = await _installer.InstallAsync(slug, ct);
        if (!result.Success) return result.Error ?? "Update failed.";
        _status.ModuleUpdated(slug);
        return null;
    }

    /// <summary>Updates still available afterwards (not installed, excluded or failed), and how many were installed.</summary>
    private async Task<(IReadOnlyList<ModuleUpdateInfo> Available, int Installed)> CheckAsync(
        bool install, IReadOnlyList<string> excluded, CancellationToken ct)
    {
        try
        {
            var statuses = _installer.GetStatuses();
            if (statuses.Count == 0)
            {
                _status.SetModules([]);
                return ([], 0);
            }

            var (catalog, _, error) = await _store.GetAvailablePluginsAsync(ct);
            if (error is not null)
            {
                _log.LogDebug("Module update check skipped: {Error}", error);
                return (_status.ModuleUpdates, 0);
            }

            var available = new List<ModuleUpdateInfo>();
            var installed = 0;
            foreach (var entry in catalog)
            {
                if (!statuses.TryGetValue(entry.Slug, out var status)) continue;
                if (status.State is not (ModuleInstallState.Installed or ModuleInstallState.PendingInstall)) continue;

                // Unknown version = installed before receipts existed; reinstall once to record it.
                // A beta install whose beta is gone (dropped, or the channel is stable again) goes
                // back to the stable release even though that has a lower version.
                var backToStable = status.InstalledChannel == "beta" && entry.Channel != "beta"
                                && !string.Equals(entry.Version, status.InstalledVersion, StringComparison.OrdinalIgnoreCase);
                var needsUpdate = status.InstalledVersion is null || backToStable
                               || PluginInstaller.IsNewer(entry.Version, status.InstalledVersion);
                if (!needsUpdate) continue;

                var compatible = PluginInstaller.IsSdkCompatible(entry.MinSdk);
                var update     = new ModuleUpdateInfo(entry.Slug, entry.Name, status.InstalledVersion, entry.Version, compatible);

                if (!compatible)
                {
                    _log.LogWarning("Module {Slug} v{Version} needs SDK {MinSdk}; update Trion.Web to get it.",
                        entry.Slug, entry.Version, entry.MinSdk);
                    available.Add(update);
                    continue;
                }

                if (!install || excluded.Contains(entry.Slug, StringComparer.OrdinalIgnoreCase))
                {
                    available.Add(update);
                    continue;
                }

                var result = await _installer.InstallAsync(entry.Slug, ct);
                if (result.Success)
                {
                    installed++;
                    _log.LogInformation("Module {Slug} updated {Old} -> {New}{When}.",
                        entry.Slug, status.InstalledVersion ?? "?", entry.Version,
                        result.Live ? "" : "; applies on next restart");
                }
                else
                {
                    available.Add(update);
                    _log.LogWarning("Module {Slug} update to v{Version} failed: {Error}",
                        entry.Slug, entry.Version, result.Error);
                }
            }

            _status.SetModules(available);
            return (available, installed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Module update check failed.");
            return (_status.ModuleUpdates, 0);
        }
    }
}
