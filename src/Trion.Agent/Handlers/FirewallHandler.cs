using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Trion.Core.Agent;
using Trion.Core.Logging;

namespace Trion.Agent.Handlers;

/// <summary>
/// Linux: the firewall (Firewall module). Works with firewalld or ufw, whichever the system
/// uses: an active one first, else an installed one, firewalld before ufw.
/// - firewalld: ports, services and rich rules of the default zone; changes are permanent and
///   then loaded (firewall-cmd --reload), or written with firewall-offline-cmd while it is off.
/// - ufw: the rules "ufw show added" lists (also while it is off); a rule is removed with
///   "ufw delete" and the same words.
///
/// Security: ports, protocols, addresses and comments are checked here (<see cref="Validate"/>)
/// and passed as single arguments, never through a shell; "close" removes only a rule that the
/// firewall lists right now, word for word. Before the firewall is switched on, the ports in
/// <see cref="FirewallCommand.KeepOpen"/> (SSH, Trion itself) are opened, so it cannot lock out
/// the people managing it.
/// </summary>
public sealed partial class FirewallHandler
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(1);
    private const string KeepComment = "Trion: keeps SSH and Trion reachable";

    private readonly InfraPackageHandler _packages;
    private readonly ILogger             _log;

    public FirewallHandler(InfraPackageHandler packages, TrionLogger trionLogger)
    {
        _packages = packages;
        _log      = trionLogger.CreateLogger(nameof(FirewallHandler));
    }

    public async Task<FirewallResponse> HandleAsync(FirewallCommand cmd, CancellationToken ct)
    {
        if (Validate(cmd, out var source) is { } error)
            return new FirewallResponse(false, error);

        try
        {
            var backend = await DetectAsync(ct);
            (bool Ok, string Output) r = cmd.Action switch
            {
                "status"  => (true, ""),
                "install" => await InstallAsync(cmd.Backend!, backend, cmd.KeepOpen ?? [], ct),
                "enable"  => backend is null ? (false, "No firewall is installed.") : await EnableAsync(backend.Value, cmd.KeepOpen ?? [], ct),
                "disable" => backend is null ? (false, "No firewall is installed.") : await DisableAsync(backend.Value, ct),
                "restart" => backend is null ? (false, "No firewall is installed.") : await RestartAsync(backend.Value, ct),
                "open"    => backend is null ? (false, "No firewall is installed.") : await OpenAsync(backend.Value, cmd.Ports!, cmd.Protocol!, source, cmd.Comment, ct),
                "close"   => backend is null ? (false, "No firewall is installed.") : await CloseAsync(backend.Value, cmd.Rule!, ct),
                _         => (false, "Unknown action."),
            };
            if (cmd.Action != "status")
                _log.LogInformation("Firewall {Action} {Ports}/{Protocol} {Source} {Rule}: {Result}",
                    cmd.Action, cmd.Ports, cmd.Protocol, source, cmd.Rule, r.Ok ? "ok" : r.Output);

            // Every answer carries the state after the change
            var status = await ReadStatusAsync(await DetectAsync(ct), ct);
            return new FirewallResponse(r.Ok, InfraPackageHandler.Tail(r.Output.Trim()), status);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TaskCanceledException)
        {
            _log.LogWarning(ex, "Firewall {Action} failed", cmd.Action);
            return new FirewallResponse(false, ex.Message);
        }
    }

    /// <summary>Checks a request. Returns why it is refused, or null; <paramref name="source"/> is the address in its normal form.</summary>
    public static string? Validate(FirewallCommand cmd, out string? source)
    {
        source = null;
        if (cmd.KeepOpen is { } keep && (keep.Length > 10 || keep.Any(p => p is < 1 or > 65535)))
            return "Bad port to keep open.";
        switch (cmd.Action)
        {
            case "status" or "enable" or "disable" or "restart":
                return null;
            case "install":
                return cmd.Backend is "firewalld" or "ufw" ? null : "Unknown firewall.";
            case "close":
                return cmd.Rule is { Length: > 0 and <= 400 } rule && !rule.Any(char.IsControl) ? null : "Bad rule.";
            case "open":
                break;
            default:
                return "Unknown action.";
        }

        if (ParsePorts(cmd.Ports) is null) return "Ports must be a number from 1 to 65535, or a range like 8000-8010.";
        if (cmd.Protocol is not ("tcp" or "udp")) return "Protocol must be tcp or udp.";
        if (cmd.Comment is { Length: > 0 } c && !CommentRegex().IsMatch(c)) return "The comment may only hold letters, digits, spaces and . , : ( ) - (up to 60).";
        if (string.IsNullOrWhiteSpace(cmd.Source)) return null;
        return NormalizeAddress(cmd.Source, out source) is { } bad ? $"The source must be {bad}." : null;
    }

    /// <summary>
    /// An address (192.168.1.20) or a network (192.168.1.0/24) in its normal form. Returns what it
    /// must be when it is neither ("an address (...) or a network (...)"), else null. Also Fail2banHandler's.
    /// </summary>
    public static string? NormalizeAddress(string value, out string? normal, bool allowNetwork = true)
    {
        normal = null;
        var what = allowNetwork ? "an address (192.168.1.20) or a network (192.168.1.0/24)" : "an address (192.168.1.20)";
        // Written out in full: .NET would also read "10" as 0.0.0.10
        var s = value.Trim();
        if (!s.Contains(':') && s.Split('/')[0].Count(ch => ch == '.') != 3)
            return what;
        if (s.Contains('/'))
        {
            if (!allowNetwork) return what;
            if (!IPNetwork.TryParse(s, out var net) || !IPAddress.TryParse(s.Split('/')[0], out var first) || !net.BaseAddress.Equals(first))
                return "an address (192.168.1.20) or a network written with its first address (192.168.1.0/24)";
            normal = net.ToString();
        }
        else if (IPAddress.TryParse(s, out var ip))
            normal = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
        else
            return what;
        return null;
    }

    /// <summary>"80" → (80, 80), "8000-8010" → (8000, 8010); null when not a valid port or range.</summary>
    public static (int From, int To)? ParsePorts(string? ports)
    {
        var m = PortsRegex().Match(ports ?? "");
        if (!m.Success) return null;
        var from = int.Parse(m.Groups[1].Value);
        var to   = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : from;
        return from is >= 1 and <= 65535 && to is >= 1 and <= 65535 && from <= to ? (from, to) : null;
    }

    // -- Which firewall ----------------------------------------------------------------

    private enum Backend { Firewalld, Ufw }

    private static string? FirewallCmd => Find("firewall-cmd");
    private static string? OfflineCmd  => Find("firewall-offline-cmd");
    private static string? UfwExe      => Find("ufw");

    private static string? Find(string name) =>
        new[] { "/usr/bin/", "/usr/sbin/", "/bin/", "/sbin/" }.Select(d => d + name).FirstOrDefault(File.Exists);

    private static async Task<Backend?> DetectAsync(CancellationToken ct)
    {
        var firewalld = FirewallCmd is not null;
        var ufw       = UfwExe is not null;
        if (firewalld && await FirewalldRunningAsync(ct)) return Backend.Firewalld;
        if (ufw && await UfwActiveAsync(ct))             return Backend.Ufw;
        return firewalld ? Backend.Firewalld : ufw ? Backend.Ufw : null;
    }

    private static async Task<bool> FirewalldRunningAsync(CancellationToken ct) =>
        FirewallCmd is { } exe && (await RunAsync([exe, "--state"], ct)).ExitCode == 0;

    private static async Task<bool> UfwActiveAsync(CancellationToken ct) =>
        UfwExe is { } exe && (await RunAsync([exe, "status"], ct)).Output.Contains("Status: active", StringComparison.Ordinal);

    private static Task<(int ExitCode, string Output)> RunAsync(string[] argv, CancellationToken ct) =>
        InfraPackageHandler.RunPrivilegedAsync(argv, null, StepTimeout, ct);

    // -- Status --------------------------------------------------------------------------

    private static async Task<FirewallStatus> ReadStatusAsync(Backend? backend, CancellationToken ct)
    {
        var status = backend switch
        {
            Backend.Firewalld => await FirewalldStatusAsync(ct),
            Backend.Ufw       => await UfwStatusAsync(ct),
            _                 => new FirewallStatus(null, false, null, null, []),
        };
        // While neither is on, something else may guard the server; installing or switching on
        // firewalld / ufw next to it would make two firewalls decide over the same traffic
        return status.Active ? status : status with { Other = await DetectOtherAsync(ct) };
    }

    /// <summary>A firewall Trion does not manage, in a few words; null when there is none.</summary>
    private static async Task<string?> DetectOtherAsync(CancellationToken ct)
    {
        if (Find("csf") is not null)
            return "CSF (ConfigServer Security & Firewall)";
        if (Find("shorewall") is not null && await IsActiveUnitAsync("shorewall", ct))
            return "Shorewall";
        if (await IsActiveUnitAsync("netfilter-persistent", ct) && File.Exists("/etc/iptables/rules.v4"))
            return "iptables rules saved by iptables-persistent (/etc/iptables/rules.v4)";
        if (Find("nft") is { } nft && BlockingNftTable((await RunAsync([nft, "list", "ruleset"], ct)).Output) is { } table)
            return $"nftables rules (table \"{table}\")";
        if (Find("iptables") is { } iptables && BlocksIncoming((await RunAsync([iptables, "-S", "INPUT"], ct)).Output))
            return "iptables rules (the INPUT chain)";
        return null;
    }

    private static async Task<bool> IsActiveUnitAsync(string unit, CancellationToken ct) =>
        (await RunAsync(["/usr/bin/systemctl", "is-active", unit], ct)).Output.Trim() == "active";

    /// <summary>
    /// The first nftables table that filters incoming traffic and drops or refuses some of it.
    /// Tables of firewalld, LXD/Incus, Docker and fail2ban, and the empty chains ufw leaves behind, do not count.
    /// </summary>
    public static string? BlockingNftTable(string ruleset)
    {
        foreach (Match t in NftTable().Matches(ruleset))
        {
            var name = t.Groups[2].Value;
            // fail2ban's own table (f2b-table) holds its bans, not a firewall of its own
            if (name is "firewalld" or "lxd" or "incus" or "docker" || name.StartsWith("libvirt", StringComparison.Ordinal)
                || name.StartsWith("f2b", StringComparison.Ordinal)) continue;
            var body = t.Groups[3].Value;
            if (body.Contains("hook input", StringComparison.Ordinal) && NftVerdict().IsMatch(body))
                return $"{t.Groups[1].Value} {name}";
        }
        return null;
    }

    /// <summary>"iptables -S INPUT": a DROP policy, or rules that drop or refuse (jumps into ufw's chains do not count).</summary>
    public static bool BlocksIncoming(string rules) =>
        rules.Split('\n').Any(l => l.Trim() == "-P INPUT DROP" || IptablesVerdict().IsMatch(l));

    private static async Task<FirewallStatus> FirewalldStatusAsync(CancellationToken ct)
    {
        var running = await FirewalldRunningAsync(ct);
        var (zone, ports, services, rich) = await FirewalldListsAsync(running, ct);
        var target = await FirewalldAsync(running, ["--permanent", $"--zone={zone}", "--get-target"], ["--zone=" + zone, "--get-target"], ct);

        var rules = new List<FirewallRuleInfo>();
        foreach (var p in ports)
        {
            var m = FirewalldPort().Match(p);
            rules.Add(m.Success
                ? new FirewallRuleInfo(p, "allow", m.Groups[1].Value, m.Groups[2].Value, null, null, null)
                : new FirewallRuleInfo(p, "allow", null, null, null, null, null));
        }
        rules.AddRange(services.Select(s => new FirewallRuleInfo(s, "allow", null, null, null, s, null)));
        foreach (var r in rich)
        {
            var m = RichPortRule().Match(r);
            rules.Add(m.Success
                ? new FirewallRuleInfo(r, RichAction(m.Groups[5].Value), m.Groups[3].Value, m.Groups[4].Value, m.Groups[2].Value, null, null)
                : new FirewallRuleInfo(r, RichAction(r.Split(' ').LastOrDefault() ?? ""), null, null, null, null, null));
        }

        var incoming = target.Output.Trim() switch
        {
            "ACCEPT" => "allow",
            "DROP"   => "deny",
            _        => "reject",   // "default", "%%REJECT%%", "REJECT"
        };
        return new FirewallStatus("firewalld", running, zone, incoming, [.. rules]);
    }

    private static string RichAction(string word) => word switch
    {
        "accept" => "allow",
        "drop"   => "deny",
        "reject" => "reject",
        _        => word,
    };

    /// <summary>The default zone with its ports, services and rich rules (live while running, else the saved configuration).</summary>
    private static async Task<(string Zone, string[] Ports, string[] Services, string[] Rich)> FirewalldListsAsync(bool running, CancellationToken ct)
    {
        var zone = (await FirewalldAsync(running, ["--get-default-zone"], ["--get-default-zone"], ct)).Output.Trim();
        if (!ZoneRegex().IsMatch(zone)) zone = "public";
        string[] Words(string s) => s.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ports    = Words((await FirewalldAsync(running, [$"--zone={zone}", "--list-ports"],    [$"--zone={zone}", "--list-ports"], ct)).Output);
        var services = Words((await FirewalldAsync(running, [$"--zone={zone}", "--list-services"], [$"--zone={zone}", "--list-services"], ct)).Output);
        var rich     = (await FirewalldAsync(running, [$"--zone={zone}", "--list-rich-rules"], [$"--zone={zone}", "--list-rich-rules"], ct)).Output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith("rule ", StringComparison.Ordinal)).ToArray();
        return (zone, ports, services, rich);
    }

    /// <summary>firewall-cmd with <paramref name="online"/> while firewalld runs, else firewall-offline-cmd with <paramref name="offline"/>.</summary>
    private static async Task<(int ExitCode, string Output)> FirewalldAsync(bool running, string[] online, string[] offline, CancellationToken ct)
    {
        if (running) return await RunAsync([FirewallCmd!, .. online], ct);
        return OfflineCmd is { } off ? await RunAsync([off, .. offline], ct) : (-1, "firewall-offline-cmd is missing.");
    }

    private static async Task<FirewallStatus> UfwStatusAsync(CancellationToken ct)
    {
        var active = await UfwActiveAsync(ct);
        var rules  = (await UfwRulesAsync(ct)).Select(ParseUfwRule).ToArray();

        // The policy for everything else: /etc/default/ufw (DEFAULT_INPUT_POLICY="DROP")
        var policy = "deny";
        try
        {
            var m = UfwPolicy().Match(await File.ReadAllTextAsync("/etc/default/ufw", ct));
            if (m.Success) policy = m.Groups[1].Value switch { "ACCEPT" => "allow", "REJECT" => "reject", _ => "deny" };
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new FirewallStatus("ufw", active, null, policy, rules);
    }

    /// <summary>The rules as ufw lists them, also while it is off: "ufw allow 22/tcp", ...</summary>
    private static async Task<List<string>> UfwRulesAsync(CancellationToken ct) =>
        [.. (await RunAsync([UfwExe!, "show", "added"], ct)).Output.Split('\n')
            .Select(l => l.Trim()).Where(l => l.StartsWith("ufw ", StringComparison.Ordinal))];

    /// <summary>Breaks a "ufw allow ..." line down where it is a port, a port from an address, or an app profile.</summary>
    public static FirewallRuleInfo ParseUfwRule(string line)
    {
        var body = line[4..];
        if (UfwPortRule().Match(body) is { Success: true } p)
            return new FirewallRuleInfo(line, p.Groups["a"].Value, p.Groups["p"].Value.Replace(':', '-'), Opt(p, "proto"), null, null, Opt(p, "c"));
        if (UfwFromRule().Match(body) is { Success: true } f)
            return new FirewallRuleInfo(line, f.Groups["a"].Value, f.Groups["p"].Value.Replace(':', '-'), Opt(f, "proto"), f.Groups["src"].Value, null, Opt(f, "c"));
        if (UfwAppRule().Match(body) is { Success: true } a)
            return new FirewallRuleInfo(line, a.Groups["a"].Value, null, null, null, Opt(a, "q") ?? Opt(a, "n"), Opt(a, "c"));

        var action = body.Split(' ').FirstOrDefault(w => w is "allow" or "deny" or "reject" or "limit") ?? "allow";
        var comment = UfwComment().Match(body) is { Success: true } c ? c.Groups[1].Value : null;
        return new FirewallRuleInfo(line, action, null, null, null, null, comment);

        static string? Opt(Match m, string g) => m.Groups[g].Success && m.Groups[g].Value.Length > 0 ? m.Groups[g].Value : null;
    }

    /// <summary>"ufw route allow in on lxdbr0 comment 'x'" → ["route", "delete", "allow", "in", "on", "lxdbr0"].</summary>
    public static List<string> UfwDeleteArgs(string line)
    {
        var body = UfwComment().Replace(line[4..], "");
        var words = new List<string>();
        foreach (Match w in UfwWord().Matches(body))
            words.Add(w.Groups[1].Success ? w.Groups[1].Value : w.Value);
        if (words.Count > 0 && words[0] == "route") return ["route", "delete", .. words[1..]];
        return ["delete", .. words];
    }

    // -- Changes -------------------------------------------------------------------------

    private async Task<(bool, string)> InstallAsync(string wanted, Backend? current, int[] keepOpen, CancellationToken ct)
    {
        if (current == Backend.Ufw && wanted == "firewalld" && await UfwActiveAsync(ct))
            return (false, "ufw is switched on. Switch it off first: two firewalls at once block each other.");
        if (current == Backend.Firewalld && wanted == "ufw" && await FirewalldRunningAsync(ct))
            return (false, "firewalld is running. Switch it off first: two firewalls at once block each other.");

        var r = await _packages.HandleAsync(new PackageCommand("install", [new PackageSpec(wanted, null)]), ct);
        if (!r.Success) return (false, r.Output);

        // Debian and Ubuntu start firewalld right after installing it, which would block MySQL, the web
        // server and game servers at once. Installed means switched off: the ports that keep the server
        // reachable go into its saved rules, then it stops until someone switches it on.
        if (wanted == "firewalld" && await FirewalldRunningAsync(ct))
        {
            var (zone, _, _, _) = await FirewalldListsAsync(true, ct);
            foreach (var port in keepOpen)
                await RunAsync([FirewallCmd!, "--permanent", $"--zone={zone}", $"--add-port={port}/tcp"], ct);
            await RunAsync(["/usr/bin/systemctl", "disable", "--now", "firewalld"], ct);
        }
        // ufw takes rules while it is off, so the list shows them from the start
        if (wanted == "ufw" && UfwExe is { } ufw)
            foreach (var port in keepOpen)
                await RunAsync([ufw, "allow", $"{port}/tcp", "comment", KeepComment], ct);
        return (true, $"{wanted} installed. It is switched off until you switch it on.");
    }

    private static async Task<(bool, string)> EnableAsync(Backend backend, int[] keepOpen, CancellationToken ct)
    {
        if (backend == Backend.Firewalld)
        {
            if (UfwExe is not null && await UfwActiveAsync(ct))
                return (false, "ufw is switched on. Switch it off first: two firewalls at once block each other.");
            if (!await FirewalldRunningAsync(ct) && keepOpen.Length > 0)
            {
                // Written into the saved configuration before it starts, so it starts with them open
                var (zone, _, _, _) = await FirewalldListsAsync(false, ct);
                foreach (var port in keepOpen)
                    await FirewalldAsync(false, [], [$"--zone={zone}", $"--add-port={port}/tcp"], ct);
            }
            var r = await RunAsync(["/usr/bin/systemctl", "enable", "--now", "firewalld"], ct);
            return r.ExitCode == 0 && await FirewalldRunningAsync(ct) ? (true, "firewalld is on.") : (false, r.Output);
        }

        if (FirewallCmd is not null && await FirewalldRunningAsync(ct))
            return (false, "firewalld is running. Switch it off first: two firewalls at once block each other.");
        foreach (var port in keepOpen)
            await RunAsync([UfwExe!, "allow", $"{port}/tcp", "comment", KeepComment], ct);
        var u = await RunAsync([UfwExe!, "--force", "enable"], ct);
        return u.ExitCode == 0 ? (true, "ufw is on.") : (false, u.Output);
    }

    private static async Task<(bool, string)> DisableAsync(Backend backend, CancellationToken ct)
    {
        var r = backend == Backend.Firewalld
            ? await RunAsync(["/usr/bin/systemctl", "disable", "--now", "firewalld"], ct)
            : await RunAsync([UfwExe!, "disable"], ct);
        return r.ExitCode == 0 ? (true, backend == Backend.Firewalld ? "firewalld is off." : "ufw is off.") : (false, r.Output);
    }

    /// <summary>Restarts the running firewall: firewalld's service, or ufw's reload. It loads its saved rules again.</summary>
    private static async Task<(bool, string)> RestartAsync(Backend backend, CancellationToken ct)
    {
        if (backend == Backend.Firewalld)
        {
            if (!await FirewalldRunningAsync(ct)) return (false, "firewalld is off. Switch it on instead.");
            var r = await RunAsync(["/usr/bin/systemctl", "restart", "firewalld"], ct);
            return r.ExitCode == 0 && await FirewalldRunningAsync(ct) ? (true, "firewalld restarted.") : (false, r.Output);
        }
        if (!await UfwActiveAsync(ct)) return (false, "ufw is off. Switch it on instead.");
        var u = await RunAsync([UfwExe!, "reload"], ct);
        return u.ExitCode == 0 ? (true, "ufw reloaded.") : (false, u.Output);
    }

    private static async Task<(bool, string)> OpenAsync(Backend backend, string ports, string protocol, string? source, string? comment, CancellationToken ct)
    {
        if (backend == Backend.Firewalld)
        {
            var running = await FirewalldRunningAsync(ct);
            var (zone, _, _, _) = await FirewalldListsAsync(running, ct);
            var add = source is null
                ? $"--add-port={ports}/{protocol}"
                : $"--add-rich-rule={RichRule(source, ports, protocol)}";
            var r = await FirewalldAsync(running, ["--permanent", $"--zone={zone}", add], [$"--zone={zone}", add], ct);
            if (r.ExitCode != 0) return (false, r.Output);
            if (running) await RunAsync([FirewallCmd!, "--reload"], ct);
            return (true, r.Output);
        }

        var ufwPorts = ports.Replace('-', ':');
        List<string> args = source is null
            ? ["allow", $"{ufwPorts}/{protocol}"]
            : ["allow", "from", source, "to", "any", "port", ufwPorts, "proto", protocol];
        if (!string.IsNullOrWhiteSpace(comment)) args.AddRange(["comment", comment.Trim()]);
        var u = await RunAsync([UfwExe!, .. args], ct);
        return u.ExitCode == 0 ? (true, u.Output) : (false, u.Output);
    }

    /// <summary>firewalld's rule for a port from one address or network.</summary>
    public static string RichRule(string source, string ports, string protocol) =>
        $"rule family=\"{(source.Contains(':') ? "ipv6" : "ipv4")}\" source address=\"{source}\" port port=\"{ports}\" protocol=\"{protocol}\" accept";

    private static async Task<(bool, string)> CloseAsync(Backend backend, string rule, CancellationToken ct)
    {
        if (backend == Backend.Firewalld)
        {
            var running = await FirewalldRunningAsync(ct);
            var (zone, ports, services, rich) = await FirewalldListsAsync(running, ct);
            var remove = ports.Contains(rule)    ? $"--remove-port={rule}"
                       : services.Contains(rule) ? $"--remove-service={rule}"
                       : rich.Contains(rule)     ? $"--remove-rich-rule={rule}"
                       : null;
            if (remove is null) return (false, "That rule is not in the firewall (any more).");
            var r = await FirewalldAsync(running, ["--permanent", $"--zone={zone}", remove], [$"--zone={zone}", remove], ct);
            if (r.ExitCode != 0) return (false, r.Output);
            if (running) await RunAsync([FirewallCmd!, "--reload"], ct);
            return (true, r.Output);
        }

        if (!(await UfwRulesAsync(ct)).Contains(rule)) return (false, "That rule is not in the firewall (any more).");
        var u = await RunAsync([UfwExe!, "--force", .. UfwDeleteArgs(rule)], ct);
        return u.ExitCode == 0 ? (true, u.Output) : (false, u.Output);
    }

    // -- Patterns ------------------------------------------------------------------------

    [GeneratedRegex(@"^(\d{1,5})(?:-(\d{1,5}))?$")]
    private static partial Regex PortsRegex();

    [GeneratedRegex(@"^[A-Za-z0-9 .,:()\-]{1,60}$")]
    private static partial Regex CommentRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,40}$")]
    private static partial Regex ZoneRegex();

    [GeneratedRegex(@"^(\d{1,5}(?:-\d{1,5})?)/(tcp|udp|sctp|dccp)$")]
    private static partial Regex FirewalldPort();

    [GeneratedRegex(@"^rule family=""(ipv4|ipv6)"" source address=""([^""]+)"" port port=""([\d\-]+)"" protocol=""(tcp|udp)"" (accept|reject|drop)$")]
    private static partial Regex RichPortRule();

    [GeneratedRegex(@"^(?<a>allow|deny|reject|limit)(?: in)? (?<p>\d{1,5}(?::\d{1,5})?)(?:/(?<proto>tcp|udp))?(?: comment '(?<c>[^']*)')?$")]
    private static partial Regex UfwPortRule();

    [GeneratedRegex(@"^(?<a>allow|deny|reject|limit)(?: in)? from (?<src>\S+) to any port (?<p>\d{1,5}(?::\d{1,5})?)(?: proto (?<proto>tcp|udp))?(?: comment '(?<c>[^']*)')?$")]
    private static partial Regex UfwFromRule();

    [GeneratedRegex(@"^(?<a>allow|deny|reject|limit)(?: in)? (?:'(?<q>[^']+)'|(?<n>[A-Za-z][\w\-]*))(?: comment '(?<c>[^']*)')?$")]
    private static partial Regex UfwAppRule();

    [GeneratedRegex(@" comment '([^']*)'$")]
    private static partial Regex UfwComment();

    [GeneratedRegex(@"'([^']*)'|\S+")]
    private static partial Regex UfwWord();

    [GeneratedRegex(@"(?m)^DEFAULT_INPUT_POLICY=""?(\w+)""?")]
    private static partial Regex UfwPolicy();

    // "table inet filter { ... }" up to the next table (nft prints one table per block)
    [GeneratedRegex(@"(?ms)^table (\w+) ([\w\-]+) \{(.*?)^\}")]
    private static partial Regex NftTable();

    // A verdict word on its own, not part of a chain name such as ufw-reject-input
    [GeneratedRegex(@"(?m)(^|\s)(drop|reject)(\s|;|$)")]
    private static partial Regex NftVerdict();

    [GeneratedRegex(@"^-A INPUT .*-j (DROP|REJECT)\b")]
    private static partial Regex IptablesVerdict();
}
