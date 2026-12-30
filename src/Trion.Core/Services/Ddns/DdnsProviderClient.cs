using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Trion.Core.Services.Ddns;

/// <summary>
/// Sends one IPv4 address to one DDNS provider. Three families: the dyndns2 protocol (a GET to /nic/update with
/// hostname= and myip= and a username and password: No-IP, Dyn, Dynu, Hurricane Electric, deSEC, OVH, STRATO,
/// ChangeIP, ALL-INKL, selfHOST, spdyn, Infomaniak, IPv64, and any other service), update links with a token
/// (DuckDNS, FreeDNS, dynv6, YDNS, Freemyip, Namecheap, Enom) and DNS APIs that change the A record (Cloudflare,
/// Porkbun, DigitalOcean, GoDaddy, Hetzner, Gandi, IONOS). The result's message names the provider's own answer.
/// </summary>
public sealed class DdnsProviderClient
{
    private const string Agent = "TrionControlPanel/2.0";

    private readonly HttpClient _http;

    /// <summary>IONOS gives an update link per host name once: kept here (the updater stores it too).</summary>
    public Func<string, Task<string?>>?        LoadIonosUrl { get; set; }
    public Func<string, string, Task>?         SaveIonosUrl { get; set; }

    public DdnsProviderClient(HttpClient http) => _http = http;

