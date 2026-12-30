namespace Trion.Plugins.Sdk.Notifications;

/// <summary>
/// Sends push notifications to the user's browsers (Settings → Notifications) for a topic
/// the module registered with <see cref="IPluginNavRegistry.RegisterNotificationTopic"/>.
/// Nothing is sent while notifications or the topic are switched off.
/// </summary>
public interface IPushNotifier
{
    /// <summary>Returns how many browsers received it (0 when switched off or none are subscribed).</summary>
    Task<int> NotifyAsync(string topicKey, string title, string body, string url = "/", CancellationToken ct = default);

    /// <summary>Whether the user wants this topic (its default until they choose).</summary>
    Task<bool> IsTopicOnAsync(string topicKey, CancellationToken ct = default);

    /// <summary>Switches a topic on or off, e.g. from the module's own Settings tab.</summary>
    Task SetTopicAsync(string topicKey, bool on, CancellationToken ct = default);
}
