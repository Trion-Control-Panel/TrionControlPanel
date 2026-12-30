using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Trion.Web.Window;

/// <summary>One notification from Trion Control Panel (what Web Push would show).</summary>
internal sealed record TrionNotification(string Title, string Body, string Url, string Tag);

/// <summary>A line of the tray menu's status: a service or a game server.</summary>
internal sealed record TrionStatusLine(string Name, string State, string Text, bool Active = false);

internal sealed record TrionStatus(IReadOnlyList<TrionStatusLine> Services, IReadOnlyList<TrionStatusLine> Servers);

/// <summary>
/// The window's own connection to Trion Control Panel, for the tray: its key (received from the
/// page after someone signed in inside the window, kept encrypted for this Windows user with
/// DPAPI), the notification feed and the status / start-all / stop-all calls
/// (Trion.Web/Api/WindowEndpoints.cs). Works while nobody is signed in.
/// </summary>
internal sealed class WindowLink : IDisposable
{
    private const string KeyHeader = "X-Trion-Window-Key";
    private static readonly string KeyFile =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Trion", "Window", "link.key");
    private static readonly byte[] Entropy = "Trion window link"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Uri _baseUrl;
    private readonly HttpClient _http;
    private string? _key;

    public WindowLink(Uri baseUrl)
    {
        _baseUrl = baseUrl;
        _http = new HttpClient(new HttpClientHandler
        {
            // Only ever this machine (loopback); Trion's own certificate is self-signed
            ServerCertificateCustomValidationCallback = (req, _, _, _) => req.RequestUri?.IsLoopback == true,
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _key = Load();
    }

    public bool IsLinked => _key is not null;

    /// <summary>Raised on the thread pool for every notification.</summary>
    public event Action<TrionNotification>? Notification;

    /// <summary>Raised when Trion no longer accepts the key (unlinked in Settings → Notifications).</summary>
    public event Action? Unlinked;

    public void SetKey(string key)
    {
        _key = key;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
            File.WriteAllBytes(KeyFile, ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { }
    }

    private void Forget()
    {
        _key = null;
        try { File.Delete(KeyFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Unlinked?.Invoke();
    }

    private static string? Load()
    {
        try
        {
            return File.Exists(KeyFile)
                ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(KeyFile), Entropy, DataProtectionScope.CurrentUser))
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { return null; }
    }

    // -- Notifications ------------------------------------------------------------------

    /// <summary>
    /// Listens for notifications until <paramref name="ct"/> ends: connects whenever there is a
    /// key, reconnects after Trion restarts, waits while there is none.
    /// </summary>
    public async Task ListenAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            if (_key is null) { await Wait(TimeSpan.FromSeconds(3), ct); continue; }
            try
            {
                using var req = Request(HttpMethod.Get, "api/window/events");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized) { Forget(); continue; }
                res.EnsureSuccessStatusCode();
                delay = TimeSpan.FromSeconds(2);

                using var reader = new StreamReader(await res.Content.ReadAsStreamAsync(ct));
                while (!ct.IsCancellationRequested)
                {
                    // Trion sends a comment every 25 s: silence for a minute means the connection is gone
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(TimeSpan.FromSeconds(60));
                    var line = await reader.ReadLineAsync(idle.Token);
                    if (line is null) break;
                    if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                    if (JsonSerializer.Deserialize<TrionNotification>(line[6..], Json) is { } n) Notification?.Invoke(n);
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or JsonException
                                      && !ct.IsCancellationRequested)
            {
                await Wait(delay, ct);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }

    // -- Tray status and actions --------------------------------------------------------

    /// <summary>The services and game servers, or null (not linked, or Trion not answering).</summary>
    public async Task<TrionStatus?> GetStatusAsync(CancellationToken ct = default)
    {
        if (_key is null) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var res = await _http.SendAsync(Request(HttpMethod.Get, "api/window/status"), timeout.Token);
            if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized) { Forget(); return null; }
            if (!res.IsSuccessStatusCode) return null;
            return await res.Content.ReadFromJsonAsync<TrionStatus>(Json, timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) { return null; }
    }

    /// <summary>Start all or stop all; returns what failed (empty when everything worked).</summary>
    public async Task<IReadOnlyList<string>> RunAsync(bool start, CancellationToken ct = default)
    {
        if (_key is null) return ["This window is not linked: sign in inside it once."];
        try
        {
            using var res = await _http.SendAsync(Request(HttpMethod.Post, start ? "api/window/servers/start-all" : "api/window/servers/stop-all"), ct);
            if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized) { Forget(); return ["This window was unlinked."]; }
            res.EnsureSuccessStatusCode();
            var body = await res.Content.ReadFromJsonAsync<RunResult>(Json, ct);
            return body?.Errors ?? [];
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            return [$"Trion Control Panel is not answering ({e.Message})."];
        }
    }

    private sealed record RunResult(IReadOnlyList<string> Errors);

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, new Uri(_baseUrl, path));
        req.Headers.Add(KeyHeader, _key);
        return req;
    }

    private static async Task Wait(TimeSpan t, CancellationToken ct)
    {
        try { await Task.Delay(t, ct); } catch (OperationCanceledException) { }
    }

    public void Dispose() => _http.Dispose();
}
