using System.Collections.Concurrent;
using Trion.Plugins.Sdk.Localization;

namespace Trion.Plugins.Sdk.Ddns;

/// <summary>
/// The DDNS services Trion updates (see <see cref="DdnsProviders.All"/> for each one's fields). The numbers are
/// stored with the settings: new services are added at the end, never renumbered.
/// </summary>
public enum DdnsProviderKind
{
    None, NoIp, DuckDns, Cloudflare,
    Dyn, Dynu, FreeDns, Namecheap, HurricaneElectric, DeSec, Ovh, Strato, Ipv64, ChangeIp, AllInkl, Selfhost, Spdyn,
    Infomaniak, Dynv6, Ydns, Freemyip, Enom, Porkbun, DigitalOcean, GoDaddy, Hetzner, Gandi, Ionos, CustomDyndns2,
}

/// <summary>
/// DDNS settings. The secret fields (<see cref="Password"/>, <see cref="Token"/>, <see cref="ApiToken"/>) are never
/// returned by <see cref="IDdnsConfiguration.GetAsync"/>; pass null to keep the stored value. What each field means
/// depends on the provider: <see cref="DdnsProviders"/> names them.
/// </summary>
/// <param name="Hostname">The full host name to keep pointed at this machine (DuckDNS: the subdomain alone is fine).</param>
/// <param name="ZoneId">Cloudflare: the zone ID. Porkbun, DigitalOcean, GoDaddy, Hetzner, Gandi, Namecheap, Enom: the
/// domain (example.com). Custom: the update address.</param>
/// <param name="Enabled">False pauses the background updater ("stop timer").</param>
public sealed record DdnsSettings(
    DdnsProviderKind Provider,
    string           Hostname,
    int              IntervalMinutes,
    bool             Enabled,
    string           Username,
    string           ZoneId,
    string           RecordId,
    string?          Password = null,
    string?          Token    = null,
    string?          ApiToken = null);

/// <param name="IsFromConfiguration">
/// True while nothing has been saved through Trion yet, so the values shown come from
/// appsettings.json / TRION_DDNS_* environment variables.
/// </param>
public sealed record DdnsSettingsView(
    DdnsSettings Settings,
    bool         HasPassword,
    bool         HasToken,
    bool         HasApiToken,
    bool         IsFromConfiguration);

/// <summary>
/// Read and change the DDNS provider settings. Saved settings take effect on the
/// background updater's next cycle -- no restart needed -- and override
/// appsettings.json / environment configuration. Secrets go to the host's secret store.
/// </summary>
public interface IDdnsConfiguration
{
    Task<DdnsSettingsView> GetAsync(CancellationToken ct = default);
    Task SaveAsync(DdnsSettings settings, CancellationToken ct = default);
}

/// <summary>A field of <see cref="DdnsSettings"/> besides the host name. Password, Token and ApiToken are kept as secrets.</summary>
public enum DdnsField { Username, Password, Token, ApiToken, ZoneId, RecordId }

/// <param name="Label">What the provider calls it.</param>
/// <param name="Optional">The update works without it.</param>
public sealed record DdnsFieldInfo(DdnsField Field, string Label, string? Help = null, bool Optional = false)
{
    public bool IsSecret => Field is DdnsField.Password or DdnsField.Token or DdnsField.ApiToken;
}

/// <param name="HostnameHelp">What to type as the host name, with an example.</param>
/// <param name="Website">Where the account, its key or its update password is found.</param>
/// <param name="Note">Anything else the user must know (a key's rights, a limit), or null.</param>
public sealed record DdnsProviderInfo(
    DdnsProviderKind             Kind,
    string                       Name,
    string                       Website,
    string                       HostnameHelp,
    IReadOnlyList<DdnsFieldInfo> Fields,
    string?                      Note = null);

/// <summary>
/// Every DDNS service Trion updates, with the fields each needs. SDK 2.6. The labels and help texts are in Trion's
/// language (SDK 2.8): written in English here, translated in the SDK's <c>Localization/</c> files.
/// </summary>
public static class DdnsProviders
{
    private static DdnsFieldInfo User(string label = "Username", string? help = null) => new(DdnsField.Username, label, help);
    private static DdnsFieldInfo Pass(string label = "Password", string? help = null) => new(DdnsField.Password, label, help);
    private static DdnsFieldInfo Token(string label, string? help = null)             => new(DdnsField.Token, label, help);
    private static DdnsFieldInfo Key(string label, string? help = null)               => new(DdnsField.ApiToken, label, help);
    private static DdnsFieldInfo Domain(string help = "The domain the host name is in, e.g. example.com") => new(DdnsField.ZoneId, "Domain", help);

