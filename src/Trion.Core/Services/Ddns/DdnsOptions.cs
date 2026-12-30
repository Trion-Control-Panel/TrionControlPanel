namespace Trion.Core.Services.Ddns;

/// <summary>The same names and numbers as the SDK's DdnsProviderKind (stored settings use the numbers).</summary>
public enum DdnsProvider
{
    None, NoIp, DuckDns, Cloudflare,
    Dyn, Dynu, FreeDns, Namecheap, HurricaneElectric, DeSec, Ovh, Strato, Ipv64, ChangeIp, AllInkl, Selfhost, Spdyn,
    Infomaniak, Dynv6, Ydns, Freemyip, Enom, Porkbun, DigitalOcean, GoDaddy, Hetzner, Gandi, Ionos, CustomDyndns2,
}

/// <summary>
/// One provider's settings. What Username, Password, Token, ApiToken, ZoneId and RecordId hold depends on the
/// provider: the SDK's <c>DdnsProviders.All</c> names them (ZoneId is the domain for the registrar APIs, the update
/// address for a custom dyndns2 service).
/// </summary>
public sealed class DdnsOptions
{
    public DdnsProvider Provider     { get; set; } = DdnsProvider.None;
    public string       Hostname     { get; set; } = string.Empty;
    public TimeSpan     PollInterval { get; set; } = TimeSpan.FromMinutes(15);

    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string Token    { get; set; } = string.Empty;
    public string ApiToken { get; set; } = string.Empty;
    public string ZoneId   { get; set; } = string.Empty;
    public string RecordId { get; set; } = string.Empty;
}
