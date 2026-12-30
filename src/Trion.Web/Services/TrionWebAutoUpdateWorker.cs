using Microsoft.Extensions.Logging;
using Trion.Core.Logging;
using Trion.Core.Services.Update;

namespace Trion.Web.Services;

/// <summary>
/// Checks for Trion Control Panel updates as set in Settings → Updates and, in Automatic mode,
/// installs one at the chosen hour. Installing stays in the core (not a module), so a
/// broken module can never block the update that fixes it. Also the single entry point
/// the UI uses to check and install, so two installs can't run at once.
/// </summary>
public sealed class TrionWebAutoUpdateWorker : BackgroundService
{
    private readonly TrionWebUpdateService    _updater;
    private readonly UpdatePreferencesStore   _prefs;
    private readonly UpdateStatusService      _status;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger                  _log;

    private int     _installing;
    private string? _attemptedVersion;

    public TrionWebAutoUpdateWorker(
        TrionWebUpdateService updater, UpdatePreferencesStore prefs, UpdateStatusService status,
        IHostApplicationLifetime lifetime, TrionLogger trionLogger)
    {
        _updater  = updater;
        _prefs    = prefs;
        _status   = status;
        _lifetime = lifetime;
        _log      = trionLogger.CreateLogger(nameof(TrionWebAutoUpdateWorker));
    }

    public bool IsInstalling => Volatile.Read(ref _installing) == 1;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);

            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            do
            {
                var prefs = await _prefs.GetAsync(stoppingToken);
                if (prefs.TrionMode == UpdateMode.Manual) continue;

                var due = _status.TrionCheckedAt is not { } last
                       || DateTimeOffset.Now - last >= TimeSpan.FromHours(prefs.CheckIntervalHours);
                if (due)
                    await CheckNowAsync(stoppingToken);

                if (prefs.TrionMode == UpdateMode.Automatic
                    && _status.TrionRelease is { } release
                    && release.Version != _attemptedVersion        // one try per version; the UI can retry
                    && (prefs.TrionInstallHour < 0 || DateTime.Now.Hour == prefs.TrionInstallHour))
                {
                    _attemptedVersion = release.Version;
                    _log.LogInformation("Installing Trion Control Panel {Version} automatically.", release.Version);
                    var error = await InstallAsync(release, onProgress: null, stoppingToken);
                    if (error is not null)
                        _log.LogWarning("Automatic Trion Control Panel update to {Version} failed: {Error}", release.Version, error);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    /// <summary>Checks the configured channel and records the result. Returns the error, if any.</summary>
    public async Task<string?> CheckNowAsync(CancellationToken ct = default)
    {
        var prefs = await _prefs.GetAsync(ct);
        var (available, release, error) = await _updater.CheckForUpdateAsync(prefs.TrionChannel, ct);
        _status.SetTrion(available ? release : null, error);
        return error;
    }

    /// <summary>
    /// Downloads and verifies <paramref name="release"/>, then hands off to the updater,
    /// which restarts Trion Control Panel. Returns null once the hand-off started, else the error.
    /// </summary>
    public async Task<string?> InstallAsync(
        TrionWebRelease release, Action<UpdateProgress>? onProgress, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _installing, 1) == 1)
            return "An update is already being installed.";

        try
        {
            var (downloaded, stagedPath, error) = await _updater.DownloadAsync(release, onProgress, ct);
            if (!downloaded || stagedPath is null)
                return error ?? "Download failed.";

            onProgress?.Invoke(new UpdateProgress("Restarting", 100, "Handing off to the updater..."));
            await _updater.LaunchUpdaterAndShutdownAsync(stagedPath, _lifetime);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Could not start the Trion Control Panel update.");
            return ex.Message;
        }
        finally
        {
            Volatile.Write(ref _installing, 0);
        }
    }
}
