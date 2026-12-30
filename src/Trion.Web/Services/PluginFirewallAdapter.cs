using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Trion.Core.Agent;
using Trion.Plugins.Sdk.Network;

namespace Trion.Web.Services;

/// <summary>
/// The Firewall module's <see cref="IFirewall"/>: firewalld or ufw through Trion Agent (as root;
/// see Trion.Agent's FirewallHandler). Knows which ports keep the server reachable (SSH, the
/// ports Trion listens on), so switching the firewall on opens them first and the module can
/// warn before one is closed. Linux only.
/// </summary>
public sealed partial class PluginFirewallAdapter(IAgentClient agent, IServer server) : IFirewall
{
    public bool IsSupported => OperatingSystem.IsLinux();

    public IReadOnlyList<int> AccessPorts => [.. SshPorts.Concat(TrionPorts).Distinct().Order()];

    public IReadOnlyList<int> SshPorts => [.. ReadSshPorts().Distinct().Order()];

    public IReadOnlyList<int> TrionPorts => [.. ReadTrionPorts().Distinct().Order()];

    public async Task<FirewallState> GetStateAsync(CancellationToken ct = default) =>
        ToState((await SendAsync(new FirewallCommand("status"), ct)).Status);

    public Task InstallAsync(string backend, CancellationToken ct = default) =>
        SendAsync(new FirewallCommand("install", Backend: backend, KeepOpen: [.. AccessPorts]), ct);

    public Task EnableAsync(CancellationToken ct = default) =>
        SendAsync(new FirewallCommand("enable", KeepOpen: [.. AccessPorts]), ct);

    public Task DisableAsync(CancellationToken ct = default) =>
        SendAsync(new FirewallCommand("disable"), ct);

    public Task RestartAsync(CancellationToken ct = default) =>
        SendAsync(new FirewallCommand("restart"), ct);

    public async Task OpenAsync(string ports, FirewallProtocol protocol, string? source = null, string? comment = null, CancellationToken ct = default)
    {
        // The agent takes one protocol at a time; "both" is a rule for each
        string[] protocols = protocol switch { FirewallProtocol.Tcp => ["tcp"], FirewallProtocol.Udp => ["udp"], _ => ["tcp", "udp"] };
        foreach (var p in protocols)
            await SendAsync(new FirewallCommand("open", Ports: ports.Trim(), Protocol: p,
                Source: string.IsNullOrWhiteSpace(source) ? null : source.Trim(),
                Comment: string.IsNullOrWhiteSpace(comment) ? null : comment.Trim()), ct);
    }

    public Task CloseAsync(FirewallRule rule, CancellationToken ct = default) =>
        SendAsync(new FirewallCommand("close", Rule: rule.Text), ct);

    public async Task UpdateAsync(FirewallRule rule, string ports, FirewallProtocol protocol, string? source = null, string? comment = null, CancellationToken ct = default)
    {
        if (rule.Ports is null) throw new InvalidOperationException("Only port rules can be changed. Close this one and open a new one instead.");
        ports   = ports.Trim();
        source  = string.IsNullOrWhiteSpace(source)  ? null : source.Trim();
        comment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim();
        var proto = protocol switch { FirewallProtocol.Tcp => "tcp", FirewallProtocol.Udp => "udp", _ => null };

        if (ports == rule.Ports && proto == rule.Protocol && source == rule.Source)
        {
            if (comment == rule.Comment) return;
            // Same port, protocol and source: ufw keeps one rule for it, so a new comment means replacing it
            await CloseAsync(rule, ct);
            await OpenAsync(ports, protocol, source, comment, ct);
            return;
        }
        // The new rule first, so the port is never shut in between
        await OpenAsync(ports, protocol, source, comment, ct);
        await CloseAsync(rule, ct);
    }

    private async Task<FirewallResponse> SendAsync(FirewallCommand cmd, CancellationToken ct)
    {
        if (!IsSupported) throw new InvalidOperationException("Trion manages the firewall on Linux only.");
        var r = await agent.RunFirewallCommandAsync(cmd, ct)
                ?? throw new InvalidOperationException("Trion Agent is not running or not reachable.");
        if (!r.Success) throw new InvalidOperationException(string.IsNullOrWhiteSpace(r.Output) ? "The firewall refused the change." : r.Output);
        return r;
    }

