using Trion.Core.Logging;
using SdkLogging = Trion.Plugins.Sdk.Logging;

namespace Trion.Web.Services;

/// <summary>
/// Exposes <see cref="TrionLogger"/>'s recent-entries buffer to plugins through
/// the stable <see cref="SdkLogging.IHostEventLog"/> contract.
/// </summary>
public sealed class PluginHostEventLogAdapter : SdkLogging.IHostEventLog, IDisposable
{
    private readonly TrionLogger _logger;

    public PluginHostEventLogAdapter(TrionLogger logger)
    {
        _logger = logger;
        _logger.EntryLogged += OnEntryLogged;
    }

    public event Action<SdkLogging.HostLogEntry>? EntryAdded;

    public IReadOnlyList<SdkLogging.HostLogEntry> GetRecent() =>
        _logger.GetRecent().Select(Map).ToArray();

    public void Clear() => _logger.ClearRecent();

    private void OnEntryLogged(RecentLogEntry entry) => EntryAdded?.Invoke(Map(entry));

    private static SdkLogging.HostLogEntry Map(RecentLogEntry e) => new(
        e.Timestamp,
        e.Level switch
        {
            Trion.Core.Logging.LogLevel.Debug   => SdkLogging.HostLogLevel.Debug,
            Trion.Core.Logging.LogLevel.Warning => SdkLogging.HostLogLevel.Warning,
            Trion.Core.Logging.LogLevel.Error   => SdkLogging.HostLogLevel.Error,
            _                                   => SdkLogging.HostLogLevel.Info,
        },
        e.Category,
        e.Message);

    public void Dispose() => _logger.EntryLogged -= OnEntryLogged;
}
