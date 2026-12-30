using System.Security.Cryptography;
using System.Text;
using Trion.Core.Abstractions.Settings;

namespace Trion.Web.Services.Window;

/// <summary>A Trion window linked to this Trion Control Panel (settings key window:links).</summary>
public sealed record WindowLink(string Id, string KeyHash, string Label, DateTimeOffset CreatedAt, DateTimeOffset? LastSeen);

/// <summary>
/// The keys of the Trion windows on this PC. A window gets one after someone signs in inside it
/// (<c>POST /api/window/link</c>, from this machine only) and keeps it encrypted for its Windows
/// user; with it, the window receives notifications and shows the tray status while nobody is
/// signed in. Only a SHA-256 of each key is stored; unlinking (Settings → Notifications) drops it.
/// </summary>
public sealed class WindowLinkStore(ISettingsRepository settings)
{
    private const string Key = "window:links";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<WindowLink>? _links;

    public event Action? Changed;

    public async Task<IReadOnlyList<WindowLink>> GetAllAsync(CancellationToken ct = default) => await LoadAsync(ct);

    /// <summary>Creates a link and returns its key, shown to the window only once.</summary>
    public async Task<string> IssueAsync(string label, CancellationToken ct = default)
    {
        var key = "tw_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await _gate.WaitAsync(ct);
        try
        {
            var links = await LoadAsync(ct);
            links.Add(new WindowLink(Guid.NewGuid().ToString("N")[..12], Hash(key), label, DateTimeOffset.UtcNow, null));
            await settings.SetAsync(Key, links, ct);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return key;
    }

    /// <summary>The link the key belongs to, or null.</summary>
    public async Task<WindowLink?> FindAsync(string? key, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(key) || !key.StartsWith("tw_", StringComparison.Ordinal)) return null;
        var hash = Encoding.ASCII.GetBytes(Hash(key));
        return (await LoadAsync(ct)).FirstOrDefault(l =>
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(l.KeyHash), hash));
    }

    public async Task TouchAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var links = await LoadAsync(ct);
            var i = links.FindIndex(l => l.Id == id);
            if (i < 0 || links[i].LastSeen > DateTimeOffset.UtcNow.AddMinutes(-10)) return;
            links[i] = links[i] with { LastSeen = DateTimeOffset.UtcNow };
            await settings.SetAsync(Key, links, ct);
        }
        finally { _gate.Release(); }
    }

    public async Task RevokeAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var links = await LoadAsync(ct);
            if (links.RemoveAll(l => l.Id == id) == 0) return;
            await settings.SetAsync(Key, links, ct);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private async Task<List<WindowLink>> LoadAsync(CancellationToken ct) =>
        _links ??= await settings.GetAsync<List<WindowLink>>(Key, ct) ?? [];

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
