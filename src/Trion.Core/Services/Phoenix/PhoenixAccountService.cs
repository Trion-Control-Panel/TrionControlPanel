using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Logging;

namespace Trion.Core.Services.Phoenix;

/// <summary>What the account panel shows: tier and point balance of the active Phoenix key.</summary>
public sealed record PhoenixAccountStatus(
    bool   IsAccount,       // false = anonymous guest key
    string Tier,
    string TierName,
    int    Points,          // -1 = unlimited
    int    StartingPoints,  // the tier's daily points
    bool   EarlyAccess);    // a tester: gets builds still in testing

/// <summary>One of the account's custom repacks (Legend): GET /api/v1/custom-repacks.</summary>
public sealed record CustomRepack(
    [property: JsonPropertyName("id")]          int                Id,
    [property: JsonPropertyName("name")]        string             Name,
    [property: JsonPropertyName("core")]        string             Core,
    [property: JsonPropertyName("core_name")]   string?            CoreName,
    [property: JsonPropertyName("expansion")]   string?            Expansion,
    [property: JsonPropertyName("modules")]     List<string>?      Modules,
    /// <summary>How many other supporters saved the same configuration (it is built once for all).</summary>
    [property: JsonPropertyName("shared_with")] int                SharedWith,
    [property: JsonPropertyName("build")]       CustomRepackBuild? Build,
    [property: JsonPropertyName("building")]    CustomRepackRun?   Building);

/// <summary>The custom repack's published build.</summary>
public sealed record CustomRepackBuild(
    [property: JsonPropertyName("version")]  string  Version,
    [property: JsonPropertyName("size")]     long?   Size,
    [property: JsonPropertyName("built_at")] string? BuiltAt);

/// <summary>A build on its way: status queued or building, progress in percent.</summary>
public sealed record CustomRepackRun(
    [property: JsonPropertyName("status")]   string Status,
    [property: JsonPropertyName("progress")] int?   Progress);

/// <summary>
/// Account details for Trion.Web's account panel -- the counterpart of the
/// Desktop account popup. Also notices when Phoenix no longer accepts this
/// install's account key (signed out from the website) and unlinks it.
/// </summary>
public sealed class PhoenixAccountService
{
    private readonly PhoenixIdentityService _identity;
    private readonly ILogger                _log;
    private readonly HttpClient             _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public PhoenixAccountService(PhoenixIdentityService identity, TrionLogger trionLogger)
    {
        _identity = identity;
        _log      = trionLogger.CreateLogger(nameof(PhoenixAccountService));
    }

    private static string BaseUrl => PhoenixBackend.Host;

    /// <summary>Phoenix page where the user manages the account and its signed-in devices.</summary>
    public static string AccountPageUrl => $"{BaseUrl}/profile";

    /// <summary>Tier and points of the active key, or null when there is no key or Phoenix is unreachable.</summary>
    public async Task<PhoenixAccountStatus?> GetStatusAsync(CancellationToken ct = default)
    {
        var isAccount = await _identity.HasAccountKeyAsync(ct);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiEndpoints.Url(BaseUrl, ApiEndpoints.Me));
            await _identity.AddKeyAsync(req, ct);
            if (!req.Headers.Contains("X-API-Key")) return null;
            using var resp = await _http.SendAsync(req, ct);

            // A definite no for the account key: revoked (signed out on the website) or the account banned.
            // For the guest key: expired (unused for 7 days): the next call gets a new one
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                if (isAccount) await _identity.ClearAccountKeyAsync(ct);
                else if (resp.StatusCode == HttpStatusCode.Unauthorized) await _identity.ForgetGuestKeyAsync(ct);
                return null;
            }
            if (!resp.IsSuccessStatusCode) return null;

            var me = await resp.Content.ReadFromJsonAsync<PhoenixAccountInfo>(ct);
            if (me is null) return null;

            var tier = PhoenixIdentityService.LocalTier(me.Tier);
            return new PhoenixAccountStatus(isAccount && me.Kind == "account", tier, me.TierName ?? tier,
                me.Points ?? -1, me.PointsDaily ?? 0, me.Tester);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _log.LogDebug(ex, "Could not fetch Phoenix account status.");
            return null;
        }
    }

    /// <summary>The account's custom repacks; empty for guests, accounts without Legend, or when unreachable.</summary>
    public async Task<IReadOnlyList<CustomRepack>> GetCustomRepacksAsync(CancellationToken ct = default)
    {
        if (!await _identity.HasAccountKeyAsync(ct)) return [];
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiEndpoints.Url(BaseUrl, ApiEndpoints.CustomRepacks));
            await _identity.AddKeyAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return [];   // 403: not Legend
            return await resp.Content.ReadFromJsonAsync<List<CustomRepack>>(ct) ?? [];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _log.LogDebug(ex, "Could not fetch the custom repacks.");
            return [];
        }
    }

    /// <summary>A short-lived download link for a custom repack's published build, or null (not built, unreachable).</summary>
    public async Task<string?> GetCustomRepackDownloadUrlAsync(int id, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                ApiEndpoints.Url(BaseUrl, $"{ApiEndpoints.CustomRepacks}/{id}/download"));
            await _identity.AddKeyAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadFromJsonAsync<DownloadResponse>(ct);
            return string.IsNullOrEmpty(body?.Url) ? null : body.Url;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _log.LogDebug(ex, "Could not get the custom repack's download link.");
            return null;
        }
    }

    private sealed record DownloadResponse(
        [property: JsonPropertyName("url")] string? Url);
}
