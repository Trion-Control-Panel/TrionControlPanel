using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugin.Community.Components;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.Community;

/// <summary>
/// "Community" module -- Trion news, the supporters wall with the donation goal,
/// and the bug-report form. Ports Trion.Desktop's News, Supporters and
/// Report-a-Bug views; all data comes from Phoenix through IPhoenixContent.
///
/// News and Supporters are side-panel pages; Report a Bug is a top-panel button (a page with New report and
/// Your reports, where the team's questions are answered, with today's log files when asked).
/// Settings → Community chooses how often news is checked and whether new posts
/// send a push notification (topic <see cref="NewsWatcher.Topic"/>).
/// </summary>
public sealed class CommunityPlugin : ITrionPlugin
{
    public string Name        => "Community";
    public string Version     => typeof(CommunityPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Trion news, supporters and donation goal, and bug reporting.";
    public string Author      => "Trion";
    public string Slug        => "community";

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        navRegistry.Register(new PluginNavItem("News",       "news",       Icons.Material.Filled.Newspaper,         Order: 80));
        navRegistry.Register(new PluginNavItem("Supporters", "supporters", Icons.Material.Filled.VolunteerActivism, Order: 81));

        // Report a bug, with a badge while the team wrote about one of the account's reports
        navRegistry.RegisterHeaderAction(new PluginHeaderAction("Report a bug", Icons.Material.Filled.BugReport,
            Component: typeof(BugReportButton)));
        // The news bell: unread posts, marked read one by one or all at once
        navRegistry.RegisterHeaderAction(new PluginHeaderAction("News", Icons.Material.Filled.Notifications,
            Component: typeof(NewsBell), Order: 900));
        // Last, so the heart sits next to the theme button
        navRegistry.RegisterHeaderAction(new PluginHeaderAction("Support", Icons.Material.Filled.Favorite,
            Component: typeof(SupportButton), Order: 1000));

        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "community", "Community", Icons.Material.Filled.Groups, typeof(CommunitySettings), Order: 50));

        navRegistry.RegisterNotificationTopic(new PluginNotificationTopic(
            NewsWatcher.Topic, "Trion posts news", "A new post on the News page.", DefaultOn: true));

        navRegistry.RegisterNotificationTopic(new PluginNotificationTopic(
            BugReportWatcher.Topic, "The team wrote about my bug report", "A question or an answer from the Trion team about one of your bug reports.", DefaultOn: true));

        navRegistry.RegisterBackgroundTask(new PluginBackgroundTask("Community news watcher", NewsWatcher.RunAsync));
        navRegistry.RegisterBackgroundTask(new PluginBackgroundTask("Community bug report watcher", BugReportWatcher.RunAsync));
    }
}
