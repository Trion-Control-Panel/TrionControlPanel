namespace Trion.Plugins.Sdk.Phoenix;

/// <summary>
/// Read access to the public Trion/Phoenix community content (news, supporters,
/// donation goal) plus bug-report submission. The host attaches the active
/// Phoenix API key itself -- plugins never see the key.
/// All reads return empty/null on network failure instead of throwing.
/// </summary>
public interface IPhoenixContent
{
    Task<IReadOnlyList<NewsItem>> GetNewsAsync(int count = 20, CancellationToken ct = default);

    Task<IReadOnlyList<SupporterEntry>> GetSupportersAsync(CancellationToken ct = default);

    /// <summary>Null when unreachable. Check <see cref="DonationGoal.IsConfigured"/> before showing it.</summary>
    Task<DonationGoal?> GetDonationGoalAsync(CancellationToken ct = default);

    Task<BugReportResult> SubmitBugReportAsync(BugReport report, CancellationToken ct = default);

    /// <summary>
    /// The log files the host attaches to a report or an answer with "attach logs": today's of Trion and of Trion
    /// Agent (whose log holds the game servers' output on Windows), plus a short system.txt (version, system, its
    /// language and code page). Empty when there are none. SDK 2.9.
    /// </summary>
    Task<IReadOnlyList<BugReportLogFile>> GetBugReportLogFilesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<BugReportLogFile>>([]);

    /// <summary>The linked account's bug reports and how many team messages are unread; null when Phoenix could not be asked. SDK 2.9.</summary>
    Task<BugReportList?> GetMyBugReportsAsync(CancellationToken ct = default) => Task.FromResult<BugReportList?>(null);

    /// <summary>One of the account's reports with its conversation (the team's messages count as read then); null when it could not be loaded. SDK 2.9.</summary>
    Task<BugReportThread?> GetBugReportAsync(int id, CancellationToken ct = default) => Task.FromResult<BugReportThread?>(null);

    /// <summary>Answers the team on one of the account's reports, with today's log files when <paramref name="attachLogs"/>. SDK 2.9.</summary>
    Task<BugReportResult> ReplyToBugReportAsync(int id, string body, bool attachLogs, CancellationToken ct = default) =>
        Task.FromResult(new BugReportResult(false, "This Trion cannot answer bug reports yet. Update Trion."));
    /// <summary>
    /// The ads Phoenix wants on a players' website (Phoenix Admin -> Content -> Game website ads). Empty while
    /// Phoenix has them switched off, and when Phoenix could not be asked for half an hour. Phoenix alone
    /// decides: there is no switch for it in Trion or in a module. SDK 2.8.
    /// </summary>
    Task<IReadOnlyList<SiteAdInfo>> GetSiteAdsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SiteAdInfo>>([]);

    /// <summary>
    /// A banner's picture, fetched by the host (so a visitor's browser never talks to Phoenix), or null: no such
    /// banner, or the file is not a PNG, JPEG, GIF or WebP. SDK 2.8.
    /// </summary>
    Task<SiteAdImage?> GetSiteAdImageAsync(int id, CancellationToken ct = default) => Task.FromResult<SiteAdImage?>(null);
}

/// <summary>One ad for a players' website. <see cref="Kind"/>: "banner" (a picture with a link) or "code" (an ad
/// network's code: show it only in a sandboxed frame and only after the visitor agreed). <see cref="Placement"/>:
/// where on the site, as Phoenix names it ("left", "right", "bottom"; before 2026-11-28 "top", "middle").</summary>
public sealed record SiteAdInfo(int Id, string Placement, string Kind, string? Link, string Alt, string? Code, string Version,
    SiteAdFallback? Fallback = null);

/// <summary>What stands in the place of an ad network's code while the visitor has not allowed such ads: a sentence,
/// with a link when Phoenix gave one. Plain text.</summary>
public sealed record SiteAdFallback(string Text, string? Label, string? Link);

/// <param name="ContentType">"image/png", "image/jpeg", "image/gif" or "image/webp".</param>
public sealed record SiteAdImage(byte[] Bytes, string ContentType);