    /// <returns>(true, null) when the provider took the address (or already had it), else (false, why).</returns>
    public Task<(bool Ok, string? Error)> UpdateAsync(DdnsOptions o, string ip, CancellationToken ct) => o.Provider switch
    {
        DdnsProvider.NoIp              => Dyndns2Async("No-IP", "https://dynupdate.no-ip.com/nic/update", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.Dyn               => Dyndns2Async("Dyn", "https://members.dyndns.org/v3/update", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.Dynu              => Dyndns2Async("Dynu", "https://api.dynu.com/nic/update", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.HurricaneElectric => Dyndns2Async("Hurricane Electric", "https://dyn.dns.he.net/nic/update", o.Hostname, o.Password, o.Hostname, ip, ct),
        DdnsProvider.DeSec             => Dyndns2Async("deSEC", "https://update.dedyn.io/nic/update", o.Hostname, o.Token, o.Hostname, ip, ct),
        DdnsProvider.Ovh               => Dyndns2Async("OVHcloud", "https://www.ovh.com/nic/update?system=dyndns", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.Strato            => Dyndns2Async("STRATO", "https://dyndns.strato.com/nic/update", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.ChangeIp          => Dyndns2Async("ChangeIP", "https://nic.changeip.com/nic/update", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.AllInkl           => Dyndns2Async("ALL-INKL", "https://dyndns.kasserver.com/", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.Selfhost          => Dyndns2Async("selfHOST", "https://carol.selfhost.de/nic/update", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.Spdyn             => Dyndns2Async("spdyn", "https://update.spdyn.de/nic/update", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.Infomaniak        => Dyndns2Async("Infomaniak", "https://infomaniak.com/nic/update", o.Username, o.Password, o.Hostname, ip, ct),
        DdnsProvider.Ipv64             => Dyndns2Async("IPv64", "https://ipv64.net/nic/update", "none", o.Token, o.Hostname, ip, ct),
        DdnsProvider.Ydns              => Dyndns2Async("YDNS", "https://ydns.io/api/v1/update/", o.Username, o.Password, o.Hostname, ip, ct, hostParam: "host", ipParam: "ip"),
        DdnsProvider.CustomDyndns2     => CustomAsync(o, ip, ct),
        DdnsProvider.DuckDns           => DuckDnsAsync(o, ip, ct),
        DdnsProvider.FreeDns           => FreeDnsAsync(o, ip, ct),
        DdnsProvider.Dynv6             => Dynv6Async(o, ip, ct),
        DdnsProvider.Freemyip          => FreemyipAsync(o, ip, ct),
        DdnsProvider.Namecheap         => NamecheapAsync(o, ip, ct),
        DdnsProvider.Enom              => EnomAsync(o, ip, ct),
        DdnsProvider.Cloudflare        => CloudflareAsync(o, ip, ct),
        DdnsProvider.Porkbun           => PorkbunAsync(o, ip, ct),
        DdnsProvider.DigitalOcean      => DigitalOceanAsync(o, ip, ct),
        DdnsProvider.GoDaddy           => GoDaddyAsync(o, ip, ct),
        DdnsProvider.Hetzner           => HetznerAsync(o, ip, ct),
        DdnsProvider.Gandi             => GandiAsync(o, ip, ct),
        DdnsProvider.Ionos             => IonosAsync(o, ip, ct),
        _                              => Task.FromResult<(bool, string?)>((false, "No provider chosen.")),
    };

    // -- dyndns2 -----------------------------------------------------------------------------

    private async Task<(bool, string?)> Dyndns2Async(string name, string url, string user, string password, string host, string ip,
                                                     CancellationToken ct, string hostParam = "hostname", string ipParam = "myip")
    {
        var uri = $"{url}{(url.Contains('?') ? '&' : '?')}{hostParam}={E(host)}&{ipParam}={E(ip)}";
        using var req = Request(HttpMethod.Get, uri);
        req.Headers.Authorization = Basic(user, password);
        using var resp = await _http.SendAsync(req, ct);
        var body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
        if (resp.StatusCode == HttpStatusCode.Unauthorized) return (false, $"{name}: wrong username or password (badauth).");
        return Dyndns2Answer(name, body, resp);
    }

    /// <summary>A dyndns2 service's answer: good / nochg are success; the rest named.</summary>
    public static (bool, string?) Dyndns2Answer(string name, string body, HttpResponseMessage? resp = null)
    {
        var code = body.Split([' ', '\n', '\r'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() ?? "";
        return code switch
        {
            "good" or "nochg"              => (true, null),
            "badauth"                      => (false, $"{name}: wrong username or password (badauth)."),
            "nohost"                       => (false, $"{name}: this host name is not in the account (nohost)."),
            "notfqdn"                      => (false, $"{name}: the host name is not a full name such as wow.example.com (notfqdn)."),
            "abuse"                        => (false, $"{name}: the host name is blocked for too many updates (abuse); unblock it on the provider's site."),
            "badagent"                     => (false, $"{name}: refused Trion's update client (badagent)."),
            "!donator"                     => (false, $"{name}: this needs a paid account (!donator)."),
            "numhost"                      => (false, $"{name}: too many host names in one update (numhost)."),
            "911" or "dnserr"              => (false, $"{name}: a problem on the provider's side ({code}); Trion tries again later."),
            _ when resp is { IsSuccessStatusCode: false } => (false, $"{name}: HTTP {(int)resp.StatusCode} {Short(body)}"),
            _                              => (false, $"{name}: {Short(body)}"),
        };
    }

    private Task<(bool, string?)> CustomAsync(DdnsOptions o, string ip, CancellationToken ct) =>
        Uri.TryCreate(o.ZoneId.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
            ? Dyndns2Async(u.Host, u.ToString(), o.Username, o.Password, o.Hostname, ip, ct)
            : Task.FromResult<(bool, string?)>((false, "The update address must be an https address."));

    // -- Update links with a token -------------------------------------------------------------

    private async Task<(bool, string?)> DuckDnsAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        // The subdomain alone: ".duckdns.org" is dropped if the full name was given
        var domain = o.Hostname.Replace(".duckdns.org", "", StringComparison.OrdinalIgnoreCase);
        var body   = await GetAsync($"https://www.duckdns.org/update?domains={E(domain)}&token={E(o.Token)}&ip={E(ip)}", ct);
        return body.Equals("OK", StringComparison.OrdinalIgnoreCase) ? (true, null) : (false, $"DuckDNS: {Short(body)} (check the subdomain and token)");
    }

    private async Task<(bool, string?)> FreeDnsAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        var body = await GetAsync($"https://sync.afraid.org/u/{E(o.Token)}/?ip={E(ip)}", ct);
        return body.Contains("Updated", StringComparison.OrdinalIgnoreCase) || body.Contains("No IP change", StringComparison.OrdinalIgnoreCase)
            ? (true, null) : (false, $"FreeDNS: {Short(body)}");
    }

    private async Task<(bool, string?)> Dynv6Async(DdnsOptions o, string ip, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(Request(HttpMethod.Get,
            $"https://dynv6.com/api/update?hostname={E(o.Hostname)}&token={E(o.Token)}&ipv4={E(ip)}"), ct);
        var body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
        return resp.IsSuccessStatusCode ? (true, null) : (false, $"dynv6: HTTP {(int)resp.StatusCode} {Short(body)}");
    }

    private async Task<(bool, string?)> FreemyipAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        var body = await GetAsync($"https://freemyip.com/update?token={E(o.Token)}&domain={E(o.Hostname)}&myip={E(ip)}", ct);
        return body.StartsWith("OK", StringComparison.OrdinalIgnoreCase) ? (true, null) : (false, $"Freemyip: {Short(body)}");
    }

    private async Task<(bool, string?)> NamecheapAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        var (domain, host) = Split(o);
        var body = await GetAsync("https://dynamicdns.park-your-domain.com/update" +
                                  $"?host={E(host)}&domain={E(domain)}&password={E(o.Password)}&ip={E(ip)}", ct);
        if (body.Contains("<ErrCount>0</ErrCount>", StringComparison.OrdinalIgnoreCase)) return (true, null);
        var error = Between(body, "<Err1>", "</Err1>");
        return (false, $"Namecheap: {error ?? Short(body)}");
    }

    private async Task<(bool, string?)> EnomAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        var (domain, host) = Split(o);
        var body = await GetAsync("https://dynamic.name-services.com/interface.asp?command=SetDnsHost" +
                                  $"&HostName={E(host)}&Zone={E(domain)}&DomainPassword={E(o.Password)}&Address={E(ip)}", ct);
        return body.Contains("ErrCount=0", StringComparison.OrdinalIgnoreCase) ? (true, null) : (false, $"Enom: {Short(body)}");
    }

    // -- DNS APIs ------------------------------------------------------------------------------

    private async Task<(bool, string?)> CloudflareAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        const string api = "https://api.cloudflare.com/client/v4";
        var zone = E(o.ZoneId.Trim());
        var id   = o.RecordId.Trim();
        if (id.Length == 0)
        {
            var list = await JsonAsync(HttpMethod.Get, $"{api}/zones/{zone}/dns_records?type=A&name={E(o.Hostname)}", null, Bearer(o.ApiToken), ct);
            if (list.Error is not null) return (false, $"Cloudflare: {list.Error}");
            id = list.Json?["result"]?.AsArray().FirstOrDefault()?["id"]?.GetValue<string>() ?? "";
        }
        var record = new JsonObject { ["type"] = "A", ["name"] = o.Hostname, ["content"] = ip, ["ttl"] = 60 };
        var r = id.Length == 0
            ? await JsonAsync(HttpMethod.Post, $"{api}/zones/{zone}/dns_records", record, Bearer(o.ApiToken), ct)
            : await JsonAsync(HttpMethod.Patch, $"{api}/zones/{zone}/dns_records/{E(id)}", new JsonObject { ["content"] = ip }, Bearer(o.ApiToken), ct);
        if (r.Error is not null) return (false, $"Cloudflare: {r.Error}");
        return r.Json?["success"]?.GetValue<bool>() == true ? (true, null) : (false, $"Cloudflare: {Short(r.Json?["errors"]?.ToJsonString() ?? "")}");
    }

    private async Task<(bool, string?)> PorkbunAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        const string api = "https://api.porkbun.com/api/json/v3/dns";
        var (domain, host) = Split(o);
        var sub  = host == "@" ? "" : host;
        JsonObject Keys() => new() { ["apikey"] = o.ApiToken, ["secretapikey"] = o.Token };

        var found = await JsonAsync(HttpMethod.Post, $"{api}/retrieveByNameType/{E(domain)}/A/{E(sub)}", Keys(), null, ct);
        if (found.Error is not null) return (false, $"Porkbun: {found.Error}");
        var records = found.Json?["records"]?.AsArray() ?? [];
        if (records.Any(r => r?["content"]?.GetValue<string>() == ip)) return (true, null);

        var body = Keys();
        body["content"] = ip;
        body["ttl"]     = "600";
        var r = records.Count == 0
            ? await JsonAsync(HttpMethod.Post, $"{api}/create/{E(domain)}", Add(body, ("name", sub), ("type", "A")), null, ct)
            : await JsonAsync(HttpMethod.Post, $"{api}/editByNameType/{E(domain)}/A/{E(sub)}", body, null, ct);
        if (r.Error is not null) return (false, $"Porkbun: {r.Error}");
        return r.Json?["status"]?.GetValue<string>() == "SUCCESS" ? (true, null) : (false, $"Porkbun: {r.Json?["message"]}");
    }

    private async Task<(bool, string?)> DigitalOceanAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        var (domain, host) = Split(o);
        var api  = $"https://api.digitalocean.com/v2/domains/{E(domain)}/records";
        var fqdn = host == "@" ? domain : $"{host}.{domain}";
        var list = await JsonAsync(HttpMethod.Get, $"{api}?type=A&name={E(fqdn)}", null, Bearer(o.ApiToken), ct);
        if (list.Error is not null) return (false, $"DigitalOcean: {list.Error}");
        var record = list.Json?["domain_records"]?.AsArray().FirstOrDefault();
        if (record?["data"]?.GetValue<string>() == ip) return (true, null);
        var r = record is null
            ? await JsonAsync(HttpMethod.Post, api, new JsonObject { ["type"] = "A", ["name"] = host, ["data"] = ip, ["ttl"] = 300 }, Bearer(o.ApiToken), ct)
            : await JsonAsync(HttpMethod.Put, $"{api}/{record["id"]}", new JsonObject { ["data"] = ip }, Bearer(o.ApiToken), ct);
        return r.Error is null ? (true, null) : (false, $"DigitalOcean: {r.Error}");
    }

    private async Task<(bool, string?)> GoDaddyAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        var (domain, host) = Split(o);
        var auth = new AuthenticationHeaderValue("sso-key", $"{o.ApiToken}:{o.Token}");
        var r = await JsonAsync(HttpMethod.Put, $"https://api.godaddy.com/v1/domains/{E(domain)}/records/A/{E(host)}",
                                new JsonArray(new JsonObject { ["data"] = ip, ["ttl"] = 600 }), auth, ct);
        return r.Error is null ? (true, null) : (false, $"GoDaddy: {r.Error}");
    }

    private async Task<(bool, string?)> HetznerAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        // Hetzner's DNS in its Console (the Cloud API): an RRSet per name and type
        var (domain, host) = Split(o);
        var api = $"https://api.hetzner.cloud/v1/zones/{E(domain)}/rrsets";
        var set = await JsonAsync(HttpMethod.Post, $"{api}/{E(host)}/A/actions/set_records",
                                  new JsonObject { ["records"] = new JsonArray(new JsonObject { ["value"] = ip }) }, Bearer(o.ApiToken), ct);
        if (set.Status != HttpStatusCode.NotFound)
            return set.Error is null ? (true, null) : (false, $"Hetzner: {set.Error}");
        var create = await JsonAsync(HttpMethod.Post, api, new JsonObject
        {
            ["name"] = host, ["type"] = "A", ["ttl"] = 60, ["records"] = new JsonArray(new JsonObject { ["value"] = ip }),
        }, Bearer(o.ApiToken), ct);
        return create.Error is null ? (true, null) : (false, $"Hetzner: {create.Error}");
    }

    private async Task<(bool, string?)> GandiAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        var (domain, host) = Split(o);
        var r = await JsonAsync(HttpMethod.Put, $"https://api.gandi.net/v5/livedns/domains/{E(domain)}/records/{E(host)}/A",
                                new JsonObject { ["rrset_values"] = new JsonArray(ip), ["rrset_ttl"] = 300 }, Bearer(o.ApiToken), ct);
        return r.Error is null ? (true, null) : (false, $"Gandi: {r.Error}");
    }

    private async Task<(bool, string?)> IonosAsync(DdnsOptions o, string ip, CancellationToken ct)
    {
        // IONOS hands out an update link for the host names once; calling it sets them to the caller's address
        var url = LoadIonosUrl is null ? null : await LoadIonosUrl(o.Hostname);
        if (url is null)
        {
            var auth = new Dictionary<string, string> { ["X-API-Key"] = o.ApiToken };
            var r = await JsonAsync(HttpMethod.Post, "https://api.hosting.ionos.com/dns/v1/dyndns",
                                    new JsonObject { ["domains"] = new JsonArray(o.Hostname), ["description"] = "Trion Control Panel" }, null, ct, auth);
            if (r.Error is not null) return (false, $"IONOS: {r.Error}");
            url = r.Json?["updateUrl"]?.GetValue<string>();
            if (url is null) return (false, "IONOS: no update link in its answer.");
            if (SaveIonosUrl is not null) await SaveIonosUrl(o.Hostname, url);
        }
        using var resp = await _http.SendAsync(Request(HttpMethod.Get, url), ct);
        if (resp.IsSuccessStatusCode) return (true, null);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound && SaveIonosUrl is not null)
            await SaveIonosUrl(o.Hostname, "");   // a stale link: a new one next time
        return (false, $"IONOS: HTTP {(int)resp.StatusCode}");
    }

