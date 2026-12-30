namespace Trion.Plugins.Sdk.Ddns;

public sealed record DdnsUpdateResult(
    bool Success,
    string? NewIp,
    DateTimeOffset Timestamp,
    string? ErrorMessage = null);
