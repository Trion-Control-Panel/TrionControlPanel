using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Plugins.Sdk.Network;

namespace Trion.Core.Services.Network;

/// <summary>
/// Local and public IPv4 discovery -- ported from Trion.Desktop's NetworkService
/// so the Web database editor can point a realm at this machine.
/// </summary>
public sealed class NetworkInfoService : INetworkInfo
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly PhoenixIdentityService _identity;

    public NetworkInfoService(PhoenixIdentityService identity) => _identity = identity;

    public IReadOnlyList<string> GetLocalIpv4Addresses()
    {
        // The machine's addresses on the network are the ones on adapters with a default
        // gateway. That keeps a Hyper-V external switch ("vEthernet", where the host's real
        // address lives) and a VM's own network card, and drops internal switches (Docker,
        // WSL, Hyper-V's Default Switch) and disconnected VPN adapters, which have none. No
        // adapter with a gateway (an isolated LAN): every address that is not link-local.
        var routed = new List<string>();
        var others = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback
                                             or NetworkInterfaceType.Tunnel
                                             or NetworkInterfaceType.Ppp)
                    continue;

                var props      = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

                foreach (var ip in props.UnicastAddresses)
                {
                    if (ip.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (ip.Address.GetAddressBytes() is [169, 254, ..]) continue;   // link-local (no DHCP answer)
                    (hasGateway ? routed : others).Add(ip.Address.ToString());
                }
            }
        }
        catch
        {
            // Interface enumeration can fail in restricted containers -- report none.
        }

        return routed.Count > 0 ? routed : others;
    }

    public async Task<string?> GetPublicIpv4Async(CancellationToken ct = default)
    {
        // Primary: Phoenix (returns JSON { "ip": "..." })
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.Ip));
            await _identity.AddKeyAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            // Phoenix reports the address the request came from: over IPv6 that is not an IPv4 one
            if (doc.RootElement.TryGetProperty("ip", out var prop) && IsIpv4(prop.GetString()))
                return prop.GetString();
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* fall through to ipify */ }

        // Fallback: ipify (returns plain text; api.ipify.org answers over IPv4 only)
        try
        {
            var ip = (await _http.GetStringAsync(ExternalLinks.PublicIpFallback, ct)).Trim();
            return IsIpv4(ip) ? ip : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static bool IsIpv4(string? value) =>
        IPAddress.TryParse(value, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;
}
