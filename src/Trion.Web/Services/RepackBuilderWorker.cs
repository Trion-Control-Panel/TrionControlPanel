using Trion.Core.Services.Repack;

namespace Trion.Web.Services;

/// <summary>
/// Moves the Repack Builder's queue on with no page open: every 30 seconds it finishes the build that ended
/// (registering it for Server Control) and starts the next queued one. Linux only; idle with no servers.
/// </summary>
public sealed class RepackBuilderWorker : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly LinuxRepackBuilder _builder;
    private readonly ILogger<RepackBuilderWorker> _log;

    public RepackBuilderWorker(LinuxRepackBuilder builder, ILogger<RepackBuilderWorker> log)
    {
        _builder = builder;
        _log     = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!LinuxRepackBuilder.IsSupported) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
                await _builder.TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Repack builder queue");
            }
        }
    }
}
