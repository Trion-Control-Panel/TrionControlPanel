using Trion.Core.Logging;
using Trion.Core.WebServer;

namespace Trion.Web.Services;

/// <summary>
/// Windows: nginx and php-cgi keep running while Trion restarts (an update, a crash, a restart of its service),
/// and the new Trion knows nothing of them: the web server showed as stopped, and starting it put a second nginx
/// next to the first. At start a web server that still runs is taken back
/// (<see cref="INginxPhpSetupService.RecoverAsync"/>).
/// </summary>
public sealed class WebServerRecovery : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly ILogger          _log;

    public WebServerRecovery(IServiceProvider services, TrionLogger trionLogger)
    {
        _services = services;
        _log      = trionLogger.CreateLogger(nameof(WebServerRecovery));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Whether the web server is installed is in the settings, which may not answer in the first seconds
        for (var attempt = 1; attempt <= 10 && !stoppingToken.IsCancellationRequested; attempt++)
        {
            try
            {
                if (_services.GetService<INginxPhpSetupService>() is { } web)
                    await web.RecoverAsync(stoppingToken);
                return;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _log.LogWarning("Could not take the web server back (attempt {Attempt}): {Message}", attempt, ex.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(6), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
