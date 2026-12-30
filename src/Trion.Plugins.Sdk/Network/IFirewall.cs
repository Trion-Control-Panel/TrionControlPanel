namespace Trion.Plugins.Sdk.Network;

public enum FirewallProtocol { Tcp, Udp, Both }

/// <summary>One rule as the firewall lists it.</summary>
/// <param name="Text">The firewall's own wording ("8000-8010/udp", "ssh", "ufw allow 22/tcp", a rich rule).</param>
/// <param name="Action">"allow", "deny", "reject" or "limit".</param>
/// <param name="Ports">"22" or "8000-8010"; null for a named service or a rule Trion does not break down.</param>
/// <param name="Protocol">"tcp", "udp", or null for both.</param>
/// <param name="Source">The address or network it is limited to; null for anywhere.</param>
/// <param name="Service">A named service (firewalld "ssh", ufw "OpenSSH").</param>
/// <param name="KeepsAccess">It opens SSH or the port Trion is reached on: closing it can lock everyone out.</param>
public sealed record FirewallRule(
    string  Text,
    string  Action,
    string? Ports,
    string? Protocol,
    string? Source,
    string? Service,
    string? Comment,
    bool    KeepsAccess)
{
    /// <summary>True when this rule lets <paramref name="port"/>/<paramref name="protocol"/> in from anywhere or somewhere.</summary>
    public bool Opens(int port, string protocol)
    {
        if (Action is not ("allow" or "limit") || Ports is null) return false;
        if (Protocol is not null && !string.Equals(Protocol, protocol, StringComparison.OrdinalIgnoreCase)) return false;
        var parts = Ports.Split('-');
        return int.TryParse(parts[0], out var from) && int.TryParse(parts[^1], out var to) && port >= from && port <= to;
    }
}

/// <param name="Backend">"firewalld", "ufw", or null when neither is installed.</param>
/// <param name="Active">Switched on: the rules are enforced.</param>
/// <param name="Zone">firewalld's default zone, where ports are opened.</param>
/// <param name="DefaultIncoming">What happens to everything else coming in: "deny", "reject" or "allow".</param>
/// <param name="Other">
/// A firewall Trion does not manage that guards the server while firewalld / ufw is off (CSF,
/// Shorewall, iptables-persistent, nftables or iptables rules), in a few words; null when none.
/// </param>
public sealed record FirewallState(
    string?                     Backend,
    bool                        Active,
    string?                     Zone,
    string?                     DefaultIncoming,
    IReadOnlyList<FirewallRule> Rules,
    string?                     Other = null);

/// <summary>A port a program on this server listens on, reachable from other machines.</summary>
/// <param name="Address">The local address it listens on ("0.0.0.0", "::", "192.168.1.20").</param>
public sealed record ListeningPort(int Port, string Protocol, string Address);

/// <summary>
/// The server's firewall (Linux: firewalld or ufw, through Trion Agent as root). Actions throw
/// <see cref="InvalidOperationException"/> with the firewall's message when they fail. SDK 2.6.
/// </summary>
public interface IFirewall
{
    /// <summary>False where Trion cannot manage a firewall (Windows, or no Trion Agent).</summary>
    bool IsSupported { get; }

    /// <summary>The ports that keep the server reachable: SSH and the ports Trion listens on.</summary>
    IReadOnlyList<int> AccessPorts { get; }

    /// <summary>sshd's ports (22 unless its configuration says otherwise); empty without sshd.</summary>
    IReadOnlyList<int> SshPorts => [];

    /// <summary>The ports Trion Control Panel itself listens on.</summary>
    IReadOnlyList<int> TrionPorts => [];

    Task<FirewallState> GetStateAsync(CancellationToken ct = default);

    /// <summary>Ports programs listen on (not only on loopback), read from the system.</summary>
    IReadOnlyList<ListeningPort> GetListeningPorts();

    /// <summary>Installs "firewalld" or "ufw" (not switched on, except Debian's firewalld, which then opens <see cref="AccessPorts"/>).</summary>
    Task InstallAsync(string backend, CancellationToken ct = default);

    /// <summary>Switches the firewall on, opening <see cref="AccessPorts"/> first.</summary>
    Task EnableAsync(CancellationToken ct = default);

    Task DisableAsync(CancellationToken ct = default);

    /// <summary>Restarts the running firewall (firewalld's service; ufw reloads), so it loads its saved rules again.</summary>
    Task RestartAsync(CancellationToken ct = default);

    /// <summary>Opens "80" or "8000-8010", from anywhere or only from <paramref name="source"/> (address or network).</summary>
    Task OpenAsync(string ports, FirewallProtocol protocol, string? source = null, string? comment = null, CancellationToken ct = default);

    /// <summary>Removes a rule <see cref="GetStateAsync"/> listed.</summary>
    Task CloseAsync(FirewallRule rule, CancellationToken ct = default);

    /// <summary>
    /// Changes a port rule <see cref="GetStateAsync"/> listed (<see cref="FirewallRule.Ports"/> set): the new
    /// rule is added before the old one is removed, so the port is never shut in between.
    /// </summary>
    Task UpdateAsync(FirewallRule rule, string ports, FirewallProtocol protocol, string? source = null, string? comment = null, CancellationToken ct = default);
}
