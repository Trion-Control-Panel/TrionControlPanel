using Trion.Plugins.Sdk.Phoenix;
using Trion.Plugins.Sdk.Settings;

namespace Trion.Plugin.Community;

/// <summary>
/// Which news posts have been seen, for the bell in the top panel (NewsBell). Posts up to
/// <see cref="SeenBeforeKey"/> count as seen (everything from before the module was
/// installed, or before the last "Mark all as read"); newer ones are seen once their id is
/// in <see cref="ReadKey"/>. <see cref="Changed"/> tells every open bell to refresh: the
/// news watcher raises it for new posts, and marking read raises it so all tabs agree.
/// </summary>
public static class NewsInbox
{
    public const string ReadKey       = "community.news.read_ids";
    public const string SeenBeforeKey = "community.news.seen_before";

    // Ids kept in ReadKey; older ones are below SeenBefore by then anyway
    private const int MaxKept = 200;

    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static event Action? Changed;

    public static void RaiseChanged() => Changed?.Invoke();

    public sealed record State(int SeenBefore, IReadOnlySet<int> Read)
    {
        public bool IsUnread(NewsItem item) => item.Id > SeenBefore && !Read.Contains(item.Id);
    }

    public static async Task<State> GetAsync(IPluginSettings settings, CancellationToken ct = default)
    {
        var seenBefore = await settings.GetAsync<int?>(SeenBeforeKey, ct);
        if (seenBefore is null)
        {
            // First time: unread starts where push notifications started (the module's install)
            seenBefore = await settings.GetAsync<int?>(NewsWatcher.LastIdKey, ct) ?? int.MaxValue;
            if (seenBefore != int.MaxValue) await settings.SetAsync(SeenBeforeKey, seenBefore.Value, ct);
        }
        var read = await settings.GetAsync<int[]>(ReadKey, ct) ?? [];
        return new State(seenBefore.Value, read.ToHashSet());
    }

    /// <summary>The watcher found no baseline yet: everything up to the newest post counts as seen.</summary>
    public static async Task EnsureBaselineAsync(IPluginSettings settings, int newestId, CancellationToken ct = default)
    {
        if (await settings.GetAsync<int?>(SeenBeforeKey, ct) is null)
            await settings.SetAsync(SeenBeforeKey, newestId, ct);
    }

    public static Task MarkReadAsync(IPluginSettings settings, int id, CancellationToken ct = default) =>
        UpdateAsync(settings, read => read.Add(id), ct);

    public static Task MarkUnreadAsync(IPluginSettings settings, int id, CancellationToken ct = default) =>
        UpdateAsync(settings, read => read.Remove(id), ct);

    public static async Task MarkAllReadAsync(IPluginSettings settings, int newestId, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var seenBefore = await settings.GetAsync<int?>(SeenBeforeKey, ct) ?? 0;
            await settings.SetAsync(SeenBeforeKey, Math.Max(seenBefore, newestId), ct);
            await settings.SetAsync(ReadKey, Array.Empty<int>(), ct);
        }
        finally
        {
            Gate.Release();
        }
        RaiseChanged();
    }

    private static async Task UpdateAsync(IPluginSettings settings, Action<HashSet<int>> change, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var read = (await settings.GetAsync<int[]>(ReadKey, ct) ?? []).ToHashSet();
            change(read);
            await settings.SetAsync(ReadKey, read.OrderByDescending(i => i).Take(MaxKept).ToArray(), ct);
        }
        finally
        {
            Gate.Release();
        }
        RaiseChanged();
    }
}
