using CoreMonitoring = Trion.Core.Monitoring;
using SdkMonitoring = Trion.Plugins.Sdk.Monitoring;

namespace Trion.Web.Services;

/// <summary>
/// Exposes the host's <see cref="CoreMonitoring.MetricsChannelAccessor"/> to
/// plugins through the stable <see cref="SdkMonitoring.IMetricsChannelAccessor"/>
/// contract, mapping the internal monitoring DTOs to the SDK's public ones so
/// the internal pipeline can change shape without breaking plugin builds.
/// Singleton -- one instance for the app lifetime, matching the inner accessor.
/// </summary>
public sealed class PluginMetricsAccessorAdapter : SdkMonitoring.IMetricsChannelAccessor
{
    private readonly CoreMonitoring.MetricsChannelAccessor _inner;

    public PluginMetricsAccessorAdapter(CoreMonitoring.MetricsChannelAccessor inner)
    {
        _inner = inner;
        _inner.MachineUpdated += m => MachineUpdated?.Invoke(Map(m));
    }

    public SdkMonitoring.MachineMetrics? LastMachine =>
        _inner.LastMachine is { } m ? Map(m) : null;

    public IReadOnlyList<SdkMonitoring.ProcessMetrics>? LastProcess =>
        _inner.LastProcess?.Select(Map).ToArray();

    public event Action<SdkMonitoring.MachineMetrics>? MachineUpdated;

    private static SdkMonitoring.MachineMetrics Map(CoreMonitoring.MachineMetrics m) => new(
        CpuPercent:           m.CpuPercent,
        RamTotalBytes:        m.RamTotalBytes,
        RamUsedBytes:         m.RamUsedBytes,
        DiskReadBytesPerSec:  m.DiskReadBytesPerSec,
        DiskWriteBytesPerSec: m.DiskWriteBytesPerSec,
        NetworkRxBytesPerSec: m.NetworkRxBytesPerSec,
        NetworkTxBytesPerSec: m.NetworkTxBytesPerSec,
        Timestamp:            m.Timestamp);

    private static SdkMonitoring.ProcessMetrics Map(CoreMonitoring.ProcessMetrics p) => new(
        Pid:            p.Pid,
        Name:           p.Name,
        CpuPercent:     p.CpuPercent,
        RamMb:          p.RamMb,
        DiskReadBytes:  p.DiskReadBytes,
        DiskWriteBytes: p.DiskWriteBytes,
        NetRecvBytes:   p.NetRecvBytes,
        NetSentBytes:   p.NetSentBytes,
        Timestamp:      p.Timestamp);
}
