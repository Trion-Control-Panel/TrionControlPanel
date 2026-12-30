using Microsoft.Extensions.Options;
using Trion.Core.Abstractions.Settings;
using Trion.Plugins.Sdk.Ddns;

namespace Trion.Core.Services.Ddns;

/// <summary>
/// DDNS settings edited in the UI (the Trion.Web counterpart of Trion.Desktop's DDNS
/// page). Once saved, they override the <see cref="DdnsOptions"/> bound from
/// appsettings.json / TRION_DDNS_* environment variables. Non-secret fields live in
/// <see cref="ISettingsRepository"/>, credentials in <see cref="ISecretStore"/>.
/// <see cref="DdnsUpdater"/> and <see cref="DdnsPollingWorker"/> re-read on every cycle.
/// </summary>
public sealed class DdnsSettingsStore : IDdnsConfiguration
{
    private const string SettingsKey    = "ddns:settings";
    private const string PasswordSecret = "ddns_password";
    private const string TokenSecret    = "ddns_token";
    private const string ApiTokenSecret = "ddns_api_token";

    private readonly IOptions<DdnsOptions> _fallback;
    private readonly ISettingsRepository   _settings;
    private readonly ISecretStore          _secrets;

    public DdnsSettingsStore(IOptions<DdnsOptions> fallback, ISettingsRepository settings, ISecretStore secrets)
    {
        _fallback = fallback;
        _settings = settings;
        _secrets  = secrets;
    }

    /// <summary>The options the updater should use right now, and whether polling is enabled.</summary>
    public async Task<(DdnsOptions Options, bool Enabled)> GetEffectiveAsync(CancellationToken ct = default)
    {
        var stored = await _settings.GetAsync<Stored>(SettingsKey, ct);
        if (stored is null)
        {
            var f = _fallback.Value;
            return (f, f.Provider != DdnsProvider.None);
        }

        return (new DdnsOptions
        {
            Provider     = (DdnsProvider)stored.Provider,
            Hostname     = stored.Hostname,
            PollInterval = TimeSpan.FromMinutes(Math.Max(1, stored.IntervalMinutes)),
            Username     = stored.Username,
            Password     = _secrets.GetSecret(PasswordSecret) ?? "",
            Token        = _secrets.GetSecret(TokenSecret) ?? "",
            ApiToken     = _secrets.GetSecret(ApiTokenSecret) ?? "",
            ZoneId       = stored.ZoneId,
            RecordId     = stored.RecordId,
        }, stored.Enabled && stored.Provider != DdnsProviderKind.None);
    }

    public async Task<DdnsSettingsView> GetAsync(CancellationToken ct = default)
    {
        var stored = await _settings.GetAsync<Stored>(SettingsKey, ct);
        var (o, enabled) = await GetEffectiveAsync(ct);

        var view = new DdnsSettings(
            Provider:        (DdnsProviderKind)o.Provider,
            Hostname:        o.Hostname,
            IntervalMinutes: (int)Math.Max(1, o.PollInterval.TotalMinutes),
            Enabled:         stored?.Enabled ?? enabled,
            Username:        o.Username,
            ZoneId:          o.ZoneId,
            RecordId:        o.RecordId);

        return new DdnsSettingsView(view,
            HasPassword:         o.Password.Length > 0,
            HasToken:            o.Token.Length > 0,
            HasApiToken:         o.ApiToken.Length > 0,
            IsFromConfiguration: stored is null);
    }

    public async Task SaveAsync(DdnsSettings value, CancellationToken ct = default)
    {
        await _settings.SetAsync(SettingsKey, new Stored(
            value.Provider, value.Hostname.Trim(), Math.Clamp(value.IntervalMinutes, 1, 24 * 60),
            value.Enabled, value.Username.Trim(), value.ZoneId.Trim(), value.RecordId.Trim()), ct);

        if (value.Password is not null) _secrets.SetSecret(PasswordSecret, value.Password);
        if (value.Token    is not null) _secrets.SetSecret(TokenSecret,    value.Token);
        if (value.ApiToken is not null) _secrets.SetSecret(ApiTokenSecret, value.ApiToken);
    }

    private sealed record Stored(
        DdnsProviderKind Provider,
        string           Hostname,
        int              IntervalMinutes,
        bool             Enabled,
        string           Username,
        string           ZoneId,
        string           RecordId);
}
