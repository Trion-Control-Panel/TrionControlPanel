using Trion.Core.Plugins;
using Trion.Plugins.Sdk.Notifications;
using Trion.Web.Services.Notifications;

namespace Trion.Web.Services;

/// <summary>SDK <see cref="IPushNotifier"/>: module topics go through the host's push notifications.</summary>
public sealed class PluginPushNotifierAdapter(PushNotificationService push, PluginNavRegistry registry) : IPushNotifier
{
    public Task<int> NotifyAsync(string topicKey, string title, string body, string url = "/", CancellationToken ct = default) =>
        push.NotifyTopicAsync(topicKey, DefaultOn(topicKey), title, body, url, ct);

    public Task<bool> IsTopicOnAsync(string topicKey, CancellationToken ct = default) =>
        push.IsTopicOnAsync(topicKey, DefaultOn(topicKey), ct);

    public Task SetTopicAsync(string topicKey, bool on, CancellationToken ct = default) =>
        push.SetTopicAsync(topicKey, on, ct);

    // A topic nobody registered (its module is gone) stays off
    private bool DefaultOn(string topicKey) =>
        registry.NotificationTopics.FirstOrDefault(t => t.Key.Equals(topicKey, StringComparison.OrdinalIgnoreCase))?.DefaultOn ?? false;
}
