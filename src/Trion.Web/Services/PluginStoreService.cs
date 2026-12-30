using System.Net.Http;
using System.Net.Http.Json;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Plugins;

namespace Trion.Web.Services;

public sealed class PluginStoreService
{
    private readonly PhoenixIdentityService _phoenixIdentity;
    private readonly UpdatePreferencesStore _prefs;
    private readonly HttpClient             _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public PluginStoreService(PhoenixIdentityService phoenixIdentity, UpdatePreferencesStore prefs)
    {
        _phoenixIdentity = phoenixIdentity;
        _prefs           = prefs;
    }

    /// <summary>
    /// The store's modules for the active key, and its tier as Trion names it ("guest" for a guest key). Tier
    /// names are Trion's: Phoenix's "guest" and "account" as a module's minimum both mean "free" (anyone).
    /// </summary>
    public async Task<(IReadOnlyList<PluginStoreEntry> Plugins, string Tier, string? Error)>
        GetAvailablePluginsAsync(CancellationToken ct = default)
    {
        // The beta channel (Settings -> Updates) lists modules' beta releases where they are newer
        var beta = (await _prefs.GetAsync(ct)).ModulesChannel == "beta";
        using var req = new HttpRequestMessage(
            HttpMethod.Get, ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.Modules) + (beta ? "?channel=beta" : ""));
        await _phoenixIdentity.AddKeyAsync(req, ct);
        if (!req.Headers.Contains("X-API-Key"))
            return ([], "free", "Could not get a Phoenix key. Check your internet connection, or link your Phoenix account.");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return ([], "free", $"Could not reach the module catalog ({(int)resp.StatusCode}).");

            var body = await resp.Content.ReadFromJsonAsync<PluginStoreResponse>(ct);
            if (body is null)
                return ([], "free", "Invalid response from the module catalog.");

            var tier = await _phoenixIdentity.HasAccountKeyAsync(ct) ? await _phoenixIdentity.GetActiveTierAsync(ct) : "guest";
            // Phoenix lists every module, marking those above the key's tier; the store shows what can be installed
            var modules = body.Modules
                .Where(m => !m.Locked)
                .Select(m => m with { MinTier = m.MinTier is null or "guest" ? "free" : PhoenixIdentityService.LocalTier(m.MinTier) })
                .ToList();
            return (modules, tier, null);
        }
        catch (Exception ex)
        {
            return ([], "free", $"Network error: {ex.Message}");
        }
    }

    public Task<string?> GetApiKeyAsync(CancellationToken ct = default) =>
        _phoenixIdentity.GetActiveKeyAsync(ct);

    public Task<string> GetTierAsync(CancellationToken ct = default) =>
        _phoenixIdentity.GetActiveTierAsync(ct);
}
