namespace Trion.Plugins.Sdk.Network;

/// <summary>Addresses of the machine the host runs on -- e.g. to point a realm at it.</summary>
public interface INetworkInfo
{
    /// <summary>Active, non-virtual, non-loopback IPv4 addresses of the host machine.</summary>
    IReadOnlyList<string> GetLocalIpv4Addresses();

    /// <summary>The host's public IPv4 address, or null when it cannot be determined.</summary>
    Task<string?> GetPublicIpv4Async(CancellationToken ct = default);
}
