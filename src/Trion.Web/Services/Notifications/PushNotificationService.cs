using System.Text.Json;
using Microsoft.Extensions.Logging;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Logging;

namespace Trion.Web.Services.Notifications;

/// <summary>A browser that allowed notifications.</summary>
public sealed record PushSubscription(string Endpoint, string P256dh, string Auth, string Label, DateTimeOffset AddedAt);

/// <summary>What Trion sends push notifications about, set in Settings → Notifications.</summary>
public sealed record NotificationPreferences
{
    /// <summary>Master switch: nothing is sent while this is off.</summary>
    public bool Enabled          { get; init; } = true;
    public bool ServerCrashed    { get; init; } = true;
    public bool ServerStartStop  { get; init; }
    public bool ServiceStopped   { get; init; } = true;
    public bool UpdatesAvailable { get; init; } = true;

    /// <summary>Module topics the user switched on or off, by topic key. Missing: the topic's default.</summary>
    public Dictionary<string, bool> Topics { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public enum NotificationKind { Test, ServerCrashed, ServerStartStop, ServiceStopped, UpdatesAvailable }

/// <summary>
/// Keeps the subscribed browsers and the notification preferences in the settings
/// database, and sends a notification to every subscribed browser.
/// </summary>
public sealed class PushNotificationService
{
    private const string PrefsKey = "notifications:preferences";
    private const string SubsKey  = "notifications:subscriptions";

    private readonly ISettingsRepository _settings;
    private readonly WebPushSender       _sender;
    private readonly Window.WindowNotificationHub _window;
    private readonly ILogger             _log;
    private readonly SemaphoreSlim       _gate = new(1, 1);

    private NotificationPreferences? _prefs;

    public PushNotificationService(ISettingsRepository settings, WebPushSender sender,
        Window.WindowNotificationHub window, TrionLogger log)
    {
        _settings = settings;
        _sender   = sender;
        _window   = window;
        _log      = log.CreateLogger(nameof(PushNotificationService));
    }

    public string PublicKey => _sender.PublicKey;

    public event Action? Changed;

    // -- Preferences -------------------------------------------------------------

    public async Task<NotificationPreferences> GetPreferencesAsync(CancellationToken ct = default)
    {
        if (_prefs is not null) return _prefs;
        try
        {
            return _prefs = await _settings.GetAsync<NotificationPreferences>(PrefsKey, ct) ?? new();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(); // settings database not ready yet
        }
    }

    public async Task SavePreferencesAsync(NotificationPreferences prefs, CancellationToken ct = default)
    {
        await _settings.SetAsync(PrefsKey, prefs, ct);
        _prefs = prefs;
        Changed?.Invoke();
    }

    // -- Subscriptions -----------------------------------------------------------

    public async Task<IReadOnlyList<PushSubscription>> GetSubscriptionsAsync(CancellationToken ct = default)
    {
        try
        {
            return await _settings.GetAsync<List<PushSubscription>>(SubsKey, ct) ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    public Task AddSubscriptionAsync(PushSubscription sub, CancellationToken ct = default) =>
        EditSubscriptionsAsync(list =>
        {
            list.RemoveAll(s => s.Endpoint == sub.Endpoint);
            list.Add(sub);
        }, ct);

    public Task RemoveSubscriptionAsync(string endpoint, CancellationToken ct = default) =>
        EditSubscriptionsAsync(list => list.RemoveAll(s => s.Endpoint == endpoint), ct);

    private async Task EditSubscriptionsAsync(Action<List<PushSubscription>> edit, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var list = (await GetSubscriptionsAsync(ct)).ToList();
            edit(list);
            await _settings.SetAsync(SubsKey, list, ct);
        }
        finally
        {
            _gate.Release();
        }
        Changed?.Invoke();
    }

    // -- Sending -----------------------------------------------------------------

    /// <summary>
    /// Sends to every subscribed browser if notifications and this kind are switched on
    /// (a test is always sent). Browsers that unsubscribed are forgotten. Returns how
    /// many browsers accepted it.
    /// </summary>
    public async Task<int> NotifyAsync(NotificationKind kind, string title, string body, string url = "/",
        CancellationToken ct = default)
    {
        var prefs = await GetPreferencesAsync(ct);
        if (kind != NotificationKind.Test && !(prefs.Enabled && IsOn(prefs, kind))) return 0;

        return await SendToAllAsync(title, body, url, $"trion-{kind}", ct);
    }

    private async Task<int> SendToAllAsync(string title, string body, string url, string tag, CancellationToken ct)
    {
        // The Trion windows on this PC (tray, Windows notifications) get every one too
        _window.Publish(new Window.WindowNotification(title, body, url, tag));
        var windows = _window.ListenerCount;

        var subs = await GetSubscriptionsAsync(ct);
        if (subs.Count == 0) return windows;

        var payload = JsonSerializer.Serialize(new { title, body, url, tag });
        var sent = 0;
        foreach (var sub in subs)
        {
            var result = await _sender.SendAsync(sub, payload, ct);
            if (result.Ok) { sent++; continue; }
            if (result.Gone)
            {
                _log.LogInformation($"Push: forgetting unsubscribed browser '{sub.Label}'");
                await RemoveSubscriptionAsync(sub.Endpoint, ct);
            }
            else
            {
                _log.LogWarning($"Push to '{sub.Label}' failed: {result.Error}");
            }
        }
        return sent + windows;
    }

    // -- Module topics (SDK IPushNotifier) ------------------------------------------

    /// <summary>Sends a module's notification if notifications and its topic are on.</summary>
    public async Task<int> NotifyTopicAsync(string topicKey, bool defaultOn, string title, string body, string url = "/",
        CancellationToken ct = default)
    {
        var prefs = await GetPreferencesAsync(ct);
        if (!prefs.Enabled || !TopicOn(prefs, topicKey, defaultOn)) return 0;
        return await SendToAllAsync(title, body, url, $"trion-{topicKey}", ct);
    }

    public async Task<bool> IsTopicOnAsync(string topicKey, bool defaultOn, CancellationToken ct = default) =>
        TopicOn(await GetPreferencesAsync(ct), topicKey, defaultOn);

    public async Task SetTopicAsync(string topicKey, bool on, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var prefs  = await GetPreferencesAsync(ct);
            var topics = new Dictionary<string, bool>(prefs.Topics, StringComparer.OrdinalIgnoreCase) { [topicKey] = on };
            await SavePreferencesAsync(prefs with { Topics = topics }, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool TopicOn(NotificationPreferences p, string key, bool defaultOn) =>
        p.Topics.TryGetValue(key, out var on) ? on : defaultOn;

    private static bool IsOn(NotificationPreferences p, NotificationKind kind) => kind switch
    {
        NotificationKind.ServerCrashed    => p.ServerCrashed,
        NotificationKind.ServerStartStop  => p.ServerStartStop,
        NotificationKind.ServiceStopped   => p.ServiceStopped,
        NotificationKind.UpdatesAvailable => p.UpdatesAvailable,
        _                                 => true,
    };
}
