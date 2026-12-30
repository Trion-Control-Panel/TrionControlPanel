namespace Trion.Core.Logging;

/// <summary>Public snapshot of one log entry, kept in <see cref="TrionLogger"/>'s recent-entries buffer.</summary>
public sealed record RecentLogEntry(
    DateTimeOffset Timestamp,
    LogLevel       Level,
    string         Category,
    string         Message);
