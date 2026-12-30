using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Trion.Core.Abstractions.Services;
using Trion.Core.Logging;

namespace Trion.Core.Services.Ddns;

public sealed class DdnsPollingWorker : BackgroundService
{
    // How often to re-check the settings while DDNS is disabled or unconfigured.
    private static readonly TimeSpan IdleRecheck = TimeSpan.FromSeconds(30);

    private readonly IDdnsUpdater      _updater;
    private readonly DdnsSettingsStore _settings;
    private readonly ILogger           _log;

    public DdnsPollingWorker(
        IDdnsUpdater      updater,
        DdnsSettingsStore settings,
        TrionLogger       trionLogger)
    {
        _updater  = updater;
        _settings = settings;
        _log      = trionLogger.CreateLogger(nameof(DdnsPollingWorker));
    }

    /// <summary>
    /// Settings are re-read every cycle: saving them in the UI (or toggling Enabled)
    /// takes effect on the next cycle, and a disabled updater idles instead of exiting.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("DDNS polling worker started.");
        var wasActive = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                var (opts, enabled) = await _settings.GetEffectiveAsync(stoppingToken);
                var active = enabled && opts.Provider != DdnsProvider.None;
                if (active != wasActive)
                    _log.LogInformation(active
                        ? $"DDNS updates active (provider: {opts.Provider}, interval: {opts.PollInterval})."
                        : "DDNS updates paused (disabled or no provider configured).");
                wasActive = active;

                if (active)
                {
                    await _updater.UpdateNowAsync(stoppingToken);
                    delay = opts.PollInterval;
                }
                else
                {
                    delay = IdleRecheck;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "DDNS polling worker encountered an unexpected error.");
                delay = IdleRecheck;
            }

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
