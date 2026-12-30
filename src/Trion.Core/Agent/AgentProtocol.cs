using Trion.Core.Abstractions.Services;

namespace Trion.Core.Agent;

// -- Base command wrapper ------------------------------------------------------

public sealed record AgentCommand(
    string CommandType,
    string Payload,       // JSON-serialized command body
    string Hmac,          // HMAC-SHA256 of (Timestamp + ":" + CommandType + Payload)
    string? PnToken = null,
    long Timestamp = 0);  // Unix epoch seconds; the agent refuses 0 and anything outside its window

public sealed record AgentResponse(
    bool Success,
    string? Payload,      // JSON-serialized response body (null on failure)
    string? Error = null);

// -- Command bodies ------------------------------------------------------------

public sealed record LaunchProcessCommand(
    string ExecutablePath,
    string[] Arguments,
    string? WorkingDirectory);

public sealed record LaunchProcessResponse(
    bool Success,
    int? Pid,
    DateTimeOffset? StartTime,
    string? ErrorMessage);

public sealed record KillProcessCommand(int Pid, DateTimeOffset ExpectedStartTime);

public sealed record KillProcessResponse(bool Success, string? ErrorMessage);

public sealed record ServiceControlCommand(string ServiceName, string Action); // start|stop|restart|status

public sealed record ServiceControlResponse(
    bool Success,
    string PreviousState,
    string CurrentState,
    string? ErrorMessage);

public sealed record IsProcessAliveCommand(int Pid, DateTimeOffset ExpectedStartTime);

public sealed record IsProcessAliveResponse(bool Alive);

public sealed record PingCommand();

public sealed record PingResponse(DateTimeOffset ServerTime);

// -- Infrastructure on Linux (Settings → Infrastructure) ------------------------
// The agent runs these as root outside its own sandbox (systemd-run), after checking
// every package name against a fixed list; it writes configuration it renders itself
// from these values, never text it is sent, except PEM certificates it validates.

/// <param name="Version">Exact repository version, or null for the candidate.</param>
public sealed record PackageSpec(string Name, string? Version);

/// <param name="Action">
/// "install" / "remove" (<paramref name="Packages"/>), "refresh" (package lists),
/// "add-repo" (<paramref name="Repo"/> "mysql" with <paramref name="Series"/> 8.0 / 8.4 / 9.7 /
/// innovation, or "php": Sury, ondrej, Remi), "mysql-portable" (Arch: Oracle's generic build,
/// <paramref name="Series"/> = exact version), "secure-mysql" (sets the root password to
/// <paramref name="AdminPassword"/>) or "enable" (<paramref name="EnableServices"/>).
/// </param>
/// <param name="EnableServices">systemd units to enable and start after a successful install.</param>
public sealed record PackageCommand(
    string        Action,
    PackageSpec[] Packages,
    string?       Repo           = null,
    string?       Series         = null,
    string[]?     EnableServices = null,
    string?       AdminPassword  = null);

public sealed record PackageResponse(bool Success, int ExitCode, string Output);

/// <summary>MySQL logins the agent creates.</summary>
public static class MySqlLogins
{
    /// <summary>Trion's administrator on a MySQL or MariaDB it did not install (the agent's "mysql-admin").</summary>
    public const string TrionAdmin = "trion_admin";
}

/// <summary>Values the agent renders into MySQL, PHP-FPM and nginx configuration.</summary>
public sealed record InfraConfigValues(
    bool     DbAllowRemote,
    int      DbMaxConnections,
    int      DbBufferPoolMb,
    int      DbMaxPacketMb,
    int      PhpMemoryLimitMb,
    int      PhpUploadMaxMb,
    int      PhpMaxExecutionSeconds,
    string   PhpTimeZone,
    string   NginxServerName,
    int      NginxClientMaxBodyMb,
    bool     NginxGzip,
    int      HttpPort,
    bool     EnableHttps,
    int      HttpsPort,
    string[]? PhpExtensions = null,
    // A module's website behind nginx (GameSiteProxy): where Trion.Web listens and the key nginx sends; null = off
    string?  SiteUpstream = null,
    string?  SiteKey      = null,
    // The detailed options (Settings → Web Server → nginx / PHP); the agent checks them again (NginxSiteConfig, PhpIniConfig)
    Trion.Plugins.Sdk.Infrastructure.NginxSiteOptions? NginxSite = null,
    Trion.Plugins.Sdk.Infrastructure.PhpIniOptions?    PhpIni    = null,
    // The path in Trion.Web that site is mapped under ("/gamesite"); null from a Trion that had no such value = "/gamesite"
    string?  SitePrefix   = null);

