using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Logging;
using Trion.Plugins.Sdk.Phoenix;
using Trion.Plugins.Sdk.Platform;

namespace Trion.Core.Services.Phoenix;

/// <summary>
/// Phoenix community content (news, supporters, donation goal) and bug-report
/// submission -- the Trion.Web counterpart of Trion.Desktop's NewsService,
/// SupportersService, DonationGoalService and BugReportService. Implements the
/// plugin-facing <see cref="IPhoenixContent"/> contract directly since the
/// records are plain DTOs with no host internals to hide.
/// </summary>
public sealed class PhoenixContentService : IPhoenixContent
{
    private readonly PhoenixIdentityService _identity;
    private readonly TrionLogger            _trionLogger;
    private readonly ILogger                _log;
    private readonly HttpClient             _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    // A report with its log files can be 10 MB: more time than a plain call
    private readonly HttpClient             _upload = new() { Timeout = TimeSpan.FromMinutes(3) };

    public PhoenixContentService(PhoenixIdentityService identity, TrionLogger trionLogger)
    {
        _identity    = identity;
        _trionLogger = trionLogger;
        _log         = trionLogger.CreateLogger(nameof(PhoenixContentService));
    }

    private static string BaseUrl => PhoenixBackend.Host;

    // The last news list per count, with Phoenix's ETag for it. Modules check for news
    // every few minutes; while nothing changed Phoenix answers an empty 304.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (string ETag, IReadOnlyList<NewsItem> Items)> _news = new();

