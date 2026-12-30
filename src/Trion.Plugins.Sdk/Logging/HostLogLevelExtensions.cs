using Trion.Plugins.Sdk.Components;

namespace Trion.Plugins.Sdk.Logging;

/// <summary>The state colour for a log level: errors red, warnings amber, info blue. SDK 2.6.</summary>
public static class HostLogLevelExtensions
{
    public static StatusState ToStatus(this HostLogLevel level) => level switch
    {
        HostLogLevel.Error   => StatusState.Down,
        HostLogLevel.Warning => StatusState.Busy,
        HostLogLevel.Info    => StatusState.Info,
        _                    => StatusState.Neutral,
    };
}