/// <param name="Kind">"mysql", "php", "nginx" (from <paramref name="Values"/>) or "tls" (the PEM pair).</param>
public sealed record InfraConfigCommand(string Kind, InfraConfigValues? Values, string? CertificatePem, string? PrivateKeyPem);

public sealed record InfraConfigResponse(bool Success, string Output);

// -- Firewall on Linux (Firewall module) ------------------------------------------
// firewalld or ufw, whichever the system uses. The agent checks every port, protocol and
// address, and removes only a rule it has just read back from the firewall.

/// <param name="Action">
/// "status"; "install" (<paramref name="Backend"/> "firewalld" / "ufw"); "enable" / "disable" / "restart";
/// "open" (<paramref name="Ports"/> "80" or "8000-8010", <paramref name="Protocol"/> "tcp" / "udp",
/// optional <paramref name="Source"/> address or network, ufw: <paramref name="Comment"/>);
/// "close" (<paramref name="Rule"/> = the rule's text as the status listed it).
/// </param>
/// <param name="KeepOpen">TCP ports opened before the firewall is switched on (SSH, Trion itself).</param>
public sealed record FirewallCommand(
    string  Action,
    string? Backend  = null,
    string? Ports    = null,
    string? Protocol = null,
    string? Source   = null,
    string? Comment  = null,
    string? Rule     = null,
    int[]?  KeepOpen = null);

/// <param name="Text">How the firewall lists it ("8000-8010/udp", "ssh", "ufw allow 22/tcp", a rich rule); "close" takes it back.</param>
/// <param name="Action">"allow", "deny", "reject" or "limit".</param>
/// <param name="Ports">"22" or "8000-8010"; null for a service or a rule Trion does not break down.</param>
/// <param name="Protocol">"tcp", "udp", or null for both.</param>
/// <param name="Source">The address or network it is limited to; null for anywhere.</param>
/// <param name="Service">A named service (firewalld "ssh", ufw "OpenSSH").</param>
public sealed record FirewallRuleInfo(
    string  Text,
    string  Action,
    string? Ports,
    string? Protocol,
    string? Source,
    string? Service,
    string? Comment);

/// <param name="Backend">"firewalld", "ufw", or null when neither is installed.</param>
/// <param name="Zone">firewalld's default zone, where Trion opens ports.</param>
/// <param name="DefaultIncoming">What happens to everything else coming in ("deny", "reject", "allow").</param>
/// <param name="Other">
/// Another firewall that guards the server while firewalld / ufw is not on (CSF, Shorewall, saved
/// iptables rules, an nftables ruleset, iptables rules), described in a few words; null when none.
/// </param>
public sealed record FirewallStatus(
    string?            Backend,
    bool               Active,
    string?            Zone,
    string?            DefaultIncoming,
    FirewallRuleInfo[] Rules,
    string?            Other = null);

public sealed record FirewallResponse(bool Success, string Output, FirewallStatus? Status = null);

// -- Fail2ban on Linux (Fail2ban module) --------------------------------------------
// The agent writes only its own files (jail.d/trion.local and two filters), rendered from
// these values, tests the whole configuration before it takes effect, and bans or unbans only
// a checked address in a jail fail2ban lists.

/// <param name="Action">
/// "status"; "install"; "start" / "stop" / "restart" (the service); "configure" (<paramref name="Config"/>);
/// "ban" (<paramref name="Address"/>, into the "trion-manual" jail); "unban" (<paramref name="Address"/>,
/// from <paramref name="Jail"/> or every jail when null).
/// </param>
public sealed record Fail2banCommand(
    string          Action,
    string?         Jail    = null,
    string?         Address = null,
    Fail2banConfig? Config  = null);

