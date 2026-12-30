namespace Trion.Plugins.Sdk.Logging;

public enum HostLogLevel { Debug, Info, Warning, Error }

public sealed record HostLogEntry(
    DateTimeOffset Timestamp,
    HostLogLevel   Level,
    string         Category,
    string         Message);

/// <summary>
/// Read access to the host's recent log entries (an in-memory ring buffer --
/// the full history stays in the log files on disk).
/// </summary>
public interface IHostEventLog
{
    /// <summary>Most recent entries, oldest first.</summary>
    IReadOnlyList<HostLogEntry> GetRecent();

    /// <summary>Clears the in-memory buffer only; log files are untouched.</summary>
    void Clear();

    /// <summary>Fired on the logging thread for every new entry -- marshal to the UI with InvokeAsync.</summary>
    event Action<HostLogEntry>? EntryAdded;
}
