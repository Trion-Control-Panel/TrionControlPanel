using System.Text.Json.Serialization;

namespace Trion.Plugins.Sdk.Monitoring;

/// <summary>
/// Public snapshot of host machine resource usage, exposed to plugins via
/// <see cref="IMetricsChannelAccessor"/>. Kept as a separate contract from the
/// host's internal monitoring DTOs so the internal pipeline can evolve
/// without breaking plugins built against this package.
/// </summary>
public sealed record MachineMetrics(
    [property: JsonPropertyName("cpuPercent")]   double CpuPercent,
    [property: JsonPropertyName("ramTotalBytes")] long   RamTotalBytes,
    [property: JsonPropertyName("ramUsedBytes")]  long   RamUsedBytes,
    [property: JsonPropertyName("diskReadBps")]   long   DiskReadBytesPerSec,
    [property: JsonPropertyName("diskWriteBps")]  long   DiskWriteBytesPerSec,
    [property: JsonPropertyName("netRxBps")]      long   NetworkRxBytesPerSec,
    [property: JsonPropertyName("netTxBps")]      long   NetworkTxBytesPerSec,
    [property: JsonPropertyName("timestamp")]     DateTimeOffset Timestamp = default);
