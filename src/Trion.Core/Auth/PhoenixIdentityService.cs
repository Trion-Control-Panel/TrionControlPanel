using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Constants;
using Trion.Core.Logging;
using Trion.Core.Setup;

namespace Trion.Core.Auth;

/// <summary>
/// Single source of truth for "which Phoenix identity does this Trion.Web
/// instance currently have," matching Trion.Desktop's ApiKeyService split:
///
/// - A real linked account's key is a genuine long-lived credential. It lives in
///   <see cref="ISecretStore"/> (DPAPI on Windows), never in the settings database;
///   only its tier (<see cref="SetupKeys.PhoenixApiTier"/>) is a plain setting.
///   Written via <see cref="SetAccountKeyAsync"/> by EmulatorAuthService on login
///   or SetupService during setup.
/// - A guest key is anonymous. Phoenix (API v1) lets one live until it goes unused
///   for 7 days, and hands out few per address and hour, so it is kept in the
///   secret store too and reused across restarts; a new one is fetched only when
///   there is none or Phoenix no longer accepts it (<see cref="ForgetGuestKeyAsync"/>).
///
/// Consumers (PluginInstaller, RepackInstaller, PluginStoreService, ...) call
/// GetActiveKeyAsync()/GetActiveTierAsync() instead of reading the settings
/// keys directly, so the real-vs-guest fallback lives in exactly one place.
/// </summary>
public sealed class PhoenixIdentityService
{
    // Secret-store name for the linked account's API key, and the setting for its tier:
    // one per backend (PhoenixBackend), so a beta-backend key never replaces the live one
    private static string AccountKeySecret => "phoenix_api_key" + PhoenixBackend.KeySuffix;
    private static string TierKey          => SetupKeys.PhoenixApiTier + PhoenixBackend.KeySuffix;
    private static string GuestKeySecret   => "phoenix_guest_key" + PhoenixBackend.KeySuffix;

    private readonly ISettingsRepository _settings;
    private readonly ISecretStore        _secrets;
    private readonly ILogger             _log;
    private readonly HttpClient          _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    // Also in the secret store (GuestKeySecret), read back on first use
    private string? _guestKey;
    private string? _guestTier;
    private DateTimeOffset _guestRetryAt;

    /// <summary>Raised when a Phoenix account is linked, unlinked or revoked.</summary>
    public event Action? AccountChanged;

    public PhoenixIdentityService(ISettingsRepository settings, ISecretStore secrets, TrionLogger trionLogger)
    {
        _settings = settings;
        _secrets  = secrets;
        _log      = trionLogger.CreateLogger(nameof(PhoenixIdentityService));
    }

    /// <summary>
    /// Call once at process startup. Without a linked account it makes sure there is a guest key: the
    /// stored one, else a new one from Phoenix.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var realKey = await GetAccountKeyAsync(ct);
        if (!string.IsNullOrEmpty(realKey))
        {
            _log.LogInformation("Phoenix identity: real account key already linked, skipping guest key fetch.");
            return;
        }
        if (StoredGuestKey() is not null) return;