    private FirewallState ToState(FirewallStatus? s)
    {
        if (s is null) return new FirewallState(null, false, null, null, []);
        var access = AccessPorts;
        var rules = s.Rules.Select(r =>
        {
            var rule = new FirewallRule(r.Text, r.Action, r.Ports, r.Protocol, r.Source, r.Service, r.Comment, false);
            var keeps = r.Service is "ssh" or "OpenSSH" || access.Any(p => rule.Opens(p, "tcp"));
            return rule with { KeepsAccess = keeps };
        }).ToList();
        return new FirewallState(s.Backend, s.Active, s.Zone, s.DefaultIncoming, rules, s.Other);
    }

    // -- Ports that keep the server reachable ---------------------------------------------

    private IEnumerable<int> ReadTrionPorts()
    {
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        foreach (var a in addresses)
        {
            // "http://0.0.0.0:57001", "http://[::]:57001", "http://+:80"
            var m = AddressPort().Match(a);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var port)) yield return port;
        }
    }

    /// <summary>sshd's ports from its configuration; 22 when it sets none. Nothing when sshd is not installed.</summary>
    private static IEnumerable<int> ReadSshPorts()
    {
        if (!File.Exists("/usr/sbin/sshd") && !File.Exists("/usr/bin/sshd")) return [];
        var files = new List<string> { "/etc/ssh/sshd_config" };
        try
        {
            if (Directory.Exists("/etc/ssh/sshd_config.d")) files.AddRange(Directory.GetFiles("/etc/ssh/sshd_config.d", "*.conf"));
        }
        catch (UnauthorizedAccessException) { }

        var ports = new List<int>();
        foreach (var f in files)
        {
            try
            {
                foreach (Match m in SshdPort().Matches(File.ReadAllText(f)))
                    if (int.TryParse(m.Groups[1].Value, out var p) && p is > 0 and <= 65535) ports.Add(p);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return ports.Count > 0 ? ports : [22];
    }

    // -- Listening ports (/proc/net) ---------------------------------------------------------

    public IReadOnlyList<ListeningPort> GetListeningPorts()
    {
        if (!OperatingSystem.IsLinux()) return [];
        var found = new List<ListeningPort>();
        // TCP sockets in LISTEN (0A); UDP sockets bound and unconnected (07), below the ephemeral range
        Read("/proc/net/tcp",  "tcp", "0A", false);
        Read("/proc/net/tcp6", "tcp", "0A", true);
        Read("/proc/net/udp",  "udp", "07", false);
        Read("/proc/net/udp6", "udp", "07", true);

        return [.. found
            .Where(p => p.Protocol == "tcp" || p.Port < 32768)
            .GroupBy(p => (p.Port, p.Protocol))
            .Select(g => g.OrderBy(p => p.Address is "0.0.0.0" or "::" ? 0 : 1).First())
            .OrderBy(p => p.Port).ThenBy(p => p.Protocol)];

        void Read(string path, string protocol, string state, bool v6)
        {
            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

            foreach (var line in lines.Skip(1))
            {
                var cols = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 4 || cols[3] != state) continue;
                var local = cols[1].Split(':');
                if (local.Length != 2 || !int.TryParse(local[1], NumberStyles.HexNumber, null, out var port)) continue;
                var ip = ParseProcAddress(local[0], v6);
                if (ip is null || IPAddress.IsLoopback(ip)) continue;
                found.Add(new ListeningPort(port, protocol, ip.ToString()));
            }
        }
    }

    /// <summary>/proc/net writes addresses as 32-bit words in host order (little-endian): "0100007F" is 127.0.0.1.</summary>
    internal static IPAddress? ParseProcAddress(string hex, bool v6)
    {
        if (hex.Length != (v6 ? 32 : 8)) return null;
        var bytes = new byte[hex.Length / 2];
        for (var word = 0; word < hex.Length / 8; word++)
            for (var b = 0; b < 4; b++)
            {
                if (!byte.TryParse(hex.AsSpan(word * 8 + (3 - b) * 2, 2), NumberStyles.HexNumber, null, out var value)) return null;
                bytes[word * 4 + b] = value;
            }
        var ip = new IPAddress(bytes);
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }

    [GeneratedRegex(@":(\d{1,5})/?$")]
    private static partial Regex AddressPort();

    [GeneratedRegex(@"(?im)^\s*Port\s+(\d{1,5})\s*$")]
    private static partial Regex SshdPort();
}
