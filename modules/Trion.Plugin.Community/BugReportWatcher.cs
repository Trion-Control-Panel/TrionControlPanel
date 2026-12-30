using Microsoft.Extensions.DependencyInjection;
using Trion.Plugins.Sdk.Localization;
using Trion.Plugins.Sdk.Notifications;
using Trion.Plugins.Sdk.Phoenix;
using Trion.Plugins.Sdk.Settings;

namespace Trion.Plugin.Community;

/// <summary>
/// Asks Phoenix every 10 minutes whether the team wrote about one of the account's bug reports, sends one push
/// notification when the number of unread messages grows, and keeps the header button's badge current
/// (<see cref="Unread"/>, <see cref="Changed"/>). Asking is free in Phoenix and needs a linked account.
/// </summary>
public static class BugReportWatcher
{
    public const string Topic       = "community.bug-reports";
    public const string LastUnreadKey = "community.bugs.last_unread";

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    /// <summary>The team's unread messages, as last asked.</summary>
    public static int Unread { get; private set; }

    /// <summary>Raised when <see cref="Unread"/> may have changed (the watcher asked, or the page read a report).</summary>
    public static event Action? Changed;

    public static void RaiseChanged() => Changed?.Invoke();

    public static async Task RunAsync(IServiceProvider services, CancellationToken ct)
    {
        var phoenix  = services.GetRequiredService<IPhoenixContent>();
        var settings = services.GetRequiredService<IPluginSettings>();
        var push     = services.GetRequiredService<IPushNotifier>();
        var language = services.GetService<ITrionLanguage>();
        var texts    = PluginTexts.For(typeof(BugReportWatcher).Assembly);
        string T(string english) => texts.Get(language?.Current ?? "en", english);

        while (!ct.IsCancellationRequested)
        {
            await CheckAsync(phoenix, settings, push, T, ct);
            await Task.Delay(Interval, ct);
        }
    }

    /// <summary>Takes a list the page loaded, so the badge follows it at once.</summary>
    public static void Seen(BugReportList? list)
    {
        if (list is null) return;
        Unread = list.Unread;
        RaiseChanged();
    }

    private static async Task CheckAsync(IPhoenixContent phoenix, IPluginSettings settings, IPushNotifier push, Func<string, string> T, CancellationToken ct)
    {
        var list = await phoenix.GetMyBugReportsAsync(ct);
        if (list is null || list.AccountRequired) return;

        var last = await settings.GetAsync<int?>(LastUnreadKey, ct) ?? 0;
        if (list.Unread > last)
        {
            var report = list.Reports.FirstOrDefault(r => r.Unread > 0);
            await push.NotifyAsync(Topic, T("The Trion team wrote about your bug report"),
                report?.Title ?? T("Open Report a bug, Your reports, to answer."),
                report is null ? "/bug-report?tab=reports" : $"/bug-report?tab=reports&id={report.Id}", ct);
        }
        if (list.Unread != last) await settings.SetAsync(LastUnreadKey, list.Unread, ct);
        Seen(list);
    }
}