/// <summary>What Trion's jails protect and how hard. Also kept in Trion's file, so status reads it back.</summary>
/// <param name="Jails">
/// The jails switched on: "sshd", "trion-signin", "mysqld-auth", "nginx-http-auth", "nginx-botsearch",
/// "nginx-bad-request", "php-url-fopen", "recidive"; "sshd-aggressive" switches sshd to its aggressive mode.
/// </param>
/// <param name="Off">Jails switched off on purpose (written "enabled = false", e.g. the distribution's sshd).</param>
/// <param name="TrustLocal">Never ban addresses from local networks (10/8, 172.16/12, 192.168/16, fc00::/7).</param>
/// <param name="IgnoreIps">More addresses or networks never banned.</param>
/// <param name="SshPorts">sshd's ports; <paramref name="TrionPorts"/> Trion's; <paramref name="WebPorts"/> nginx's HTTP and HTTPS.</param>
/// <param name="TrionLog">Trion's signin.log, read by the "trion-signin" jail.</param>
/// <param name="DbPorts">MySQL's port(s), for "mysqld-auth" (3306 when empty).</param>
public sealed record Fail2banConfig(
    string[] Jails,
    string[] Off,
    int      BanTimeMinutes,
    int      FindTimeMinutes,
    int      MaxRetry,
    bool     TrustLocal,
    string[] IgnoreIps,
    int[]    SshPorts,
    int[]    TrionPorts,
    int[]    WebPorts,
    string?  TrionLog,
    int[]?   DbPorts = null);

/// <param name="Enabled">Switched on in the configuration (also while fail2ban is stopped).</param>
/// <param name="Running">Running in fail2ban right now.</param>
/// <param name="BanTime">fail2ban's own wording ("10m", "3600", "-1" for for ever).</param>
public sealed record Fail2banJailInfo(
    string   Name,
    bool     Enabled,
    bool     Running,
    int      CurrentlyFailed,
    int      TotalFailed,
    int      CurrentlyBanned,
    int      TotalBanned,
    string[] Banned,
    string?  BanTime,
    string?  FindTime,
    int?     MaxRetry);

/// <param name="Saved">What Trion last saved (its own file), null before the first save.</param>
/// <param name="Available">The jails Trion offers here ("sshd" with sshd, the nginx ones with nginx's logs).</param>
/// <param name="Other">Another intrusion blocker on this server (CrowdSec), in a few words; null when none.</param>
public sealed record Fail2banStatus(
    bool               Installed,
    bool               Running,
    string?            Version,
    Fail2banJailInfo[] Jails,
    Fail2banConfig?    Saved,
    string[]           Available,
    string?            Other = null);

public sealed record Fail2banResponse(bool Success, string Output, Fail2banStatus? Status = null);

// -- Repack builder on Linux (Repack Builder module) -----------------------------------
// The agent installs the build tools from a fixed package list per core, then runs a fixed build
// script as the system user "trion-games" (never root), in a sandboxed unit of its own
// (trion-build-<id>), with only checked values: https git addresses (no login in them), branches,
// module names, paths under /var/lib/trion, the database login, a WoW client folder to read.
// Output goes to /var/lib/trion/builds/<id>/build.log, which "status" reads back.

/// <param name="Action">
/// "check" (<paramref name="Kind"/>'s build tools: which are installed), "deps" (install them),
/// "start" (<paramref name="BuildId"/> + <paramref name="Spec"/>), "status", "cancel" (stop the build
/// unit), "remove" (stop it, delete its build and install folders); a built server's configuration (its files belong to
/// trion-games, which only it reads): "config_list" (<paramref name="InstallDir"/>: "path\tsize" lines of its .conf and
/// .conf.dist files), "config_read" (+ <paramref name="File"/>), "config_write" (+ <paramref name="File"/>, a .conf, and
/// <paramref name="Content"/>; the file before is kept as .conf.bak).
/// </param>
/// <param name="Kind">"azerothcore", "trinitycore", "cmangos", "vmangos", "ascemu" or "other".</param>
/// <param name="File">A path inside <paramref name="InstallDir"/> (<see cref="RepackBuildChecks.IsConfigPath"/>).</param>
public sealed record RepackBuildCommand(
    string            Action,
    string?           BuildId    = null,
    RepackBuildSpec?  Spec       = null,
    string?           InstallDir = null,
    string?           Kind       = null,
    string?           File       = null,
    string?           Content    = null);

