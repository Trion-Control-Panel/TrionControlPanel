namespace Trion.Plugins.Sdk.Monitoring;

/// <summary>
/// Read-only access to the host's live machine/process metrics stream.
/// Backed by a singleton service; safe to inject from any plugin component.
/// </summary>
public interface IMetricsChannelAccessor
{
    /// <summary>Most recent machine snapshot, or null before the first poll completes.</summary>
    MachineMetrics? LastMachine { get; }

    /// <summary>Most recent per-process snapshot, or null before the first poll completes.</summary>
    IReadOnlyList<ProcessMetrics>? LastProcess { get; }

    /// <summary>Fired synchronously each time a new machine snapshot is published.</summary>
    event Action<MachineMetrics>? MachineUpdated;
}
