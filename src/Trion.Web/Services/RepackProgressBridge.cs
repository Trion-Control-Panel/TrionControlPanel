using System.Threading.Channels;
using CoreRepack = Trion.Core.Services.Repack;
using SdkRepack = Trion.Plugins.Sdk.Repack;

namespace Trion.Web.Services;

/// <summary>
/// Runs a host repack operation that reports on a Core progress channel and forwards
/// every event to the plugin's SDK progress channel, completing it (with the
/// operation's exception, if any) when the operation ends.
/// </summary>
internal static class RepackProgressBridge
{
    public static async Task RunAsync(
        Func<ChannelWriter<CoreRepack.RepackInstallProgress>, Task> operation,
        ChannelWriter<SdkRepack.RepackInstallProgress>              progress,
        CancellationToken                                           ct)
    {
        var bridge = Channel.CreateUnbounded<CoreRepack.RepackInstallProgress>(
            new UnboundedChannelOptions { SingleWriter = true });

        var pumpTask = PumpAsync(bridge.Reader, progress, ct);

        Exception? error = null;
        try
        {
            await operation(bridge.Writer);
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            bridge.Writer.TryComplete(error);
        }

        await pumpTask;
    }

    private static async Task PumpAsync(
        ChannelReader<CoreRepack.RepackInstallProgress> reader,
        ChannelWriter<SdkRepack.RepackInstallProgress>  progress,
        CancellationToken                                ct)
    {
        try
        {
            await foreach (var ev in reader.ReadAllAsync(ct))
            {
                await progress.WriteAsync(
                    new SdkRepack.RepackInstallProgress(ev.Phase, ev.Percent, ev.SpeedMbps, ev.StatusText, ev.IsError),
                    ct);
            }
            progress.TryComplete();
        }
        catch (Exception ex)
        {
            progress.TryComplete(ex);
            throw;
        }
    }
}
