using System.Threading.Channels;

namespace Trion.Web.Services.Window;

/// <summary>One notification for the Trion window (the same ones Web Push sends).</summary>
public sealed record WindowNotification(string Title, string Body, string Url, string Tag);

/// <summary>
/// Hands every notification Trion sends (<see cref="Notifications.PushNotificationService"/>,
/// after the user's preferences) to the Trion windows listening right now
/// (<c>GET /api/window/events</c>). A window that is not connected misses it, like a browser
/// that is offline; each listener keeps at most the last 50.
/// </summary>
public sealed class WindowNotificationHub
{
    private readonly Lock _gate = new();
    private readonly List<Channel<WindowNotification>> _listeners = [];

    public int ListenerCount
    {
        get { lock (_gate) return _listeners.Count; }
    }

    public void Publish(WindowNotification n)
    {
        lock (_gate)
            foreach (var l in _listeners) l.Writer.TryWrite(n);
    }

    /// <summary>A feed of new notifications; dispose it when the window disconnects.</summary>
    public Subscription Subscribe()
    {
        var channel = Channel.CreateBounded<WindowNotification>(
            new BoundedChannelOptions(50) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        lock (_gate) _listeners.Add(channel);
        return new Subscription(this, channel);
    }

    public sealed class Subscription(WindowNotificationHub hub, Channel<WindowNotification> channel) : IDisposable
    {
        public ChannelReader<WindowNotification> Reader => channel.Reader;

        public void Dispose()
        {
            lock (hub._gate) hub._listeners.Remove(channel);
            channel.Writer.TryComplete();
        }
    }
}
