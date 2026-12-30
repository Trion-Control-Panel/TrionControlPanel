namespace Trion.Plugins.Sdk.Security;

/// <summary>The jails Trion switches on and off (fail2ban's names). SDK 2.6.</summary>
public static class Fail2banJails
{
    /// <summary>SSH logins (sshd's ports).</summary>
    public const string Ssh             = "sshd";
    /// <summary>
    /// Not a jail of its own: switches <see cref="Ssh"/> to fail2ban's aggressive mode, which also bans
    /// scanners and probes that never try a password. Needs <see cref="Ssh"/> on.
    /// </summary>
    public const string SshScanners     = "sshd-aggressive";
    /// <summary>Trion Control Panel's own sign-in (its signin.log, Trion's ports).</summary>
    public const string Trion           = "trion-signin";
    /// <summary>MySQL logins (MySQL's port). MySQL must log failed logins: Trion switches that on (log_error_verbosity 3).</summary>
    public const string MySql           = "mysqld-auth";
    /// <summary>nginx: failed password prompts (HTTP basic auth).</summary>
    public const string NginxAuth       = "nginx-http-auth";
    /// <summary>nginx: bots looking for admin pages and scripts that are not there.</summary>
    public const string NginxBots       = "nginx-botsearch";
    /// <summary>nginx: malformed requests (status 400), as scanners and floods send them.</summary>
    public const string NginxBadRequests = "nginx-bad-request";
    /// <summary>nginx: requests trying to make PHP load a script from elsewhere (remote file inclusion).</summary>
    public const string PhpProbes       = "php-url-fopen";
    /// <summary>Addresses banned again and again: a week, on every TCP port.</summary>
    public const string RepeatOffenders = "recidive";
    /// <summary>Trion's jail for bans made by hand: every TCP port, until lifted.</summary>
    public const string Manual          = "trion-manual";

    public static readonly IReadOnlyList<string> All =
        [Ssh, SshScanners, Trion, MySql, NginxAuth, NginxBots, NginxBadRequests, PhpProbes, RepeatOffenders];
}

/// <param name="Enabled">Switched on in fail2ban's configuration (also while it is stopped).</param>
/// <param name="Running">Watching its log right now.</param>
/// <param name="BanTime">fail2ban's wording ("10m", "3600", "-1" for until lifted); null when unknown.</param>
public sealed record Fail2banJail(
    string                Name,
    bool                  Enabled,
    bool                  Running,
    int                   CurrentlyFailed,
    int                   TotalFailed,
    int                   CurrentlyBanned,
    int                   TotalBanned,
    IReadOnlyList<string> Banned,
    string?               BanTime,
    string?               FindTime,
    int?                  MaxRetry);

/// <summary>How hard Trion's jails are: an address that fails <see cref="MaxRetry"/> times within <see cref="FindTimeMinutes"/> is banned for <see cref="BanTimeMinutes"/>.</summary>
/// <param name="TrustLocal">Never ban addresses from local networks (10/8, 172.16/12, 192.168/16, fc00::/7).</param>
/// <param name="IgnoreIps">More addresses or networks never banned.</param>
public sealed record Fail2banSettings(
    int                   BanTimeMinutes  = 60,
    int                   FindTimeMinutes = 10,
    int                   MaxRetry        = 5,
    bool                  TrustLocal      = true,
    IReadOnlyList<string>? IgnoreIps      = null);

/// <param name="Jails">Every jail fail2ban has, Trion's and those set up by hand.</param>
/// <param name="Saved">Trion's settings as last saved; null before the first save.</param>
/// <param name="SavedJails">The jails Trion switched on when it last saved.</param>
/// <param name="Available">The jails of <see cref="Fail2banJails.All"/> that work on this server.</param>
/// <param name="Other">Another intrusion blocker on this server (CrowdSec), in a few words; null when none.</param>
public sealed record Fail2banState(
    bool                        Installed,
    bool                        Running,
    string?                     Version,
    IReadOnlyList<Fail2banJail> Jails,
    Fail2banSettings?           Saved,
    IReadOnlyList<string>       SavedJails,
    IReadOnlyList<string>       Available,
    string?                     Other = null)
{
    /// <summary>Every address banned now, with the jails that ban it.</summary>
    public IReadOnlyList<(string Address, IReadOnlyList<string> Jails)> Banned =>
        [.. Jails.SelectMany(j => j.Banned.Select(ip => (ip, j.Name)))
            .GroupBy(x => x.ip)
            .Select(g => (g.Key, (IReadOnlyList<string>)[.. g.Select(x => x.Name)]))];
}

/// <summary>
/// fail2ban on this server (Linux, through Trion Agent as root): bans addresses that keep failing
/// to log in. Trion keeps its jails in a file of its own, so jails set up by hand stay. Actions
/// throw <see cref="InvalidOperationException"/> with fail2ban's message when they fail. SDK 2.6.
/// </summary>
public interface IFail2ban
{
    /// <summary>False where Trion cannot manage fail2ban (Windows, or no Trion Agent).</summary>
    bool IsSupported { get; }

    Task<Fail2banState> GetStateAsync(CancellationToken ct = default);

    /// <summary>Installs fail2ban from the distribution (Debian and Ubuntu start it, with the SSH jail on).</summary>
    Task InstallAsync(CancellationToken ct = default);

    Task StartAsync(CancellationToken ct = default);

    Task StopAsync(CancellationToken ct = default);

    Task RestartAsync(CancellationToken ct = default);

    /// <summary>
    /// Switches <paramref name="jails"/> (of <see cref="Fail2banJails.All"/>) on with <paramref name="settings"/>
    /// and the other available ones off. The host fills in the ports and Trion's log. fail2ban tests the
    /// whole configuration first; a configuration it refuses is not kept. Returns a note to show when
    /// a jail needs something Trion could not set up (MySQL not logging failed logins), else null.
    /// </summary>
    Task<string?> ConfigureAsync(IReadOnlyCollection<string> jails, Fail2banSettings settings, CancellationToken ct = default);

    /// <summary>Bans an address on every TCP port until it is unbanned (Trion's own jail; needs a save first).</summary>
    Task BanAsync(string address, CancellationToken ct = default);

    /// <summary>Lifts a ban, from <paramref name="jail"/> or from every jail.</summary>
    Task UnbanAsync(string address, string? jail = null, CancellationToken ct = default);
}