    private const string FullName = "The full host name, e.g. wow.example.com (or example.com itself)";

    private static readonly ConcurrentDictionary<string, IReadOnlyList<DdnsProviderInfo>> ByLanguage = new();

    /// <summary>The services with their texts in the language of the person looking at the page.</summary>
    public static IReadOnlyList<DdnsProviderInfo> All => ByLanguage.GetOrAdd(SdkText.Language, Translate);

    // The catalog in one language: every name, label, help text and note looked up; a text without a translation
    // (a product's name, a term the service itself uses) stays as written
    private static IReadOnlyList<DdnsProviderInfo> Translate(string language)
    {
        if (language == "en") return English;
        return English.Select(p => p with
        {
            Name         = SdkText.In(language, p.Name),
            HostnameHelp = SdkText.In(language, p.HostnameHelp),
            Note         = p.Note is null ? null : SdkText.In(language, p.Note),
            Fields       = p.Fields.Select(f => f with
            {
                Label = SdkText.In(language, f.Label),
                Help  = f.Help is null ? null : SdkText.In(language, f.Help),
            }).ToList(),
        }).ToList();
    }

    private static readonly IReadOnlyList<DdnsProviderInfo> English =
    [
        // -- Free host names -------------------------------------------------------------------
        new(DdnsProviderKind.DuckDns, "DuckDNS", "https://www.duckdns.org", "Your subdomain, e.g. myrealm (for myrealm.duckdns.org)",
            [Token("Token", "Shown at the top of duckdns.org once you are signed in")]),
        new(DdnsProviderKind.NoIp, "No-IP", "https://www.noip.com", "e.g. myrealm.ddns.net",
            [User("Username or DDNS key username"), Pass("Password or DDNS key password")],
            "Free host names must be confirmed every 30 days on noip.com."),
        new(DdnsProviderKind.Dynu, "Dynu", "https://www.dynu.com", "e.g. myrealm.freeddns.org",
            [User(), Pass("Password", "Your account password, or the IP update password set under Control Panel, My Account")]),
        new(DdnsProviderKind.FreeDns, "FreeDNS (afraid.org)", "https://freedns.afraid.org", "e.g. myrealm.mooo.com (shown for reference; the token picks the host)",
            [Token("Update token", "Dynamic DNS page, the random part of the host's update link: sync.afraid.org/u/<token>/")]),
        new(DdnsProviderKind.Dynv6, "dynv6", "https://dynv6.com", "e.g. myrealm.dynv6.net",
            [Token("HTTP token", "Your account's token, under Keys")]),
        new(DdnsProviderKind.DeSec, "deSEC (dedyn.io)", "https://desec.io", "e.g. myrealm.dedyn.io",
            [Token("Token", "A token of your deSEC account (Token Management)")]),
        new(DdnsProviderKind.Ipv64, "IPv64", "https://ipv64.net", "e.g. myrealm.any64.de",
            [Token("DomainUpdateHash", "Shown on ipv64.net under Dynamic DNS")]),
        new(DdnsProviderKind.Ydns, "YDNS", "https://ydns.io", "e.g. myrealm.ydns.eu",
            [User("API username", "Under Preferences, API"), Pass("API secret")]),
        new(DdnsProviderKind.Freemyip, "Freemyip", "https://freemyip.com", "e.g. myrealm.freemyip.com",
            [Token("Token", "The token in the update link freemyip shows for the domain")]),
        new(DdnsProviderKind.Spdyn, "Securepoint DynDNS (spdyn)", "https://www.spdyn.de", "e.g. myrealm.spdns.de",
            [User("Username", "Your account name, or the host name with an update token"), Pass("Password or update token")]),
        new(DdnsProviderKind.ChangeIp, "ChangeIP", "https://www.changeip.com", "e.g. myrealm.dynamic-dns.net",
            [User(), Pass()]),
        new(DdnsProviderKind.Selfhost, "selfHOST", "https://www.selfhost.de", "e.g. myrealm.selfhost.eu",
            [User("DynDNS username", "The DynDNS account's own username (not your customer number)"), Pass("DynDNS password")]),

        // -- Dynamic DNS of a registrar or DNS host --------------------------------------------
        new(DdnsProviderKind.Cloudflare, "Cloudflare", "https://dash.cloudflare.com/profile/api-tokens", FullName,
            [Key("API token", "A token with Zone, DNS, Edit for the zone"),
             new(DdnsField.ZoneId, "Zone ID", "On the domain's Overview page, right column"),
             new(DdnsField.RecordId, "DNS record ID", "Empty: Trion finds the A record by its name (and creates it if missing)", Optional: true)]),
        new(DdnsProviderKind.Namecheap, "Namecheap", "https://www.namecheap.com", FullName,
            [Domain(), Pass("Dynamic DNS password", "Domain List, Manage, Advanced DNS: Dynamic DNS (switch it on there)")],
            "Add an A + Dynamic DNS record for the host in Advanced DNS first."),
        new(DdnsProviderKind.Porkbun, "Porkbun", "https://porkbun.com/account/api", FullName,
            [Domain(), Key("API key"), Token("Secret API key")],
            "Switch API access on for the domain (Domain Management, Details)."),
        new(DdnsProviderKind.DigitalOcean, "DigitalOcean", "https://cloud.digitalocean.com/account/api/tokens", FullName,
            [Domain(), Key("API token", "A personal access token with write access to domains")]),
        new(DdnsProviderKind.GoDaddy, "GoDaddy", "https://developer.godaddy.com/keys", FullName,
            [Domain(), Key("API key", "A Production key"), Token("API secret")],
            "GoDaddy only answers its DNS API for accounts with 10 or more domains (or a Discount Domain Club plan)."),
        new(DdnsProviderKind.Hetzner, "Hetzner (DNS in Hetzner Console)", "https://console.hetzner.com", FullName,
            [Domain(), Key("API token", "A Read & Write token of the project the zone is in")]),
        new(DdnsProviderKind.Gandi, "Gandi LiveDNS", "https://admin.gandi.net/organizations/account/pat", FullName,
            [Domain(), Key("Personal access token", "With the right to manage the domain's technical configuration")]),
        new(DdnsProviderKind.Ionos, "IONOS", "https://developer.hosting.ionos.com/keys", FullName,
            [Key("API key", "prefix.secret, as IONOS shows it once")]),
        new(DdnsProviderKind.HurricaneElectric, "Hurricane Electric (dns.he.net)", "https://dns.he.net", FullName,
            [Pass("DDNS key", "Edit the host's A record in dns.he.net, tick Enable entry for dynamic dns, then generate its key")]),
        new(DdnsProviderKind.Dyn, "Dyn (DynDNS)", "https://account.dyn.com", "e.g. myrealm.dyndns.org",
            [User(), Pass("Updater client key", "Account, Updater client key (not your password)")]),
        new(DdnsProviderKind.Ovh, "OVHcloud DynHost", "https://www.ovh.com/manager", FullName,
            [User("DynHost login", "Domain, DynHost, Manage access: a login of its own"), Pass("DynHost password")]),
        new(DdnsProviderKind.Strato, "STRATO", "https://www.strato.de", FullName,
            [User("Domain", "Your domain, e.g. example.com"), Pass("DynDNS password", "Domain settings, DynDNS (switch it on there)")]),
        new(DdnsProviderKind.AllInkl, "ALL-INKL.COM", "https://kas.all-inkl.com", FullName,
            [User("DDNS username", "KAS, Tools, DDNS settings"), Pass("DDNS password")]),
        new(DdnsProviderKind.Infomaniak, "Infomaniak", "https://manager.infomaniak.com", FullName,
            [User("Dynamic DNS username", "Domain, DNS zone, Dynamic DNS"), Pass("Dynamic DNS password")]),
        new(DdnsProviderKind.Enom, "Enom", "https://www.enom.com", FullName,
            [Domain(), Pass("Domain password", "The domain's access password at Enom")]),

        // -- Anything else ---------------------------------------------------------------------
        new(DdnsProviderKind.CustomDyndns2, "Another service (dyndns2 protocol)", "", FullName,
            [new(DdnsField.ZoneId, "Update address", "The service's update address, e.g. https://dyndns.example.net/nic/update"),
             User(), Pass()],
            "Most routers' \"DynDNS\" services speak this protocol: a GET with hostname= and myip=, and a username and password."),
    ];

    public static DdnsProviderInfo? Find(DdnsProviderKind kind) => All.FirstOrDefault(p => p.Kind == kind);
}