/// <param name="Kind">How to build and set it up: "azerothcore", "trinitycore", "cmangos", "vmangos", "ascemu", or "other" (cmake + make install only).</param>
/// <param name="Expansion">"classic", "tbc", "wotlk" (CMaNGOS: which world database; AscEmu: the realm's ClientVersion).</param>
/// <param name="Modules">Git repositories cloned into the source's modules folder (AzerothCore only).</param>
/// <param name="DbRepoUrl">CMaNGOS: its world database repository (classic-db, tbc-db, wotlk-db).</param>
/// <param name="ClientPath">A WoW client folder on this server to extract the maps from; null: no maps from a client.</param>
/// <param name="InstallDir">/var/lib/trion/repacks/&lt;slug&gt;: cmake's install prefix.</param>
/// <param name="Jobs">Compile jobs at once (make -j).</param>
/// <param name="CmakeOptions">The user's CMake options, "NAME=VALUE" each (passed as -DNAME=VALUE after the core's defaults, so they win; never through a shell).</param>
/// <param name="Update">An update of a server built before: fetch the newest code into its source, compile what changed, install
/// over it, keep its configuration, maps and data, and apply only the database updates.</param>
/// <param name="DataZip">A zip of map data the user made from their own client (dbc, maps, vmaps, mmaps): an https address or a
/// full path on this server. Trion provides no game data itself: the maps come from this, from <paramref name="ClientPath"/>, or later.</param>
public sealed record RepackBuildSpec(
    string                     Kind,
    string                     RepoUrl,
    string                     Branch,
    string                     Expansion,
    RepackBuildModuleSource[]  Modules,
    string?                    DbRepoUrl,
    string?                    ClientPath,
    string                     InstallDir,
    string                     DbHost,
    int                        DbPort,
    string                     DbUser,
    string                     DbPassword,
    string                     AuthDatabase,
    string                     WorldDatabase,
    string                     CharacterDatabase,
    string                     LogsDatabase,
    string                     RealmName,
    int                        Jobs,
    string[]?                  CmakeOptions = null,
    bool                       Update       = false,
    string?                    DataZip      = null,
    string?                    HotfixDatabase = null,
    string[]?                  SqlImports     = null,
    string[]?                  ConfigValues   = null);

public sealed record RepackBuildModuleSource(string Name, string RepoUrl);

public sealed record RepackBuildPackage(string Name, bool Installed);

/// <param name="State">"none" (no such build), "running", "succeeded", "failed".</param>
/// <param name="Step">The script's last step: clone, configure, compile, install, config, data, database, done.</param>
/// <param name="Percent">The compile's own percent (make's "[ 45%]"), when it shows one.</param>
/// <param name="Warnings">What the build could not do but did not fail on (##WARN lines: no maps, ...).</param>
/// <param name="LogTail">The last lines of build.log.</param>
public sealed record RepackBuildStatus(string State, string? Step, int? Percent, string LogTail, string[]? Warnings = null);

/// <param name="Packages">"check": every build tool of the core, installed or not.</param>
public sealed record RepackBuildResponse(bool Success, string Output, RepackBuildStatus? Status = null, RepackBuildPackage[]? Packages = null);

// -- Command type constants ----------------------------------------------------

public static class AgentCommandType
{
    public const string LaunchProcess    = "launch_process";
    public const string KillProcess      = "kill_process";
    public const string ServiceControl   = "service_control";
    public const string IsProcessAlive   = "is_process_alive";
    public const string Ping             = "ping";
    public const string Package          = "package";
    public const string InfraConfig      = "infra_config";
    public const string Firewall         = "firewall";
    public const string Fail2ban         = "fail2ban";
    public const string RepackBuild      = "repack_build";
}