    // -- Helpers -------------------------------------------------------------------------------

    /// <summary>The domain (ZoneId) and the host's name in it ("@" for the domain itself).</summary>
    public static (string Domain, string Host) Split(DdnsOptions o)
    {
        var domain = o.ZoneId.Trim().TrimEnd('.').ToLowerInvariant();
        var full   = o.Hostname.Trim().TrimEnd('.').ToLowerInvariant();
        if (full.Length == 0 || full == domain || full == "@") return (domain, "@");
        return full.EndsWith("." + domain, StringComparison.Ordinal) ? (domain, full[..^(domain.Length + 1)]) : (domain, full);
    }

    private async Task<string> GetAsync(string uri, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(Request(HttpMethod.Get, uri), ct);
        return (await resp.Content.ReadAsStringAsync(ct)).Trim();
    }

    private async Task<(JsonNode? Json, string? Error, HttpStatusCode Status)> JsonAsync(
        HttpMethod method, string uri, JsonNode? body, AuthenticationHeaderValue? auth, CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var req = Request(method, uri);
        if (auth is not null) req.Headers.Authorization = auth;
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) req.Headers.TryAddWithoutValidation(k, v);
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        JsonNode? json = null;
        try { if (text.Length > 0) json = JsonNode.Parse(text); } catch (JsonException) { }
        if (resp.IsSuccessStatusCode) return (json, null, resp.StatusCode);
        var message = resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? $"the key was refused (HTTP {(int)resp.StatusCode}): check it and its rights"
            : $"HTTP {(int)resp.StatusCode} {Short(json?["message"]?.ToString() ?? json?["errors"]?.ToJsonString() ?? text)}";
        return (json, message, resp.StatusCode);
    }

    private static HttpRequestMessage Request(HttpMethod method, string uri)
    {
        var req = new HttpRequestMessage(method, uri);
        req.Headers.UserAgent.ParseAdd(Agent);
        return req;
    }

    private static JsonObject Add(JsonObject o, params (string Key, string Value)[] values)
    {
        foreach (var (k, v) in values) o[k] = v;
        return o;
    }

    private static AuthenticationHeaderValue Basic(string user, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

    private static AuthenticationHeaderValue Bearer(string token) => new("Bearer", token);

    private static string? Between(string text, string start, string end)
    {
        var a = text.IndexOf(start, StringComparison.OrdinalIgnoreCase);
        if (a < 0) return null;
        a += start.Length;
        var b = text.IndexOf(end, a, StringComparison.OrdinalIgnoreCase);
        return b < 0 ? null : text[a..b];
    }

    private static string Short(string text)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= 200 ? text : text[..199] + "…";
    }

    private static string E(string value) => Uri.EscapeDataString(value);
}