        var (ok, error) = await AcquireGuestKeyAsync(ct);
        if (!ok)
            _log.LogWarning("Phoenix identity: guest key fetch failed at startup: {Error}", error);
    }

    /// <summary>
    /// The guest key to use: the one already held or stored, else a new one from Phoenix (kept in the
    /// secret store, so a restart does not ask for another).
    /// </summary>
    public async Task<(bool Ok, string? Error)> AcquireGuestKeyAsync(CancellationToken ct = default)
    {
        if (StoredGuestKey() is not null) return (true, null);
        try
        {
            // The one call without a key: how a key is got in the first place
            var url = ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.GuestKey);
            using var resp = await _http.PostAsync(url, null, ct);

            if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                var wait = resp.Headers.RetryAfter?.Delta is { } d ? $" Try again in {Math.Max(1, (int)Math.Ceiling(d.TotalMinutes))} min." : "";
                return (false, "Phoenix hands out only a few guest keys per hour from one address, and this one has had them." + wait +
                               " Or link a Phoenix account instead.");
            }
            if (!resp.IsSuccessStatusCode)
                return (false, $"Could not obtain a guest key ({(int)resp.StatusCode}).");

            var body = await resp.Content.ReadFromJsonAsync<GuestKeyResponse>(ct);
            if (body is null || string.IsNullOrEmpty(body.Key))
                return (false, "Invalid response from the Phoenix API.");

            _guestKey  = body.Key;
            _secrets.SetSecret(GuestKeySecret, body.Key);
            _guestTier = "free";
            return (true, null);
        }
        catch (HttpRequestException)
        {
            return (false, "Cannot reach the Trion/Phoenix server. Check your internet connection.");
        }
        catch (TaskCanceledException)
        {
            return (false, "Request timed out.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Real account key if one is linked, else the in-memory guest key, else null. A guest
    /// key that could not be fetched at startup (offline) is fetched again here.
    /// </summary>
    public async Task<string?> GetActiveKeyAsync(CancellationToken ct = default)
    {
        var realKey = await GetAccountKeyAsync(ct);
        if (!string.IsNullOrEmpty(realKey)) return realKey;
        // Phoenix allows few guest keys per hour, so retry at most every 5 minutes
        if (StoredGuestKey() is null && DateTimeOffset.UtcNow >= _guestRetryAt)
        {
            _guestRetryAt = DateTimeOffset.UtcNow.AddMinutes(5);
            await AcquireGuestKeyAsync(ct);
        }
        return _guestKey;
    }

    /// <summary>
    /// Adds the active key as X-API-Key. Every Phoenix API call needs one (Phoenix answers
    /// 401 without); only fetching the guest key itself goes without.
    /// </summary>
    public async Task AddKeyAsync(HttpRequestMessage request, CancellationToken ct = default)
    {
        var key = await GetActiveKeyAsync(ct);
        if (!string.IsNullOrEmpty(key))
            request.Headers.TryAddWithoutValidation("X-API-Key", key);
    }

    /// <summary>Real account tier if one is linked, else the in-memory guest tier, else "free".</summary>
    public async Task<string> GetActiveTierAsync(CancellationToken ct = default)
    {
        var realKey  = await GetAccountKeyAsync(ct);
        if (!string.IsNullOrEmpty(realKey))
            return await _settings.GetAsync<string>(TierKey, ct) ?? "free";

        return _guestTier ?? "free";
    }

    /// <summary>The guest key held in memory, else the stored one (then held), else null.</summary>
    private string? StoredGuestKey()
    {
        if (_guestKey is not null) return _guestKey;
        var stored = _secrets.GetSecret(GuestKeySecret);
        if (string.IsNullOrEmpty(stored)) return null;
        _guestTier = "free";
        return _guestKey = stored;
    }

    /// <summary>
    /// Phoenix no longer accepts the guest key (unused for 7 days, or removed): forget it, so the next call
    /// fetches a new one.
    /// </summary>
    public Task ForgetGuestKeyAsync(CancellationToken ct = default)
    {
        _guestKey = null;
        _secrets.DeleteSecret(GuestKeySecret);
        _guestRetryAt = DateTimeOffset.MinValue;
        _log.LogInformation("Phoenix identity: the guest key is no longer valid; a new one is fetched on the next call.");
        return Task.CompletedTask;
    }

    /// <summary>Stores a linked account's API key (secret store) and tier (settings).</summary>
    public async Task SetAccountKeyAsync(string apiKey, string tier, CancellationToken ct = default)
    {
        _secrets.SetSecret(AccountKeySecret, apiKey);
        await _settings.SetAsync(TierKey, tier, ct);
        await _settings.DeleteAsync(SetupKeys.PhoenixApiKey, ct);   // never leave a plain-text copy
        AccountChanged?.Invoke();
    }

    /// <summary>
    /// The linked account's key, or null. Older versions kept it in plain text in the
    /// settings database; such a key is moved into the secret store on first read.
    /// </summary>
    private async Task<string?> GetAccountKeyAsync(CancellationToken ct)
    {
        var key = _secrets.GetSecret(AccountKeySecret);
        if (!string.IsNullOrEmpty(key)) return key;

        if (PhoenixBackend.IsBeta) return null;   // the plain-text copy only ever existed for live
        var legacy = await _settings.GetAsync<string>(SetupKeys.PhoenixApiKey, ct);
        if (string.IsNullOrEmpty(legacy)) return null;

        _secrets.SetSecret(AccountKeySecret, legacy);
        await _settings.DeleteAsync(SetupKeys.PhoenixApiKey, ct);
        _log.LogInformation("Phoenix identity: moved the account API key from settings into the secret store.");
        return legacy;
    }

    // -- Account login -----------------------------------------------------------

    /// <summary>
    /// Signs in to the Phoenix account API. Phoenix usually answers with a 2FA
    /// challenge (TOTP or an emailed code); finish it with <see cref="VerifyTwoFactorAsync"/>.
    /// On success the device key Phoenix issues for this install is stored.
    /// </summary>
    public async Task<PhoenixLoginResult> LoginAsync(string username, string password, CancellationToken ct = default)
    {
        var url = ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.AccountLogin);
        return await SendLoginAsync(url, new Dictionary<string, string>
        {
            ["login"]    = username,
            ["password"] = password,
        }, ct);
    }

    /// <summary>Completes a login that returned <see cref="PhoenixLoginResult.RequiresTwoFactor"/>.</summary>
    public async Task<PhoenixLoginResult> VerifyTwoFactorAsync(string challengeToken, string code, CancellationToken ct = default)
    {
        var url = ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.AccountTwoFactor);
        return await SendLoginAsync(url, new Dictionary<string, string>
        {
            ["challenge"] = challengeToken,
            ["code"]      = code.Trim(),
        }, ct);
    }

    private async Task<PhoenixLoginResult> SendLoginAsync(string url, Dictionary<string, string> body, CancellationToken ct)
    {
        try
        {
            // The name the account's profile lists this install's own, revocable key under
            body["device"] = $"Trion Control Panel ({Environment.MachineName})";

            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
            await AddKeyAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);

            if (!resp.IsSuccessStatusCode)
            {
                var error = await TryReadMessageAsync(resp, ct);
                return PhoenixLoginResult.Fail(error ?? $"Phoenix API returned {(int)resp.StatusCode}.",
                                               unreachable: (int)resp.StatusCode >= 500);
            }

            var answer = await resp.Content.ReadFromJsonAsync<LoginResponse>(ct);
            // A second step first: {two_factor: app|email, challenge}
            if (answer is { TwoFactor.Length: > 0, Challenge.Length: > 0 })
                return PhoenixLoginResult.TwoFactor(answer.Challenge, answer.TwoFactor == "app" ? "totp" : "email");
            if (answer is null || string.IsNullOrEmpty(answer.Key) || answer.Account is null)
                return PhoenixLoginResult.Fail("Invalid response from the Phoenix API.");

            var tier = LocalTier(answer.Account.Tier);
            await SetAccountKeyAsync(answer.Key, tier, ct);
            if (!string.IsNullOrEmpty(answer.Account.Username))
                await _settings.SetAsync(SetupKeys.PhoenixAccountUsername, answer.Account.Username, ct);

            return PhoenixLoginResult.Ok(answer.Account.Username ?? "", tier);
        }
        catch (HttpRequestException)
        {
            return PhoenixLoginResult.Fail("Cannot reach the Trion/Phoenix server. Check your internet connection.", unreachable: true);
        }
        catch (TaskCanceledException)
        {
            return PhoenixLoginResult.Fail("Request timed out.", unreachable: true);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Unexpected error during Phoenix login.");
            return PhoenixLoginResult.Fail("Authentication service unavailable.");
        }
    }

    private static async Task<string?> TryReadMessageAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorResponse>(ct);
            return string.IsNullOrWhiteSpace(err?.Message) ? null : err.Message;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when a real Phoenix account (not a guest key) is linked.</summary>
    public async Task<bool> HasAccountKeyAsync(CancellationToken ct = default) =>
        !string.IsNullOrEmpty(await GetAccountKeyAsync(ct));

    /// <summary>
    /// Phoenix username of the linked account, or null. Kept when Phoenix revokes the
    /// key, so that account can still sign in (which issues a new key).
    /// </summary>
    public Task<string?> GetLinkedUsernameAsync(CancellationToken ct = default) =>
        _settings.GetAsync<string>(SetupKeys.PhoenixAccountUsername, ct);

    /// <summary>
    /// True when Trion itself is signed in to with Phoenix (chosen in Setup). The linked
    /// account is then the owner and cannot be unlinked.
    /// </summary>
    public async Task<bool> IsSignInAccountAsync(CancellationToken ct = default) =>
        await _settings.GetAsync<string>(SetupKeys.AccountType, ct) == "phoenix_api";

    /// <summary>
    /// Unlinks the Phoenix account on purpose: its key and name are forgotten, so it can
    /// no longer sign in to Trion. Falls back to a guest key.
    /// </summary>
    public async Task UnlinkAsync(CancellationToken ct = default)
    {
        _secrets.DeleteSecret(AccountKeySecret);
        await _settings.DeleteAsync(SetupKeys.PhoenixApiKey, ct);
        await _settings.DeleteAsync(TierKey, ct);
        await _settings.DeleteAsync(SetupKeys.PhoenixAccountUsername, ct);
        _log.LogInformation("Phoenix identity: the Phoenix account was unlinked.");
        await AcquireGuestKeyAsync(ct);
        AccountChanged?.Invoke();
    }

    /// <summary>
    /// Forgets the linked account's key -- used when Phoenix reports it revoked
    /// (the device was signed out from the website). Falls back to a guest key.
    /// </summary>
    public async Task ClearAccountKeyAsync(CancellationToken ct = default)
    {
        _secrets.DeleteSecret(AccountKeySecret);
        await _settings.DeleteAsync(SetupKeys.PhoenixApiKey, ct);
        await _settings.DeleteAsync(TierKey, ct);
        _log.LogWarning("Phoenix identity: the account key was revoked; this install is signed out.");
        await AcquireGuestKeyAsync(ct);
        AccountChanged?.Invoke();
    }

    /// <summary>Stable, random per-install id (no personal data). Created on first use.</summary>
    public async Task<string> GetInstallUuidAsync(CancellationToken ct = default)
    {
        var uuid = await _settings.GetAsync<string>(SetupKeys.InstallUuid, ct);
        if (string.IsNullOrWhiteSpace(uuid))
        {
            uuid = Guid.NewGuid().ToString();
            await _settings.SetAsync(SetupKeys.InstallUuid, uuid, ct);
        }
        return uuid;
    }

    /// <summary>True once either a real account key or an in-memory guest key is available.</summary>
    public async Task<bool> HasIdentityAsync(CancellationToken ct = default) =>
        await GetActiveKeyAsync(ct) is not null;

    /// <summary>
    /// Phoenix's tier as Trion and its modules name it: Phoenix calls a signed-in account without a supporter
    /// tier "account", Trion (the SDK, modules' tier checks) "free".
    /// </summary>
    public static string LocalTier(string? phoenixTier) => phoenixTier switch
    {
        null or "" or "account" => "free",
        _ => phoenixTier,
    };

    private sealed record GuestKeyResponse(
        [property: JsonPropertyName("key")] string Key);

    private sealed record LoginResponse(
        [property: JsonPropertyName("key")]        string?          Key,
        [property: JsonPropertyName("account")]    PhoenixAccountInfo? Account,
        [property: JsonPropertyName("two_factor")] string?          TwoFactor,
        [property: JsonPropertyName("challenge")]  string?          Challenge);

    private sealed record ErrorResponse(
        [property: JsonPropertyName("message")] string? Message);
}

