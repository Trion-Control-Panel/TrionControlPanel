using Trion.Core.Abstractions.Settings;
using Trion.Core.Logging;
using Trion.Core.Plugins;
using Trion.Plugins.Sdk.Infrastructure;

namespace Trion.Web.Services;

/// <summary>
/// Installs a missing core module (<see cref="CoreModules"/>: setup was offline, or an install older than the
/// rule) once setup is done, at every start. Removes store modules that were retired because another module took over their job,
/// once at startup. The replacement is installed first if it is missing, and the retired
/// module is only removed once the replacement is there, so nothing is lost when Phoenix
/// cannot be reached. Also installs, once, a module split off another one for installs
/// that use the part that moved (<see cref="SplitOff"/>).
/// </summary>
public sealed class RetiredModuleCleanup(
    PluginInstaller         installer,
    ISettingsRepository     settings,
    IInfrastructureServices infra,
    IServiceScopeFactory    scopes,
    TrionLogger             trionLogger) : BackgroundService
{
    /// <summary>Retired slug → the slug that replaces it.</summary>
    public static readonly IReadOnlyDictionary<string, string> Retired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["system-resources"] = "dashboard",   // its live charts are part of the Dashboard since 1.1
    };

    /// <summary>
    /// A module split off another (slug → the module it came from), and whether this install
    /// uses the part that moved. Installed once while the original is installed; removing it
    /// afterwards is respected.
    /// </summary>
    private IReadOnlyList<(string Slug, string From, Func<bool> InUse)> SplitOff =>
    [
        // nginx, PHP and the certificate left Infrastructure (1.3) for the Web Server module
        ("web-server", "infrastructure",
            () => infra.GetStatuses().Any(s => s.Service == InfraService.WebServer && s.IsManaged && s.IsInstalled)),
    ];

    private readonly ILogger _log = trionLogger.CreateLogger(nameof(RetiredModuleCleanup));

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Let startup finish (Phoenix identity, other workers) first
        await Task.Delay(TimeSpan.FromSeconds(15), ct);

        await InstallCoreModulesAsync(ct);

        foreach (var (retired, replacement) in Retired)
        {
            try
            {
                var statuses = installer.GetStatuses();
                if (!statuses.ContainsKey(retired)) continue;

                if (!statuses.TryGetValue(replacement, out var r) || r.State == ModuleInstallState.NotInstalled)
                {
                    var result = await installer.InstallAsync(replacement, ct);
                    if (!result.Success)
                    {
                        _log.LogWarning("Keeping retired module {Retired}: installing {Replacement} failed ({Error}).",
                            retired, replacement, result.Error);
                        continue;
                    }
                    _log.LogInformation("Installed {Replacement}, which replaces {Retired}.", replacement, retired);
                }

                installer.Uninstall(retired);
                _log.LogInformation("Removed retired module {Retired} (replaced by {Replacement}).", retired, replacement);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Could not clean up retired module {Retired}.", retired);
            }
        }

        foreach (var (slug, from, inUse) in SplitOff)
        {
            var key = $"modules:split:{slug}";
            try
            {
                if (await settings.GetAsync<bool?>(key, ct) == true) continue;

                var statuses = installer.GetStatuses();
                if (!statuses.TryGetValue(from, out var f) || f.State == ModuleInstallState.NotInstalled) continue;

                if (inUse() && (!statuses.TryGetValue(slug, out var m) || m.State == ModuleInstallState.NotInstalled))
                {
                    var result = await installer.InstallAsync(slug, ct);
                    if (!result.Success)
                    {
                        // Try again at the next start (e.g. Phoenix unreachable, not published yet)
                        _log.LogWarning("Could not install {Slug}, split off {From}: {Error}", slug, from, result.Error);
                        continue;
                    }
                    _log.LogInformation("Installed {Slug}, which took over part of {From}.", slug, from);
                }
                await settings.SetAsync(key, true, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Could not install {Slug}, split off {From}.", slug, from);
            }
        }
    }

    // Every core module, after setup (before it, the wizard installs them)
    private async Task InstallCoreModulesAsync(CancellationToken ct)
    {
        try
        {
            using (var scope = scopes.CreateScope())
                if (!await scope.ServiceProvider.GetRequiredService<Trion.Core.Setup.SetupService>().IsCompletedAsync(ct)) return;

            var statuses = installer.GetStatuses();
            foreach (var slug in CoreModules.Slugs)
            {
                if (statuses.TryGetValue(slug, out var s) && s.State != ModuleInstallState.NotInstalled) continue;
                var result = await installer.InstallAsync(slug, ct);
                if (result.Success) _log.LogInformation("Installed {Slug}, a core module that was missing.", slug);
                else _log.LogWarning("Could not install the core module {Slug} (tries again at the next start): {Error}", slug, result.Error);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not check the core modules.");
        }
    }
}
