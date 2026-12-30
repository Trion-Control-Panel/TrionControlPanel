using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Trion.Core.Abstractions.Services;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Logging;

namespace Trion.Core.Services.Ddns;

/// <summary>
/// Keeps the DDNS host name on this machine's public IPv4 address through <see cref="DdnsProviderClient"/>. While
/// the address, provider and host name are what was last sent, the provider is asked again only once a day: Dyn,
/// No-IP and others block host names that send the same address too often. "Update now" always sends.
/// </summary>
public sealed class DdnsUpdater : IDdnsUpdater
{
    private const string LastResultKey = "ddns:last_result";
    private const string LastSentKey   = "ddns:last_sent";
    private const string IonosKey      = "ddns:ionos_update_url";

    private static readonly TimeSpan Refresh = TimeSpan.FromDays(1);

    // Where the public address is asked, in order, until one answers with an IPv4 address
    private static readonly Uri[] IpServices =
    [
        new("https://api.ipify.org"),
        new("https://ipv4.icanhazip.com"),
        new("https://ifconfig.me/ip"),
        new("https://checkip.amazonaws.com"),
    ];

    private sealed record Sent(DdnsProvider Provider, string Hostname, string Ip, DateTimeOffset At);
    private sealed record IonosUrl(string Hostname, string Url);

    private readonly HttpClient          _http;
    private readonly DdnsSettingsStore   _options;
    private readonly ISettingsRepository _settings;
    private readonly DdnsProviderClient  _client;
    private readonly ILogger             _log;

    public DdnsUpdater(
        HttpClient            http,
        DdnsSettingsStore     options,
        ISettingsRepository   settings,
        TrionLogger           trionLogger)
    {
        _http     = http;
        _options  = options;
        _settings = settings;
        _log      = trionLogger.CreateLogger(nameof(DdnsUpdater));
        _client   = new DdnsProviderClient(http)
        {
            LoadIonosUrl = async host => await _settings.GetAsync<IonosUrl>(IonosKey) is { } u && u.Hostname == host && u.Url.Length > 0 ? u.Url : null,
            SaveIonosUrl = (host, url) => _settings.SetAsync(IonosKey, new IonosUrl(host, url)),
        };
    }

    public Task UpdateNowAsync(CancellationToken ct = default) => UpdateAsync(force: false, ct);

    /// <summary>Sends the address now, also when the provider has it already ("Update now").</summary>
    public Task ForceUpdateAsync(CancellationToken ct = default) => UpdateAsync(force: true, ct);

    private async Task UpdateAsync(bool force, CancellationToken ct)
    {
        // Re-read every call so settings saved in the UI apply without a restart.
        var (opts, _) = await _options.GetEffectiveAsync(ct);
        if (opts.Provider == DdnsProvider.None)
            return;

        DdnsUpdateResult result;
        try
        {
            var ip   = await GetPublicIpAsync(ct);
            var last = await _settings.GetAsync<Sent>(LastSentKey, ct);
            if (!force && last is not null && last.Provider == opts.Provider && last.Hostname == opts.Hostname && last.Ip == ip
                && DateTimeOffset.UtcNow - last.At < Refresh)
                return;   // nothing changed: the last result stands

            var (ok, error) = await _client.UpdateAsync(opts, ip, ct);
            result = ok
                ? new DdnsUpdateResult(true, ip, DateTimeOffset.UtcNow)
                : new DdnsUpdateResult(false, null, DateTimeOffset.UtcNow, error);
            if (ok) await _settings.SetAsync(LastSentKey, new Sent(opts.Provider, opts.Hostname, ip, DateTimeOffset.UtcNow), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogError(ex, "DDNS update failed.");
            result = new DdnsUpdateResult(false, null, DateTimeOffset.UtcNow, ex.Message);
        }

        await _settings.SetAsync(LastResultKey, result, ct);

        if (result.Success)
            _log.LogInformation("DDNS ({Provider}) updated {Host} to {Ip}.", opts.Provider, opts.Hostname, result.NewIp);
        else
            _log.LogWarning("DDNS update failed: {Error}", result.ErrorMessage);
    }

    public Task<DdnsUpdateResult?> GetLastResultAsync() =>
        _settings.GetAsync<DdnsUpdateResult>(LastResultKey);

    // -- Public IP detection ----------------------------------------------------

    private async Task<string> GetPublicIpAsync(CancellationToken ct)
    {
        foreach (var service in IpServices)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var text = (await _http.GetStringAsync(service, timeout.Token)).Trim();
                if (IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                    return ip.ToString();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _log.LogDebug("Public IP from {Service} failed: {Error}", service, ex.Message);
            }
        }
        throw new InvalidOperationException("Could not detect the public IP address (no IP service answered).");
    }
}
