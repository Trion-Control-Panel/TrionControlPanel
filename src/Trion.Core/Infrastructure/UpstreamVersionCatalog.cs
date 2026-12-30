using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Trion.Plugins.Sdk.Infrastructure;

namespace Trion.Core.Infrastructure;

/// <summary>A Windows build Trion can download, from the project's own site.</summary>
public sealed record UpstreamRelease(
    string  Version,
    string  Channel,
    bool    Recommended,
    string  DownloadUrl,
    string? FallbackUrl,
    string? Sha256);

/// <summary>
/// The Windows (x64) builds of MySQL, nginx and PHP that can be installed, read live from
/// the official sources and cached for an hour:
/// - MySQL: the latest release of each series (8.0, 8.4 LTS, 9.x innovation), found through
///   the official Docker image's tags; zips from cdn.mysql.com (archive as fallback).
/// - nginx: nginx.org/en/download.html (mainline, stable, legacy); zips from nginx.org.
/// - PHP: the Non-Thread-Safe x64 builds in windows.php.net's releases.json (with SHA-256).
/// Only releases listed here can be installed; nothing takes a URL from outside.
/// </summary>
public sealed partial class UpstreamVersionCatalog
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);

    private readonly HttpClient _http;
    private readonly Dictionary<InfraComponent, (DateTimeOffset At, IReadOnlyList<UpstreamRelease> List)> _cache = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public UpstreamVersionCatalog(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("TrionControlPanel/1.0");
    }

    public async Task<IReadOnlyList<UpstreamRelease>> GetAsync(InfraComponent component, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(component, out var hit) && DateTimeOffset.UtcNow - hit.At < CacheFor)
                return hit.List;

            var list = component switch
            {
                InfraComponent.MySql => await MySqlAsync(ct),
                InfraComponent.Nginx => await NginxAsync(ct),
                _                    => await PhpAsync(ct),
            };
            if (list.Count > 0) _cache[component] = (DateTimeOffset.UtcNow, list);
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UpstreamRelease?> FindAsync(InfraComponent component, string version, CancellationToken ct = default) =>
        (await GetAsync(component, ct)).FirstOrDefault(r => r.Version == version);

    // -- MySQL -------------------------------------------------------------------------

    private async Task<IReadOnlyList<UpstreamRelease>> MySqlAsync(CancellationToken ct)
    {
        var result = new List<UpstreamRelease>();
        // Newest first: innovation 9.x, then 8.4 LTS (recommended), then 8.0 (end of life)
        foreach (var (prefix, channel, recommended) in new[] { ("9.", "innovation", false), ("8.4.", "LTS", true), ("8.0.", "end of life", false) })
        {
            var tags = await DockerTagsAsync(prefix, ct);
            foreach (var v in tags.Take(prefix == "8.4." ? 3 : 1))
            {
                var series = $"{v.Major}.{v.Minor}";
                var ver    = v.ToString(3);
                result.Add(new UpstreamRelease(ver, channel, recommended && result.All(r => !r.Recommended),
                    $"https://cdn.mysql.com/Downloads/MySQL-{series}/mysql-{ver}-winx64.zip",
                    $"https://downloads.mysql.com/archives/get/p/23/file/mysql-{ver}-winx64.zip",
                    null));
            }
        }
        return result;
    }

    private async Task<List<Version>> DockerTagsAsync(string prefix, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(await _http.GetStreamAsync(
                $"https://hub.docker.com/v2/repositories/library/mysql/tags?page_size=100&name={Uri.EscapeDataString(prefix)}", ct),
                cancellationToken: ct);
            return doc.RootElement.GetProperty("results").EnumerateArray()
                .Select(t => t.GetProperty("name").GetString() ?? "")
                .Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && ThreePart().IsMatch(n))
                .Select(Version.Parse)
                .Distinct()
                .OrderByDescending(v => v)
                .ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            return [];
        }
    }

    // -- nginx -------------------------------------------------------------------------

    private async Task<IReadOnlyList<UpstreamRelease>> NginxAsync(CancellationToken ct)
    {
        string html;
        try { html = await _http.GetStringAsync("https://nginx.org/en/download.html", ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return []; }

        // The page lists the mainline zip first, then stable, then the legacy ones
        var versions = NginxZip().Matches(html).Select(m => m.Groups[1].Value).Distinct().Take(6).ToList();
        return versions.Select((v, i) => new UpstreamRelease(
            v, i == 0 ? "mainline" : i == 1 ? "stable" : "legacy", i == 1,
            $"https://nginx.org/download/nginx-{v}.zip", null, null)).ToList();
    }

    // -- PHP ---------------------------------------------------------------------------

    // End of security support (php.net/supported-versions); older lines are end of life
    private static readonly Dictionary<string, DateOnly> PhpSupportEnds = new()
    {
        ["8.2"] = new(2026, 12, 31), ["8.3"] = new(2027, 12, 31), ["8.4"] = new(2028, 12, 31), ["8.5"] = new(2029, 12, 31),
    };

    private async Task<IReadOnlyList<UpstreamRelease>> PhpAsync(CancellationToken ct)
    {
        const string Base = "https://downloads.php.net/~windows/releases/";
        JsonDocument doc;
        try { doc = await JsonDocument.ParseAsync(await _http.GetStreamAsync(Base + "releases.json", ct), cancellationToken: ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return []; }

        using (doc)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var lines = new List<(string Minor, UpstreamRelease Release)>();
            foreach (var minor in doc.RootElement.EnumerateObject())
            {
                if (!minor.Value.TryGetProperty("version", out var verEl)) continue;
                var version = verEl.GetString() ?? "";
                // nginx talks to php-cgi over FastCGI: the Non-Thread-Safe x64 build
                var build = minor.Value.EnumerateObject().FirstOrDefault(b =>
                    b.Name.StartsWith("nts-", StringComparison.Ordinal) && b.Name.EndsWith("-x64", StringComparison.Ordinal) &&
                    b.Value.ValueKind == JsonValueKind.Object && b.Value.TryGetProperty("zip", out _));
                if (build.Value.ValueKind != JsonValueKind.Object || !ThreePart().IsMatch(version)) continue;

                var zip  = build.Value.GetProperty("zip");
                var path = zip.GetProperty("path").GetString() ?? "";
                if (!SafeFileName().IsMatch(path)) continue;
                var sha  = zip.TryGetProperty("sha256", out var s) ? s.GetString() : null;

                var supported = PhpSupportEnds.TryGetValue(minor.Name, out var end) && end >= today;
                lines.Add((minor.Name, new UpstreamRelease(version, supported ? "supported" : "end of life", false,
                    Base + path, Base + "archives/" + path, sha)));
            }

            var ordered = lines.OrderByDescending(l => Version.Parse(l.Release.Version)).ToList();
            // Recommended: the newest line that has had a few patch releases
            var pick = ordered.FirstOrDefault(l => l.Release.Channel == "supported" && Version.Parse(l.Release.Version).Build >= 5);
            return ordered.Select(l => ReferenceEquals(l.Release, pick.Release) ? l.Release with { Recommended = true } : l.Release).ToList();
        }
    }

    [GeneratedRegex(@"^\d+\.\d+\.\d+$")]
    private static partial Regex ThreePart();

    [GeneratedRegex(@"/download/nginx-(\d+\.\d+\.\d+)\.zip")]
    private static partial Regex NginxZip();

    [GeneratedRegex(@"^[A-Za-z0-9.\-_]+\.zip$")]
    private static partial Regex SafeFileName();
}