    public async Task<IReadOnlyList<NewsItem>> GetNewsAsync(int count = 20, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{ApiEndpoints.Url(BaseUrl, ApiEndpoints.News)}?limit={count}");
            var known = _news.TryGetValue(count, out var cached);
            if (known) req.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
            await _identity.AddKeyAsync(req, ct);

            using var resp = await _http.SendAsync(req, ct);
            if (known && resp.StatusCode == System.Net.HttpStatusCode.NotModified)
                return cached.Items;
            resp.EnsureSuccessStatusCode();

            var dtos  = await resp.Content.ReadFromJsonAsync<List<NewsDto>>(ct);
            var items = dtos?.Select(n => new NewsItem(n.Id, n.Title, n.Summary, n.Category, n.PublishedAt ?? "", WebLink.Safe(n.Url)))
                             .ToArray() ?? [];
            if (resp.Headers.ETag is { } etag) _news[count] = (etag.ToString(), items);
            return items;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("Could not load Phoenix news: {Error}", ex.Message);
            return [];
        }
    }

    public async Task<IReadOnlyList<SupporterEntry>> GetSupportersAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiEndpoints.Url(BaseUrl, ApiEndpoints.Supporters));
            await _identity.AddKeyAsync(req, ct);
            using var http = await _http.SendAsync(req, ct);
            http.EnsureSuccessStatusCode();
            var resp = await http.Content.ReadFromJsonAsync<SupporterListDto>(ct);
            return resp?.Supporters?
                       .Select(s => new SupporterEntry(s.Username, "supporter", s.Tier, s.TierName ?? s.Tier, s.TierColor ?? "", s.SupporterSince ?? "", s.Avatar, s.Discord))
                       .ToArray() ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("Could not load Phoenix supporters: {Error}", ex.Message);
            return [];
        }
    }

    public async Task<DonationGoal?> GetDonationGoalAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiEndpoints.Url(BaseUrl, ApiEndpoints.DonationGoal));
            await _identity.AddKeyAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var g = await resp.Content.ReadFromJsonAsync<DonationGoalDto>(ct);
            return g is null || !g.Enabled ? null : new DonationGoal(g.Currency, g.Goal, g.Raised, WebLink.Safe(g.SupportUrl));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("Could not load Phoenix donation goal: {Error}", ex.Message);
            return null;
        }
    }

    public async Task<BugReportResult> SubmitBugReportAsync(BugReport report, CancellationToken ct = default)
    {
        // The SDK's Description is Phoenix's title (at most 150 characters), Content its body
        var title  = report.Description.Trim();
        var fields = new Dictionary<string, string?>
        {
            ["trion_version"] = typeof(PhoenixContentService).Assembly.GetName().Version?.ToString(4) ?? "unknown",
            ["os"]            = HostPlatform.OsName,
            ["category"]      = report.Category,
            ["repack_slug"]   = string.IsNullOrWhiteSpace(report.RepackSlug) ? null : report.RepackSlug.Trim(),
            ["title"]         = title.Length > 150 ? title[..150] : title,
            ["body"]          = report.Content.Trim(),
        };
        return await SendAsync(ApiEndpoints.Url(BaseUrl, ApiEndpoints.BugReports), fields, report.AttachLogs, ct);
    }

    public Task<IReadOnlyList<BugReportLogFile>> GetBugReportLogFilesAsync(CancellationToken ct = default) =>
        Task.FromResult(BugReportLogs.List(_trionLogger.CurrentFolder));

    public async Task<BugReportList?> GetMyBugReportsAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiEndpoints.Url(BaseUrl, ApiEndpoints.BugReports));
            await _identity.AddKeyAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                return new BugReportList(true, [], 0);   // a guest key: nobody to answer to
            resp.EnsureSuccessStatusCode();
            var dto = await resp.Content.ReadFromJsonAsync<BugListDto>(ct);
            return new BugReportList(false, dto?.Reports?.Select(Summary).ToArray() ?? [], dto?.Unread ?? 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("Could not load the bug reports: {Error}", ex.Message);
            return null;
        }
    }

    public async Task<BugReportThread?> GetBugReportAsync(int id, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{ApiEndpoints.Url(BaseUrl, ApiEndpoints.BugReports)}/{id}");
            await _identity.AddKeyAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var dto = await resp.Content.ReadFromJsonAsync<BugDto>(ct);
            if (dto is null) return null;
            var messages = dto.Messages?.Select(m => new BugReportMessage(m.Id, m.FromTeam, m.Body ?? "", m.File, m.CreatedAt)).ToArray() ?? [];
            return new BugReportThread(Summary(dto), dto.Body ?? "", messages);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning("Could not load bug report {Id}: {Error}", id, ex.Message);
            return null;
        }
    }

    public Task<BugReportResult> ReplyToBugReportAsync(int id, string body, bool attachLogs, CancellationToken ct = default) =>
        SendAsync($"{ApiEndpoints.Url(BaseUrl, ApiEndpoints.BugReports)}/{id}/messages",
            new Dictionary<string, string?> { ["body"] = body.Trim() }, attachLogs, ct);

    // A report or an answer: JSON, or a form with the zip of today's log files as "log"
    private async Task<BugReportResult> SendAsync(string url, Dictionary<string, string?> fields, bool attachLogs, CancellationToken ct)
    {
        try
        {
            HttpContent content;
            if (attachLogs)
            {
                var form = new MultipartFormDataContent();
                foreach (var (key, value) in fields)
                    if (value is not null) form.Add(new StringContent(value), key);
                var zip  = new ByteArrayContent(BugReportLogs.Zip(_trionLogger.CurrentFolder));
                zip.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
                form.Add(zip, "log", $"trion-logs-{DateTime.UtcNow:yyyyMMdd}.zip");
                content = form;
            }
            else
            {
                content = JsonContent.Create(fields.Where(f => f.Value is not null).ToDictionary());
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            req.Headers.Accept.ParseAdd("application/json");
            await _identity.AddKeyAsync(req, ct);

            using var resp = await _upload.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
                return new BugReportResult(true, null);

            // Phoenix's own words where it has them (422: which field is too short, ...)
            if ((int)resp.StatusCode == 503)
                return new BugReportResult(false, "Flying Phoenix is in maintenance, so the report could not be sent. Please try again later.");
            string? message = null;
            try { message = (await resp.Content.ReadFromJsonAsync<ErrorDto>(ct))?.Message; }
            catch (System.Text.Json.JsonException) { }
            return new BugReportResult(false, string.IsNullOrWhiteSpace(message)
                ? $"Phoenix answered {(int)resp.StatusCode}." : message);
        }
        catch (HttpRequestException ex)
        {
            return new BugReportResult(false, ex.Message);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new BugReportResult(false, "The request timed out.");
        }
    }

    private static BugReportSummary Summary(BugDto d) =>
        new(d.Id, d.Title ?? "", d.Category ?? "", d.Repack, d.Status ?? "new", d.StatusName ?? d.Status ?? "", d.Note,
            d.Unread, d.CreatedAt, d.UpdatedAt);

    private sealed class BugListDto
    {
        [JsonPropertyName("reports")] public List<BugDto>? Reports { get; set; }
        [JsonPropertyName("unread")]  public int Unread { get; set; }
    }

    private sealed class BugDto
    {
        [JsonPropertyName("id")]          public int     Id { get; set; }
        [JsonPropertyName("title")]       public string? Title { get; set; }
        [JsonPropertyName("category")]    public string? Category { get; set; }
        [JsonPropertyName("repack")]      public string? Repack { get; set; }
        [JsonPropertyName("status")]      public string? Status { get; set; }
        [JsonPropertyName("status_name")] public string? StatusName { get; set; }
        [JsonPropertyName("note")]        public string? Note { get; set; }
        [JsonPropertyName("unread")]      public int     Unread { get; set; }
        [JsonPropertyName("created_at")]  public DateTimeOffset? CreatedAt { get; set; }
        [JsonPropertyName("updated_at")]  public DateTimeOffset? UpdatedAt { get; set; }
        [JsonPropertyName("body")]        public string? Body { get; set; }
        [JsonPropertyName("messages")]    public List<BugMessageDto>? Messages { get; set; }
    }

    private sealed class BugMessageDto
    {
        [JsonPropertyName("id")]         public int     Id { get; set; }
        [JsonPropertyName("from_team")]  public bool    FromTeam { get; set; }
        [JsonPropertyName("body")]       public string? Body { get; set; }
        [JsonPropertyName("file")]       public string? File { get; set; }
        [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
    }

    // -- Ads of a players' website ------------------------------------------------
    // Whether there are any is decided in Phoenix alone (Admin -> Content -> Game website ads): GET /api/v1/site-ads
    // is asked every five minutes and what it lists is handed on. When Phoenix cannot be asked the last list stays
    // for half an hour, then there is none. A banner's picture is fetched here and served by the module's site
    // itself, so a visitor's browser never talks to Phoenix.

    private const int MaxAdImageBytes = 1024 * 1024 + 4096;
    private const int MaxAdCode       = 8000;

    private readonly HttpClient    _adHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly SemaphoreSlim _adGate = new(1, 1);
    private IReadOnlyList<AdEntry> _ads = [];
    private DateTime _adsAsked = DateTime.MinValue, _adsAnswered = DateTime.MinValue;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SiteAdImage> _adImages = new();

    private sealed record AdEntry(SiteAdInfo Ad, string? ImageUrl);

    public async Task<IReadOnlyList<SiteAdInfo>> GetSiteAdsAsync(CancellationToken ct = default)
    {
        if (DateTime.UtcNow - _adsAsked > TimeSpan.FromMinutes(5)) await RefreshAdsAsync(ct);
        return [.. _ads.Select(e => e.Ad)];
    }

    public async Task<SiteAdImage?> GetSiteAdImageAsync(int id, CancellationToken ct = default)
    {
        await GetSiteAdsAsync(ct);
        if (_ads.FirstOrDefault(e => e.Ad.Id == id && e.Ad.Kind == "banner") is not { ImageUrl: { } url } entry) return null;
        var key = $"{id}:{entry.Ad.Version}";
        if (_adImages.TryGetValue(key, out var hit)) return hit;
        try
        {
            // A public file of Phoenix's own (not an API call, so no key goes with it); never another host
            using var resp = await _adHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            if (resp.Content.Headers.ContentLength > MaxAdImageBytes) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxAdImageBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            var bytes = buffer.ToArray();
            if (ImageType(bytes) is not { } type) return null;

            // Only the current picture of each ad is kept
            foreach (var old in _adImages.Keys.Where(k => k.StartsWith($"{id}:", StringComparison.Ordinal))) _adImages.TryRemove(old, out _);
            return _adImages[key] = new SiteAdImage(bytes, type);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            _log.LogWarning("Site ads: could not fetch the picture of ad {Id}: {Error}", id, e.Message);
            return null;
        }
    }

    private async Task RefreshAdsAsync(CancellationToken ct)
    {
        await _adGate.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow - _adsAsked <= TimeSpan.FromMinutes(5)) return;
            _adsAsked = DateTime.UtcNow;

            using var req = new HttpRequestMessage(HttpMethod.Get, ApiEndpoints.Url(BaseUrl, ApiEndpoints.SiteAds));
            await _identity.AddKeyAsync(req, ct);
            using var resp = await _adHttp.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var dto = await resp.Content.ReadFromJsonAsync<AdListDto>(ct);

            _ads         = dto is { Enabled: true, Ads: { } ads } ? [.. ads.Select(ReadAd).OfType<AdEntry>().Take(30)] : [];
            _adsAnswered = DateTime.UtcNow;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            // Phoenix away or in maintenance: the last list for half an hour, then none
            if (DateTime.UtcNow - _adsAnswered > TimeSpan.FromMinutes(30)) _ads = [];
            _log.LogDebug("Site ads: Phoenix could not be asked: {Error}", e.Message);
        }
        finally
        {
            _adGate.Release();
        }
    }

    // One ad as Phoenix sent it, or null when a value is not what it has to be
    private static AdEntry? ReadAd(AdDto a)
    {
        // Which places there are is for Phoenix and the module that shows the ads to agree on (left, right, bottom
        // since 2026-11-28): passed on as it came, if it is one short word
        var placement = a.Placement is { Length: > 0 and <= 10 } p && p.All(char.IsAsciiLetterLower) ? a.Placement : "bottom";
        var version   = new string([.. (a.Version ?? "").Where(char.IsAsciiLetterOrDigit).Take(20)]);
        if (a.Kind == "code")
            return a.Code is { Length: > 0 and <= MaxAdCode } code
                ? new AdEntry(new SiteAdInfo(a.Id, placement, "code", null, "", code, version, ReadAdFallback(a.Fallback)), null) : null;

        // A banner: an https link, and a picture that is a file of this Phoenix
        if (!Uri.TryCreate(a.Link, UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps) return null;
        if (!Uri.TryCreate(a.Image, UriKind.Absolute, out var image) || !Uri.TryCreate(PhoenixBackend.Host, UriKind.Absolute, out var phoenix)
            || !string.Equals(image.Host, phoenix.Host, StringComparison.OrdinalIgnoreCase) || image.Port != phoenix.Port || image.Scheme != phoenix.Scheme)
            return null;
        var alt = (a.Alt ?? "").Trim();
        return new AdEntry(new SiteAdInfo(a.Id, placement, "banner", link.AbsoluteUri, alt.Length <= 150 ? alt : alt[..150], null, version), image.AbsoluteUri);
    }

    // The stand-in sentence, cut to its length; its link only when it is https and has words
    private static SiteAdFallback? ReadAdFallback(AdFallbackDto? f)
    {
        var text = (f?.Text ?? "").Trim();
        if (text.Length == 0) return null;
        if (text.Length > 200) text = text[..200];
        var label = (f!.Label ?? "").Trim();
        var linked = label.Length is > 0 and <= 40 && Uri.TryCreate(f.Link, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps;
        return new SiteAdFallback(text, linked ? label : null, linked ? new Uri(f.Link!).AbsoluteUri : null);
    }

    /// <summary>The image type from the file's first bytes (PNG, JPEG, GIF, WebP), or null: nothing else is served as a picture.</summary>
    public static string? ImageType(ReadOnlySpan<byte> b) =>
        b.Length > 12 && b[..8].SequenceEqual<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ? "image/jpeg"
        : b.Length > 6 && b[..4].SequenceEqual("GIF8"u8) ? "image/gif"
        : b.Length > 12 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
        : null;

    // -- Phoenix wire DTOs ------------------------------------------------------

    private sealed record AdListDto(
        [property: JsonPropertyName("enabled")] bool Enabled,
        [property: JsonPropertyName("ads")]     List<AdDto>? Ads);

    private sealed record AdDto(
        [property: JsonPropertyName("id")]        int     Id,
        [property: JsonPropertyName("placement")] string? Placement,
        [property: JsonPropertyName("kind")]      string? Kind,
        [property: JsonPropertyName("image")]     string? Image,
        [property: JsonPropertyName("link")]      string? Link,
        [property: JsonPropertyName("alt")]       string? Alt,
        [property: JsonPropertyName("code")]      string? Code,
        [property: JsonPropertyName("version")]   string? Version,
        [property: JsonPropertyName("fallback")]  AdFallbackDto? Fallback = null);

    private sealed record AdFallbackDto(
        [property: JsonPropertyName("text")]  string? Text,
        [property: JsonPropertyName("label")] string? Label,
        [property: JsonPropertyName("link")]  string? Link);

    private sealed record NewsDto(
        [property: JsonPropertyName("id")]          int     Id,
        [property: JsonPropertyName("title")]       string  Title,
        [property: JsonPropertyName("summary")]     string  Summary,
        [property: JsonPropertyName("category")]    string  Category,
        [property: JsonPropertyName("published_at")] string? PublishedAt,
        [property: JsonPropertyName("url")]         string? Url);

    private sealed record SupporterListDto(
        [property: JsonPropertyName("total")]      int                 Total,
        [property: JsonPropertyName("supporters")] List<SupporterDto>? Supporters);

    private sealed record SupporterDto(
        [property: JsonPropertyName("username")]        string  Username,
        [property: JsonPropertyName("tier")]            string  Tier,
        [property: JsonPropertyName("tier_name")]       string? TierName,
        [property: JsonPropertyName("tier_color")]      string? TierColor,
        [property: JsonPropertyName("supporter_since")] string? SupporterSince,
        [property: JsonPropertyName("avatar")]          string? Avatar = null,
        [property: JsonPropertyName("discord")]         string? Discord = null);

    private sealed record DonationGoalDto(
        [property: JsonPropertyName("enabled")]     bool    Enabled,
        [property: JsonPropertyName("currency")]    string  Currency,
        [property: JsonPropertyName("goal")]        decimal Goal,
        [property: JsonPropertyName("raised")]      decimal Raised,
        [property: JsonPropertyName("support_url")] string? SupportUrl);

    private sealed record ErrorDto(
        [property: JsonPropertyName("message")] string? Message);
}
