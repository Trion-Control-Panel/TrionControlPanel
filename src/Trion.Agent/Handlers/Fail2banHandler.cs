using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Trion.Agent.Json;
using Trion.Core.Agent;
using Trion.Core.Logging;

namespace Trion.Agent.Handlers;

/// <summary>
/// Linux: fail2ban (Fail2ban module). Reads its state with fail2ban-client (the configuration
/// with -d, also while it is stopped; the running jails with status), installs it from the
/// distribution, starts and stops its service, and bans or unbans addresses.
///
/// Trion's jails live in one file of its own, /etc/fail2ban/jail.d/trion.local, with two filters
/// (trion-signin: Trion's signin.log; trion-manual: bans made by hand). It is rendered here from
/// checked values, never from text it is sent, and read last by fail2ban, so jails set up by
/// hand in jail.local stay as they are unless Trion is told to change the same jail. Before a
/// new file takes effect the whole configuration is tested (fail2ban-client -t); a file that
/// fails is replaced by the one before.
/// </summary>
public sealed partial class Fail2banHandler
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(1);

    public const string JailFile      = "/etc/fail2ban/jail.d/trion.local";
    public const string SigninFilter  = "/etc/fail2ban/filter.d/trion-signin.conf";
    public const string ManualFilter  = "/etc/fail2ban/filter.d/trion-manual.conf";
    public const string ManualJail    = "trion-manual";
    private const string ConfigMarker = "# trion-config: ";

    /// <summary>
    /// The jails Trion switches on and off. "sshd-aggressive" is no jail of its own: it switches the
    /// sshd jail to the filter's aggressive mode (scanners and probes too); a second jail would count
    /// every wrong password twice, as each mode also holds the normal failures.
    /// </summary>
    public static readonly string[] Presets =
        ["sshd", "sshd-aggressive", "trion-signin", "mysqld-auth", "nginx-http-auth", "nginx-botsearch",
         "nginx-bad-request", "php-url-fopen", "recidive"];

    public const string SshAggressive = "sshd-aggressive";

    private static readonly string[] NginxJails = ["nginx-http-auth", "nginx-botsearch", "nginx-bad-request", "php-url-fopen"];

    /// <summary>Where MySQL / MariaDB write their error log (with the failed logins), by distribution.</summary>
    private static readonly string[] MySqlLogs =
        ["/var/log/mysql/error.log", "/var/log/mysqld.log", "/var/log/mysql/mysqld.log", "/var/log/mariadb/mariadb.log", "/var/log/mysql/mariadb.log"];

    // Local networks for TrustLocal, and the addresses fail2ban itself never bans
    private static readonly string[] LocalNetworks = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"];
    private static readonly string[] Loopback      = ["127.0.0.1/8", "::1"];

    private readonly InfraPackageHandler _packages;
    private readonly ILogger             _log;

    public Fail2banHandler(InfraPackageHandler packages, TrionLogger trionLogger)
    {
        _packages = packages;
        _log      = trionLogger.CreateLogger(nameof(Fail2banHandler));
    }

    public async Task<Fail2banResponse> HandleAsync(Fail2banCommand cmd, CancellationToken ct)
    {
        if (Validate(cmd, out var address) is { } error)
            return new Fail2banResponse(false, error);

        try
        {
            var installed = Client is not null;
            (bool Ok, string Output) r = cmd.Action switch
            {
                "status"    => (true, ""),
                "install"   => await InstallAsync(ct),
                "start"     => !installed ? NotInstalled : await ServiceAsync(["enable", "--now"], true, ct),
                "stop"      => !installed ? NotInstalled : await ServiceAsync(["disable", "--now"], false, ct),
                "restart"   => !installed ? NotInstalled : await ServiceAsync(["restart"], true, ct),
                "configure" => !installed ? NotInstalled : await ConfigureAsync(cmd.Config!, ct),
                "ban"       => !installed ? NotInstalled : await BanAsync(address!, ct),
                "unban"     => !installed ? NotInstalled : await UnbanAsync(address!, cmd.Jail, ct),
                _           => (false, "Unknown action."),
            };
            if (cmd.Action != "status")
                _log.LogInformation("Fail2ban {Action} {Jail} {Address}: {Result}", cmd.Action, cmd.Jail, address, r.Ok ? "ok" : r.Output);

            // Every answer carries the state after the change
            return new Fail2banResponse(r.Ok, InfraPackageHandler.Tail(r.Output.Trim()), await ReadStatusAsync(ct));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TaskCanceledException)
        {
            _log.LogWarning(ex, "Fail2ban {Action} failed", cmd.Action);
            return new Fail2banResponse(false, ex.Message);
        }
    }

    private static readonly (bool, string) NotInstalled = (false, "fail2ban is not installed.");

    // -- Checks ----------------------------------------------------------------------------

    /// <summary>Checks a request. Returns why it is refused, or null; <paramref name="address"/> is the address in its normal form.</summary>
    public static string? Validate(Fail2banCommand cmd, out string? address)
    {
        address = null;
        switch (cmd.Action)
        {
            case "status" or "install" or "start" or "stop" or "restart":
                return null;
            case "configure":
                return cmd.Config is null ? "Nothing to save." : ValidateConfig(cmd.Config);
            case "ban" or "unban":
                if (cmd.Jail is not null && !JailName().IsMatch(cmd.Jail)) return "Unknown jail.";
                return FirewallHandler.NormalizeAddress(cmd.Address ?? "", out address, allowNetwork: false) is { } bad
                    ? $"The address must be {bad}."
                    : null;
            default:
                return "Unknown action.";
        }
    }

    public static string? ValidateConfig(Fail2banConfig c)
    {
        if (c.Jails.Length > Presets.Length || c.Jails.Any(j => !Presets.Contains(j)) || c.Jails.Distinct().Count() != c.Jails.Length)
            return "Unknown jail.";
        if (c.Off.Length > Presets.Length || c.Off.Any(j => !Presets.Contains(j) || c.Jails.Contains(j)))
            return "Unknown jail.";
        if (c.BanTimeMinutes is < 1 or > 525_600) return "The ban time must be from 1 minute to 1 year.";
        if (c.FindTimeMinutes is < 1 or > 10_080) return "The time window must be from 1 minute to 1 week.";
        if (c.MaxRetry is < 1 or > 100) return "The number of tries must be from 1 to 100.";
        if (c.IgnoreIps.Length > 30) return "Up to 30 addresses can be trusted.";
        foreach (var ip in c.IgnoreIps)
            if (FirewallHandler.NormalizeAddress(ip, out _) is { } bad) return $"Trusted addresses must be {bad}: \"{Short(ip)}\" is not.";
        foreach (var ports in new[] { c.SshPorts, c.TrionPorts, c.WebPorts })
            if (ports.Length > 10 || ports.Any(p => p is < 1 or > 65535)) return "Bad port.";
        if (c.Jails.Contains(SshAggressive) && !c.Jails.Contains("sshd"))
            return "SSH scanners needs the SSH jail on.";
        if ((c.DbPorts ?? []).Length > 10 || (c.DbPorts ?? []).Any(p => p is < 1 or > 65535)) return "Bad port.";
        if (c.Jails.Contains("trion-signin"))
        {
            if (c.TrionLog is null || !TrionLogPath().IsMatch(c.TrionLog) || c.TrionLog.Contains("/../") || c.TrionLog.Contains("/./"))
                return "Bad path for Trion's sign-in log.";
            if (c.TrionPorts.Length == 0) return "Trion's port is unknown.";
        }
        return null;
    }

    private static string Short(string s) => s.Length <= 40 ? s : s[..40] + "...";

    // -- Where things are ---------------------------------------------------------------------

    private static string? Client => Find("fail2ban-client");

    private static string? Find(string name) =>
        new[] { "/usr/bin/", "/usr/sbin/", "/usr/local/bin/", "/bin/", "/sbin/" }.Select(d => d + name).FirstOrDefault(File.Exists);

    private static Task<(int ExitCode, string Output)> RunAsync(string[] argv, CancellationToken ct, byte[]? stdin = null) =>
        InfraPackageHandler.RunPrivilegedAsync(argv, stdin, StepTimeout, ct);

    private static async Task<bool> IsActiveAsync(string unit, CancellationToken ct) =>
        (await RunAsync(["/usr/bin/systemctl", "is-active", unit], ct)).Output.Trim() == "active";

    /// <summary>The jails Trion offers on this server.</summary>
    private static string[] Available(string? mysqlLog)
    {
        var list = new List<string>();
        if (File.Exists("/usr/sbin/sshd") || File.Exists("/usr/bin/sshd")) list.AddRange(["sshd", SshAggressive]);
        list.Add("trion-signin");
        if (mysqlLog is not null) list.Add("mysqld-auth");
        if (Directory.Exists("/var/log/nginx")) list.AddRange(NginxJails);
        list.Add("recidive");
        return [.. list];
    }

    /// <summary>
    /// MySQL's (or MariaDB's) error log, where it writes failed logins; null without one. Looked for as
    /// root: its folder is closed to others (Debian: mysql:adm, 0750).
    /// </summary>
    private static async Task<string?> MySqlLogAsync(CancellationToken ct)
    {
        if (Find("mysqld") is null && Find("mariadbd") is null) return null;
        var found = (await RunAsync(["/usr/bin/ls", "-1d", "--", .. MySqlLogs], ct)).Output
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return MySqlLogs.FirstOrDefault(found.Contains);
    }

    // -- Status ------------------------------------------------------------------------------

    private static async Task<Fail2banStatus> ReadStatusAsync(CancellationToken ct)
    {
        var other = await DetectOtherAsync(ct);
        if (Client is not { } client)
            return new Fail2banStatus(false, false, null, [], null, Available(await MySqlLogAsync(ct)), other);

        var running = await IsActiveAsync("fail2ban", ct);
        var version = (await RunAsync([client, "-V"], ct)).Output.Trim().Split('\n')[^1].Trim();
        if (!VersionRegex().IsMatch(version)) version = null;

        // The configuration: which jails are on and their numbers, also while it is stopped
        var dump    = (await RunAsync([client, "-d"], ct)).Output;
        var enabled = DumpJails(dump);
        var values  = DumpValues(dump);

        // What runs: the jail list, then each jail's counts and banned addresses
        var live = new Dictionary<string, Fail2banJailInfo>();
        if (running)
        {
            foreach (var name in ParseJailList((await RunAsync([client, "status"], ct)).Output))
                live[name] = ParseJailStatus(name, (await RunAsync([client, "status", name], ct)).Output);
        }

        var jails = enabled.Union(live.Keys).Order(StringComparer.Ordinal).Select(name =>
        {
            values.TryGetValue(name, out var v);
            var j = live.TryGetValue(name, out var l) ? l : new Fail2banJailInfo(name, true, false, 0, 0, 0, 0, [], null, null, null);
            return j with { Enabled = enabled.Contains(name), BanTime = v.BanTime, FindTime = v.FindTime, MaxRetry = v.MaxRetry };
        }).ToArray();

        var saved = ReadSaved();
        if (saved is not null) await RefreshFiltersAsync(running, ct);
        return new Fail2banStatus(true, running, version, jails, saved, Available(await MySqlLogAsync(ct)), other);
    }

    /// <summary>
    /// Trion's filters as this agent writes them: a newer agent's fix reaches a server that saved
    /// with an older one without a new save (fail2ban reloads when one changed).
    /// </summary>
    private static async Task RefreshFiltersAsync(bool running, CancellationToken ct)
    {
        var changed = false;
        foreach (var (path, text) in new[] { (SigninFilter, SigninFilterText), (ManualFilter, ManualFilterText) })
        {
            string? now = null;
            try { if (File.Exists(path)) now = await File.ReadAllTextAsync(path, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (now == text) continue;
            await WriteAsync(path, text, ct);
            changed = true;
        }
        if (changed && running) await RunAsync([Client!, "reload"], ct);
    }

    /// <summary>Another intrusion blocker that bans addresses: CrowdSec.</summary>
    private static async Task<string?> DetectOtherAsync(CancellationToken ct)
    {
        if (Find("cscli") is not null || await IsActiveAsync("crowdsec", ct)) return "CrowdSec";
        return null;
    }

    /// <summary>Trion's saved values, from the first line of its own file; null before the first save.</summary>
    private static Fail2banConfig? ReadSaved()
    {
        try
        {
            if (!File.Exists(JailFile)) return null;
            var first = File.ReadLines(JailFile).FirstOrDefault();
            if (first is null || !first.StartsWith(ConfigMarker, StringComparison.Ordinal)) return null;
            return JsonSerializer.Deserialize(first[ConfigMarker.Length..], AgentJsonContext.Default.Fail2banConfig);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The jails "fail2ban-client -d" starts: ['add', 'sshd', 'systemd'].</summary>
    public static HashSet<string> DumpJails(string dump) =>
        [.. DumpAdd().Matches(dump).Select(m => m.Groups[1].Value).Where(n => JailName().IsMatch(n))];

    /// <summary>Each jail's ban time, time window and tries from "fail2ban-client -d".</summary>
    public static Dictionary<string, (string? BanTime, string? FindTime, int? MaxRetry)> DumpValues(string dump)
    {
        var values = new Dictionary<string, (string? BanTime, string? FindTime, int? MaxRetry)>();
        foreach (Match m in DumpSet().Matches(dump))
        {
            var (jail, key, value) = (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value.Trim('\''));
            values.TryGetValue(jail, out var v);
            values[jail] = key switch
            {
                "bantime"  => v with { BanTime = value },
                "findtime" => v with { FindTime = value },
                _          => v with { MaxRetry = int.TryParse(value, out var n) ? n : null },
            };
        }
        return values;
    }

    /// <summary>"`- Jail list:	sshd, recidive" → [sshd, recidive].</summary>
    public static string[] ParseJailList(string status)
    {
        var m = JailListLine().Match(status);
        if (!m.Success) return [];
        return [.. m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(n => JailName().IsMatch(n))];
    }

    /// <summary>"fail2ban-client status sshd": its counts and the addresses it bans now.</summary>
    public static Fail2banJailInfo ParseJailStatus(string name, string status)
    {
        int Count(string label) =>
            Regex.Match(status, $@"{label}:\s*(\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;
        var banned = BannedLine().Match(status) is { Success: true } b
            ? b.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(ip => FirewallHandler.NormalizeAddress(ip, out _, allowNetwork: false) is null).ToArray()
            : [];
        return new Fail2banJailInfo(name, true, true,
            Count("Currently failed"), Count("Total failed"), Count("Currently banned"), Count("Total banned"),
            banned, null, null, null);
    }

    // -- Changes -------------------------------------------------------------------------------

    private async Task<(bool, string)> InstallAsync(CancellationToken ct)
    {
        if (Client is not null) return (true, "fail2ban is installed.");
        var r = await _packages.HandleAsync(new PackageCommand("install", [new PackageSpec("fail2ban", null)]), ct);
        return r.Success ? (true, "fail2ban installed.") : (false, r.Output);
    }

    private static async Task<(bool, string)> ServiceAsync(string[] verb, bool wantActive, CancellationToken ct)
    {
        var r = await RunAsync(["/usr/bin/systemctl", .. verb, "fail2ban"], ct);
        // Starting takes a moment while it reads its logs
        for (var i = 0; i < 10 && await IsActiveAsync("fail2ban", ct) != wantActive; i++)
            await Task.Delay(500, ct);
        var ok = r.ExitCode == 0 && await IsActiveAsync("fail2ban", ct) == wantActive;
        if (ok) return (true, wantActive ? "fail2ban is running." : "fail2ban is stopped.");
        return (false, string.IsNullOrWhiteSpace(r.Output) ? "fail2ban did not start: check its configuration (fail2ban-client -t)." : r.Output);
    }

    private static async Task<(bool, string)> ConfigureAsync(Fail2banConfig c, CancellationToken ct)
    {
        var mysqlLog  = await MySqlLogAsync(ct);
        var available = Available(mysqlLog);
        if (c.Jails.FirstOrDefault(j => !available.Contains(j)) is { } missing)
            return (false, NginxJails.Contains(missing) ? "nginx's logs are missing: is nginx installed?"
                         : missing == "mysqld-auth" ? "MySQL's error log is missing: is MySQL installed?"
                         : $"{missing} is not available here.");
        if (c.Jails.Contains("trion-signin") && (await RunAsync(["/usr/bin/test", "-f", c.TrionLog!], ct)).ExitCode != 0)
            return (false, $"Trion's sign-in log is missing ({c.TrionLog}).");

        // The file before, to put back when the new one fails the test
        string? before = null;
        try { if (File.Exists(JailFile)) before = await File.ReadAllTextAsync(JailFile, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        await WriteAsync(SigninFilter, SigninFilterText, ct);
        await WriteAsync(ManualFilter, ManualFilterText, ct);
        await WriteAsync(JailFile, RenderJails(c, File.Exists("/var/log/auth.log") || File.Exists("/var/log/secure"), mysqlLog), ct);

        var test = await RunAsync([Client!, "-t"], ct);
        if (test.ExitCode != 0)
        {
            if (before is not null) await WriteAsync(JailFile, before, ct);
            else await RunAsync(["/usr/bin/rm", "-f", JailFile], ct);
            return (false, "fail2ban refused the configuration, nothing was changed: " + test.Output.Trim());
        }

        if (!await IsActiveAsync("fail2ban", ct)) return (true, "Saved. It takes effect when fail2ban starts.");
        var reload = await RunAsync([Client!, "reload"], ct);
        return reload.ExitCode == 0 ? (true, "Saved and loaded.") : (false, reload.Output);
    }

    private static async Task WriteAsync(string path, string content, CancellationToken ct)
    {
        var r = await RunAsync(["/usr/bin/install", "-D", "-m", "0644", "/dev/stdin", path], ct, Encoding.UTF8.GetBytes(content));
        if (r.ExitCode != 0) throw new IOException($"Could not write {path}: {r.Output.Trim()}");
    }

    private static async Task<(bool, string)> BanAsync(string address, CancellationToken ct)
    {
        if (!await IsActiveAsync("fail2ban", ct)) return (false, "fail2ban is stopped. Start it first.");
        if (!ParseJailList((await RunAsync([Client!, "status"], ct)).Output).Contains(ManualJail))
            return (false, "Save the protection settings first: bans by hand go into Trion's own jail.");
        var r = await RunAsync([Client!, "set", ManualJail, "banip", address], ct);
        return r.ExitCode == 0 ? (true, $"{address} is banned.") : (false, r.Output);
    }

    private static async Task<(bool, string)> UnbanAsync(string address, string? jail, CancellationToken ct)
    {
        if (!await IsActiveAsync("fail2ban", ct)) return (false, "fail2ban is stopped.");
        if (jail is not null && !ParseJailList((await RunAsync([Client!, "status"], ct)).Output).Contains(jail))
            return (false, "That jail is not running.");
        var r = jail is null
            ? await RunAsync([Client!, "unban", address], ct)
            : await RunAsync([Client!, "set", jail, "unbanip", address], ct);
        return r.ExitCode == 0 ? (true, $"{address} is unbanned.") : (false, r.Output);
    }

    // -- Trion's files ---------------------------------------------------------------------------

    /// <summary>
    /// jail.d/trion.local: a section per jail switched on (or off), with the values given. The
    /// first line keeps the values themselves, so status can show what Trion saved.
    /// </summary>
    /// <param name="authLog">sshd writes to /var/log/auth.log or /var/log/secure; without them its jail reads the journal.</param>
    /// <param name="mysqlLog">MySQL's error log, for "mysqld-auth".</param>
    public static string RenderJails(Fail2banConfig c, bool authLog, string? mysqlLog = null)
    {
        var sb = new StringBuilder();
        sb.Append(ConfigMarker).Append(JsonSerializer.Serialize(c, AgentJsonContext.Default.Fail2banConfig)).Append('\n');
        sb.Append("# Written by Trion Control Panel (Fail2ban module). Saving there replaces this file:\n");
        sb.Append("# change these jails in Trion, or set them up in jail.local and switch them off in Trion.\n");

        var ignore = string.Join(' ', Loopback.Concat(c.TrustLocal ? LocalNetworks : []).Concat(c.IgnoreIps.Select(Normal)).Distinct());
        string Ports(int[] ports, string fallback) => ports.Length > 0 ? string.Join(',', ports.Distinct()) : fallback;

        foreach (var jail in Presets.Where(j => j != SshAggressive && c.Jails.Contains(j)))
        {
            sb.Append($"\n[{jail}]\nenabled  = true\n");
            switch (jail)
            {
                case "sshd":
                    sb.Append($"port     = {Ports(c.SshPorts, "ssh")}\n");
                    if (!authLog) sb.Append("backend  = systemd\n");
                    if (c.Jails.Contains(SshAggressive)) sb.Append("mode     = aggressive\n");
                    break;
                case "trion-signin":
                    sb.Append($"filter   = trion-signin\nbackend  = auto\nlogpath  = {c.TrionLog}\nport     = {Ports(c.TrionPorts, "http,https")}\n");
                    break;
                case "mysqld-auth":
                    // Ubuntu's fail2ban looks in the journal; Oracle's MySQL writes a file of its own
                    sb.Append($"backend  = auto\nlogpath  = {mysqlLog ?? "/var/log/mysql/error.log"}\nport     = {Ports(c.DbPorts ?? [], "3306")}\n");
                    break;
                case "nginx-http-auth" or "nginx-botsearch" or "nginx-bad-request" or "php-url-fopen":
                    sb.Append($"backend  = auto\nport     = {Ports(c.WebPorts, "http,https")}\n");
                    break;
                case "recidive":
                    // Its own numbers (a week's ban for five bans in a day), only the trusted addresses
                    sb.Append("backend  = auto\n");
                    sb.Append($"ignoreip = {ignore}\n");
                    continue;
            }
            sb.Append($"maxretry = {c.MaxRetry}\nfindtime = {c.FindTimeMinutes * 60}\nbantime  = {c.BanTimeMinutes * 60}\nignoreip = {ignore}\n");
        }
        foreach (var jail in Presets.Where(j => j != SshAggressive && c.Off.Contains(j)))
            sb.Append($"\n[{jail}]\nenabled  = false\n");

        // Bans made by hand: every TCP port (fail2ban's allports action), until they are lifted. Its filter never matches a line, and
        // it reads its own filter file, which is always there.
        sb.Append($"\n[{ManualJail}]\nenabled   = true\nfilter    = trion-manual\nbackend   = auto\nlogpath   = {ManualFilter}\n");
        sb.Append("maxretry  = 1\nbantime   = -1\nbanaction = %(banaction_allports)s\n");
        return sb.ToString();

        static string Normal(string ip) => FirewallHandler.NormalizeAddress(ip, out var n) is null ? n! : ip;
    }

    /// <summary>
    /// signin.log's lines (SignInGuard.FormatLine): the address comes before the name. fail2ban cuts
    /// the date off and leaves the space after it, hence \s* after the anchor.
    /// </summary>
    public const string SigninFilterText = """
        # Trion Control Panel: failed sign-ins in its signin.log. Written by Trion's Fail2ban module.
        #   2026-10-31 14:05:09 Trion sign-in failed from 203.0.113.7 user "admin"
        [Definition]
        failregex   = ^\s*Trion sign-in failed from <ADDR> user "
        ignoreregex =
        datepattern = {^LN-BEG}%%Y-%%m-%%d %%H:%%M:%%S

        """;

    /// <summary>For the jail of bans by hand: a rule no line can match ((?!) always fails).</summary>
    public const string ManualFilterText = """
        # Trion Control Panel: bans made by hand (fail2ban-client set trion-manual banip). Matches no line.
        [Definition]
        failregex   = ^(?!)<ADDR>$
        ignoreregex =

        """;

    // -- Patterns -------------------------------------------------------------------------------

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,64}$")]
    private static partial Regex JailName();

    [GeneratedRegex(@"^/[A-Za-z0-9._/\-]{1,200}/signin\.log$")]
    private static partial Regex TrionLogPath();

    [GeneratedRegex(@"^\d+(\.\d+){1,3}$")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"(?m)^\['add', '([^']+)', '[^']*'\]$")]
    private static partial Regex DumpAdd();

    [GeneratedRegex(@"(?m)^\['set', '([^']+)', '(bantime|findtime|maxretry)', ('[^']*'|-?\d+)\]$")]
    private static partial Regex DumpSet();

    [GeneratedRegex(@"(?m)Jail list:[ \t]*(.*)$")]
    private static partial Regex JailListLine();

    [GeneratedRegex(@"(?m)Banned IP list:[ \t]*(.*)$")]
    private static partial Regex BannedLine();
}
