using System.Diagnostics;
using System.Net;

namespace Trion.Core.Services.Repack;

/// <summary>
/// Windows: the firewall rule that lets a repack's login and world port in, one rule per repack, named after it.
/// Windows asks nobody about a server a service started, so without a rule other machines cannot connect.
/// Trion needs administrator rights for it (as the TrionWeb service it has them; a portable copy started by a
/// user does not, and is told so). Linux: nothing is changed here, the Firewall module opens ports there.
/// </summary>
public static class GameServerFirewall
{
    /// <summary>The port every WoW client signs in on.</summary>
    public const int LoginPort = 3724;

    // The private IPv4 ranges, and whatever network the machine itself is on
    private const string PrivateNetworks = "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,LocalSubnet";

    public static string RuleName(string slug) =>
        $"Trion game servers ({string.Concat(slug.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))})";

    /// <summary>
    /// Replaces the repack's rule: <paramref name="ports"/> allowed in over TCP, from private networks only when
    /// <paramref name="address"/> (the one players connect to) is private; no ports removes the rule.
    /// </summary>
    public static async Task<(bool Ok, string Message)> ApplyAsync(
        string slug, IReadOnlyList<int> ports, IPAddress address, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            return (true, ports.Count == 0 ? "" : $"Open port {string.Join(" and ", ports)} in this machine's firewall yourself (the Firewall module does it).");

        var name = RuleName(slug);
        try
        {
            // No rule of that name is netsh's exit code 1: nothing to remove
            await NetshAsync(ct, "advfirewall", "firewall", "delete", "rule", $"name={name}");
            if (ports.Count == 0) return (true, "");

            var list = string.Join(",", ports.Where(p => p is >= 1 and <= 65535).Distinct());
            var from = IsPrivate(address) ? PrivateNetworks : "any";
            var code = await NetshAsync(ct, "advfirewall", "firewall", "add", "rule", $"name={name}",
                "dir=in", "action=allow", "protocol=TCP", $"localport={list}", $"remoteip={from}");
            return code == 0
                ? (true, $"The Windows firewall lets port {list.Replace(",", " and ")} in" + (from == "any" ? "." : " from local networks."))
                : (false, $"The Windows firewall could not be changed (Trion needs administrator rights for it): allow TCP port {list.Replace(",", " and ")} yourself.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"The Windows firewall could not be changed: {ex.Message}");
        }
    }

    /// <summary>10.x, 172.16-31.x, 192.168.x and link-local 169.254.x.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                                 || (b[0] == 169 && b[1] == 254) || b[0] == 127);
    }

    private static async Task<int> NetshAsync(CancellationToken ct, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("netsh did not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        await Task.WhenAll(output, errors);
        return process.ExitCode;
    }
}
