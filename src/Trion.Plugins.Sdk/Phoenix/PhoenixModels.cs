namespace Trion.Plugins.Sdk.Phoenix;

public sealed record NewsItem(
    int     Id,
    string  Title,
    string  Summary,
    string  Category,
    string  PublishedAt,
    string? Url);

/// <summary>
/// <see cref="Tier"/> is one of "support", "guardian", "champion", "legend". <see cref="Avatar"/> (an https picture)
/// and <see cref="Discord"/> (their Discord name) are set for supporters who linked Discord.
/// </summary>
public sealed record SupporterEntry(
    string Username,
    string Role,
    string Tier,
    string TierName,
    string TierColor,
    string SupporterSince,
    string? Avatar = null,
    string? Discord = null);

public sealed record DonationGoal(
    string  Currency,
    decimal Goal,
    decimal Raised,
    string? SupportUrl)
{
    /// <summary>False when the admin has not configured a goal -- widgets should hide.</summary>
    public bool IsConfigured => Goal > 0;

    public double Percent => Goal > 0 ? Math.Min(100, (double)(Raised / Goal) * 100) : 0;
}

/// <summary><see cref="Category"/> matches Phoenix's bug-report categories (e.g. "trion", "repack").</summary>
public sealed record BugReport(
    string  Category,
    string? RepackSlug,
    string  Description,
    string  Content)
{
    /// <summary>Attach today's log files of Trion and Trion Agent (see <see cref="IPhoenixContent.GetBugReportLogFilesAsync"/>). SDK 2.9.</summary>
    public bool AttachLogs { get; init; }
}

public sealed record BugReportResult(bool Success, string? Error);

/// <summary>A log file the host attaches to a bug report: its name in the zip and its size on disk. SDK 2.9.</summary>
public sealed record BugReportLogFile(string Name, long Bytes);

/// <summary>
/// The signed-in account's bug reports (Phoenix: website and Trion alike). <see cref="AccountRequired"/>: Trion uses a
/// guest key, so there are none to follow. <see cref="Unread"/>: the team's messages not read yet. SDK 2.9.
/// </summary>
public sealed record BugReportList(bool AccountRequired, IReadOnlyList<BugReportSummary> Reports, int Unread);

/// <summary>One report in the list. <see cref="Status"/>: new, in_progress, resolved, wont_fix; <see cref="StatusName"/>
/// as Phoenix words it. <see cref="Note"/>: the team's note.</summary>
public sealed record BugReportSummary(int Id, string Title, string Category, string? Repack, string Status, string StatusName,
    string? Note, int Unread, DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt);

/// <summary>A report with what it said and its conversation, oldest message first.</summary>
public sealed record BugReportThread(BugReportSummary Report, string Body, IReadOnlyList<BugReportMessage> Messages);

/// <summary>One message: from the team (a question) or from the reporter. <see cref="File"/>: the attached file's name.</summary>
public sealed record BugReportMessage(int Id, bool FromTeam, string Body, string? File, DateTimeOffset? CreatedAt);