/// <summary>Outcome of a Phoenix account login or 2FA step. <see cref="Unreachable"/>: Phoenix
/// could not be asked at all (offline, timeout, server error), as opposed to saying no.</summary>
public sealed record PhoenixLoginResult(
    bool    Success,
    bool    RequiresTwoFactor,
    string? ChallengeToken,
    string? TwoFactorType,
    string? Username,
    string? Tier,
    string? Error,
    bool    Unreachable = false)
{
    public static PhoenixLoginResult Ok(string username, string tier) =>
        new(true, false, null, null, username, tier, null);

    /// <param name="type">"totp" (authenticator app) or "email" (code sent by mail).</param>
    public static PhoenixLoginResult TwoFactor(string challengeToken, string type) =>
        new(false, true, challengeToken, type, null, null, null);

    public static PhoenixLoginResult Fail(string error, bool unreachable = false) =>
        new(false, false, null, null, null, null, error, unreachable);
}

/// <summary>GET /api/v1/me, also in the sign-in answer: who the key belongs to. Tier as Phoenix names it.</summary>
public sealed record PhoenixAccountInfo(
    [property: JsonPropertyName("kind")]         string? Kind,
    [property: JsonPropertyName("username")]     string? Username,
    [property: JsonPropertyName("tier")]         string? Tier,
    [property: JsonPropertyName("tier_name")]    string? TierName,
    [property: JsonPropertyName("tier_until")]   string? TierUntil,
    [property: JsonPropertyName("points")]       int?    Points,
    [property: JsonPropertyName("points_daily")] int?    PointsDaily,
    [property: JsonPropertyName("tester")]       bool    Tester);
