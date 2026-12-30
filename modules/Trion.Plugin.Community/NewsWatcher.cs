using Microsoft.Extensions.DependencyInjection;
using Trion.Plugins.Sdk.Notifications;
using Trion.Plugins.Sdk.Phoenix;
using Trion.Plugins.Sdk.Settings;

namespace Trion.Plugin.Community;

/// <summary>
/// Checks Phoenix for news every 5 minutes and sends a push notification for each new
/// post. A check is cheap: while nothing changed Phoenix answers an empty 304. The first check only remembers the newest post, so
/// installing the module does not send the whole history.
/// </summary>
public static class NewsWatcher
{
    public const string Topic       = "community.news";
    public const string LastIdKey   = "community.news.last_id";

    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    // At most this many notifications per check, newest first
    private const int MaxPerCheck = 3;

    public static async Task RunAsync(IServiceProvider services, CancellationToken ct)
    {
        var phoenix  = services.GetRequiredService<IPhoenixContent>();
        var settings = services.GetRequiredService<IPluginSettings>();
        var push     = services.GetRequiredService<IPushNotifier>();

        while (!ct.IsCancellationRequested)
        {
            await CheckAsync(phoenix, settings, push, ct);
            await Task.Delay(Interval, ct);
        }
    }

    private static async Task CheckAsync(IPhoenixContent phoenix, IPluginSettings settings, IPushNotifier push, CancellationToken ct)
    {
        var news = await phoenix.GetNewsAsync(10, ct);
        if (news.Count == 0) return;   // unreachable, or nothing posted yet

        var newest = news.Max(n => n.Id);
        var lastId = await settings.GetAsync<int?>(LastIdKey, ct);
        if (lastId is null)
        {
            await settings.SetAsync(LastIdKey, newest, ct);
            await NewsInbox.EnsureBaselineAsync(settings, newest, ct);   // the bell starts empty too
            return;
        }

        foreach (var item in news.Where(n => n.Id > lastId).OrderByDescending(n => n.Id).Take(MaxPerCheck))
            await push.NotifyAsync(Topic, item.Title, item.Summary, "/news", ct);

        if (newest > lastId)
        {
            await settings.SetAsync(LastIdKey, newest, ct);
            NewsInbox.RaiseChanged();   // the bell shows the new posts right away
        }
    }
}
