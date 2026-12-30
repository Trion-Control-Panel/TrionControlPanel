using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Trion.Core.Agent;
using Trion.Core.Infrastructure.Certificates;
using Trion.Plugins.Sdk.Infrastructure;
using Trion.Plugins.Sdk.Platform;

namespace Trion.Core.Infrastructure;

/// <summary>
/// Linux: MySQL, nginx and PHP-FPM on Debian, Ubuntu, Fedora, the RHEL family and Arch
/// (<see cref="LinuxDistro"/>).
/// - MySQL: a series (8.4 LTS, 9.7 LTS, innovation, 8.0) from Oracle's APT / YUM repository;
///   Arch has none, so a version of Oracle's generic build (/opt/mysql, own systemd unit).
///   After the first install root gets a password, as on Windows, for the repack databases.
/// - PHP: a line (8.5 ... 7.4) from Sury (Debian), the ondrej PPA (Ubuntu) or Remi
///   (Fedora/RHEL, side-by-side phpXY packages); Arch's current php.
/// - nginx: the distribution's.
/// Reading (versions, what is installed, whether a service runs) needs no privileges and
/// happens here; everything else goes through Trion.Agent, which checks every request.
/// </summary>
public sealed partial class LinuxInfraBackend
{
    private static readonly string[] PhpLines = ["8.5", "8.4", "8.3", "8.2", "8.1", "8.0", "7.4"];

    private readonly IAgentClient           _agent;
    private readonly IInfraSettings         _settings;
    private readonly UpstreamVersionCatalog _catalog;
    private readonly ILogger?               _log;
    private readonly Dictionary<InfraComponent, (bool Busy, string Message)> _state = [];
    private readonly SemaphoreSlim          _gate = new(1, 1);

    public LinuxInfraBackend(IAgentClient agent, IInfraSettings settings, UpstreamVersionCatalog catalog, ILogger? log = null)
    {
        _agent    = agent;
        _settings = settings;
        _catalog  = catalog;
        _log      = log;
    }

    public event Action<InfraComponent>? Changed;

    public static bool IsSupported => LinuxDistro.Current is not null;
    private static LinuxDistro D => LinuxDistro.Current ?? throw new PlatformNotSupportedException("Unsupported Linux distribution.");

    /// <summary>"apt", "dnf" or "pacman", for the page.</summary>
    public string Source => LinuxDistro.Current?.PackageManager ?? "none";

    /// <summary>e.g. "Debian GNU/Linux 12 (bookworm)".</summary>
    public string DistroName => LinuxDistro.Current?.Name ?? "Linux";

    public bool   IsBusy(InfraComponent c)      => _state.TryGetValue(c, out var s) && s.Busy;
    public string LastMessage(InfraComponent c) => _state.TryGetValue(c, out var s) ? s.Message : "";

    // -- What is installed -----------------------------------------------------------------

    public string? InstalledVersion(InfraComponent c) => c switch
    {
        InfraComponent.MySql => D.IsPacman
            ? Probe("/opt/mysql/current/bin/mysqld", "--version", MySqlVer())
            : Upstream(FirstInstalled(D.IsApt ? ["mysql-community-server", "mysql-server"] : ["mysql-community-server", "mysql-server", "community-mysql-server"])),
        InfraComponent.Nginx => Upstream(PackageVersion("nginx")),
        _                    => InstalledPhp()?.Version,
    };

    /// <summary>The systemd unit of the component (null for PHP when no PHP-FPM is installed).</summary>
    public string? ServiceName(InfraComponent c) => c switch
    {
        InfraComponent.MySql => D.IsApt ? "mysql" : "mysqld",
        InfraComponent.Nginx => "nginx",
        _                    => InstalledPhp()?.Unit,
    };

    public bool IsRunning(InfraComponent c) => ServiceName(c) is { } svc && IsUnitActive(svc);

    public int? MainPid(InfraComponent c) => ServiceName(c) is { } svc ? UnitPid(svc) : null;

    public static bool IsUnitActive(string unit) => Run("/usr/bin/systemctl", ["is-active", "--quiet", unit]).ExitCode == 0;

    public static int? UnitPid(string unit)
    {
        var r = Run("/usr/bin/systemctl", ["show", "-p", "MainPID", "--value", unit]);
        return int.TryParse(r.Output.Trim(), out var pid) && pid > 0 ? pid : null;
    }

    // -- A database server Trion did not install ---------------------------------------------

    /// <summary>A MySQL-compatible server already on this machine that Trion did not install.</summary>
    /// <param name="Unit">Its systemd unit, or null when it is not a package (a build of its own, a container).</param>
    public sealed record ExistingDatabase(string Name, string? Version, string? Unit)
    {
        public bool IsRunning => Unit is null || IsUnitActive(Unit);
        public string Label => Version is null ? Name : $"{Name} {Version}";
    }

    /// <summary>
    /// MariaDB (or anything else answering on port 3306) while no MySQL of Trion's kind is installed. Trion uses
    /// such a server for its databases through a login of its own, and never installs over it, configures,
    /// switches, stops or removes it: on a shared machine it belongs to someone else (Oracle's MySQL packages
    /// conflict with MariaDB's anyway).
    /// </summary>
    public ExistingDatabase? ExistingDatabaseServer()
    {
        if (InstalledVersion(InfraComponent.MySql) is not null) return null;
        var d = D;
        var maria = d.IsPacman ? PacmanInstalled("mariadb") : PackageVersion("mariadb-server");
        if (maria is not null) return new ExistingDatabase("MariaDB", Upstream(maria), "mariadb");
        return ListensOn(3306) ? new ExistingDatabase("A MySQL-compatible server on port 3306", null, null) : null;
    }

    /// <summary>Gives Trion its own administrator on an <see cref="ExistingDatabase"/> (agent, as root over the socket).</summary>
    public Task CreateTrionAdminAsync(string password, CancellationToken ct) =>
        AgentAsync(new PackageCommand("mysql-admin", [], AdminPassword: password), ct);

    /// <summary>True when something listens on the TCP port (IPv4 or IPv6), from /proc/net.</summary>
    private static bool ListensOn(int port)
    {
        var hex = $":{port:X4} ";
        foreach (var file in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            try
            {
                // sl local_address rem_address st ...: st 0A is LISTEN
                if (File.ReadLines(file).Skip(1).Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        .Any(f => f.Length > 3 && (f[1] + " ").EndsWith(hex, StringComparison.Ordinal) && f[3] == "0A"))
                    return true;
            }
            catch (IOException) { }
        }
        return false;
    }

    // -- Versions -------------------------------------------------------------------------

    public async Task<IReadOnlyList<InfraVersion>> GetAvailableAsync(InfraComponent c, CancellationToken ct)
    {
        var d = D;
        switch (c)
        {
            case InfraComponent.MySql when d.IsPacman:
                // Arch: an exact version of Oracle's generic build
                return [.. (await _catalog.GetAsync(InfraComponent.MySql, ct)).Select(r => new InfraVersion(r.Version, r.Channel + " · Oracle generic build", r.Recommended))];
            case InfraComponent.MySql:
                return
                [
                    new("8.4", "LTS · repo.mysql.com", true),
                    new("9.7", "LTS · repo.mysql.com", false),
                    new("innovation", "newest features · repo.mysql.com", false),
                    new("8.0", "end of life · repo.mysql.com", false),
                ];
            case InfraComponent.Php when d.IsPacman:
                return await Task.Run(() => PacmanVersion("php") is { } v ? new List<InfraVersion> { new(v, "Arch repository", true) } : [], ct);
            case InfraComponent.Php:
            {
                var from = d.Family switch { "debian" => "packages.sury.org", "ubuntu" => "ondrej PPA", _ => "Remi" };
                return [.. PhpLines.Select(l => new InfraVersion(l, from, l == "8.4"))];
            }
            default:
                return await Task.Run(() =>
                {
                    var versions = d.PackageManager switch
                    {
                        "apt" => AptVersions("nginx"),
                        "dnf" => DnfVersions("nginx"),
                        _     => PacmanVersion("nginx") is { } v ? [v] : [],
                    };
                    return (IReadOnlyList<InfraVersion>)[.. versions.Select((v, i) => new InfraVersion(v, d.PackageManager, i == 0))];
                }, ct);
        }
    }

    // -- Install / remove -----------------------------------------------------------------

    public async Task InstallAsync(InfraComponent c, string version, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct))
            throw new InvalidOperationException("Another installation is running. Wait for it to finish.");
        try
        {
            switch (c)
            {
                case InfraComponent.MySql: await InstallMySqlAsync(version, ct); break;
                case InfraComponent.Nginx: await InstallNginxAsync(version, ct); break;
                default:                   await InstallPhpAsync(version, ct);   break;
            }
            Report(c, false, $"{Name(c)} {InstalledVersion(c) ?? version} is installed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogError(ex, "Installing {Component} {Version} failed", c, version);
            Report(c, false, ex.Message);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task InstallMySqlAsync(string version, CancellationToken ct)
    {
        if (ExistingDatabaseServer() is { } existing)
            throw new InvalidOperationException(
                $"{existing.Label} is already installed on this machine. Trion uses it and does not install MySQL over it.");
        var d = D;
        var before = InstalledVersion(InfraComponent.MySql);
        if (before is not null && IsOlderSeries(version, before))
            throw new InvalidOperationException(
                $"MySQL {version} cannot use data written by MySQL {before}. Remove MySQL and its data (/var/lib/mysql) first to go back.");

        if (d.IsPacman)
        {
            Report(InfraComponent.MySql, true, $"Downloading and installing MySQL {version} (Oracle generic build)...");
            await AgentAsync(new PackageCommand("mysql-portable", [], Series: version, EnableServices: ["mysqld"]), ct);
        }
        else
        {
            Report(InfraComponent.MySql, true, $"Adding Oracle's MySQL {version} repository...");
            await AgentAsync(new PackageCommand("add-repo", [], Repo: "mysql", Series: version), ct);
            Report(InfraComponent.MySql, true, $"Installing MySQL {version} with {d.PackageManager} (this can take a few minutes)...");
            var package = d.IsApt ? "mysql-server" : "mysql-community-server";
            await AgentAsync(new PackageCommand("install", [new(package, null)], EnableServices: [d.IsApt ? "mysql" : "mysqld"]), ct);
        }

        // A first install gets a root password (stored like on Windows) for the repack databases
        if (before is null || string.IsNullOrEmpty(_settings.MySqlAdminPassword))
        {
            Report(InfraComponent.MySql, true, "Securing MySQL (root password)...");
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            await AgentAsync(new PackageCommand("secure-mysql", [], AdminPassword: password), ct);
            _settings.MySqlAdminPassword = password;
            _settings.DBInstalled        = true;
            _settings.Save();
        }
        await ApplyDatabaseConfigAsync(ct);
    }

    private async Task InstallNginxAsync(string version, CancellationToken ct)
    {
        var d = D;
        Report(InfraComponent.Nginx, true, $"Installing nginx {version} with {d.PackageManager}...");
        // A repository version can only be pinned with apt and dnf
        await AgentAsync(new PackageCommand("install", [new("nginx", d.IsPacman ? null : version)], EnableServices: ["nginx"]), ct);
        await ApplyWebConfigAsync(ct);
    }

    private async Task InstallPhpAsync(string line, CancellationToken ct)
    {
        var d = D;
        var exts = _settings.Tuning.PhpExtensions;
        if (d.IsPacman)
        {
            Report(InfraComponent.Php, true, "Installing PHP with pacman...");
            await AgentAsync(new PackageCommand("install", [.. new[] { "php", "php-fpm" }.Concat(ExtensionPackages(d, exts, null)).Select(p => new PackageSpec(p, null))],
                EnableServices: ["php-fpm"]), ct);
        }
        else
        {
            if (!PhpRepoPresent(d))
            {
                Report(InfraComponent.Php, true, d.Family switch
                {
                    "debian" => "Adding the packages.sury.org PHP repository...",
                    "ubuntu" => "Adding the ondrej/php PPA...",
                    _        => "Adding the Remi repository (and EPEL)...",
                });
                await AgentAsync(new PackageCommand("add-repo", [], Repo: "php"), ct);
            }
            Report(InfraComponent.Php, true, $"Installing PHP {line} with {d.PackageManager}...");
            var (fpm, unit) = d.IsApt ? ($"php{line}-fpm", $"php{line}-fpm") : ($"php{Compact(line)}-php-fpm", $"php{Compact(line)}-php-fpm");
            await AgentAsync(new PackageCommand("install",
                [.. new[] { fpm }.Concat(ExtensionPackages(d, exts, line)).Select(p => new PackageSpec(p, null))],
                Repo: d.IsDnf ? "remi" : null, EnableServices: [unit]), ct);
        }
        await ApplyPhpConfigAsync(ct);
        await ApplyWebConfigAsync(ct);   // nginx points at the new PHP-FPM socket
    }

    public async Task RemoveAsync(InfraComponent c, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct))
            throw new InvalidOperationException("Another installation is running. Wait for it to finish.");
        try
        {
            Report(c, true, $"Removing {Name(c)}...");
            var d = D;
            string[] packages = c switch
            {
                InfraComponent.MySql when d.IsPacman => ["mysql-portable"],
                InfraComponent.MySql => d.IsApt ? ["mysql-server", "mysql-community-server"] : ["mysql-community-server"],
                InfraComponent.Nginx => ["nginx"],
                _ => InstalledPhp() is { } p ? [p.Package] : [],
            };
            packages = c == InfraComponent.MySql && !d.IsPacman ? [.. packages.Where(p => PackageVersion(p) is not null)] : packages;
            if (packages.Length == 0) { Report(c, false, $"{Name(c)} is not installed."); return; }

            await AgentAsync(new PackageCommand("remove", [.. packages.Select(p => new PackageSpec(p, null))]), ct);
            Report(c, false, c == InfraComponent.MySql
                ? "MySQL was removed. Its data stays in /var/lib/mysql."
                : $"{Name(c)} was removed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Report(c, false, ex.Message);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StartAsync(InfraComponent c, CancellationToken ct)
    {
        if (ServiceName(c) is { } svc && !await _agent.StartServiceAsync(svc, ct))
            throw new InvalidOperationException($"{svc} did not start.");
    }

    public async Task StopAsync(InfraComponent c, CancellationToken ct)
    {
        if (ServiceName(c) is { } svc && !await _agent.StopServiceAsync(svc, ct))
            throw new InvalidOperationException($"{svc} did not stop.");
    }

    public async Task RestartAsync(InfraComponent c, CancellationToken ct)
    {
        if (ServiceName(c) is { } svc && !await _agent.RestartServiceAsync(svc, ct))
            throw new InvalidOperationException($"{svc} did not restart.");
    }

    // -- Configuration --------------------------------------------------------------------

    public Task ApplyDatabaseConfigAsync(CancellationToken ct) =>
        InstalledVersion(InfraComponent.MySql) is null ? Task.CompletedTask : WriteConfigAsync("mysql", ct);

    public async Task ApplyPhpConfigAsync(CancellationToken ct)
    {
        var d = D;
        if (InstalledPhp() is not { } php) return;
        // Extensions are packages here; install the ones that are missing
        var missing = ExtensionPackages(d, _settings.Tuning.PhpExtensions, d.IsPacman ? null : php.Line)
            .Where(p => PackageVersion(p) is null).ToArray();
        if (missing.Length > 0)
            await AgentAsync(new PackageCommand("install", [.. missing.Select(p => new PackageSpec(p, null))], Repo: d.IsDnf ? "remi" : null), ct);
        await WriteConfigAsync("php", ct);
    }

    /// <summary>Rewrites /etc/nginx/conf.d/trion.conf (ports, names, HTTPS, PHP socket) and reloads nginx.</summary>
    public async Task ApplyWebConfigAsync(CancellationToken ct)
    {
        if (PackageVersion("nginx") is null) return;
        await WriteConfigAsync("nginx", ct);
    }

    private async Task WriteConfigAsync(string kind, CancellationToken ct)
    {
        var t = _settings.Tuning;
        var values = new InfraConfigValues(
            t.DbAllowRemote, t.DbMaxConnections, t.DbBufferPoolMb, t.DbMaxPacketMb,
            t.PhpMemoryLimitMb, t.PhpUploadMaxMb, t.PhpMaxExecutionSeconds, t.PhpTimeZone,
            t.NginxServerName, t.NginxClientMaxBodyMb, t.NginxGzip,
            _settings.WebServerPort, _settings.EnableHttps, _settings.HttpsPort, [.. t.PhpExtensions],
            t.GameSiteReady ? t.GameSiteUpstream : null, t.GameSiteReady ? t.GameSiteKey : null,
            t.NginxSite, t.PhpIni, t.GameSiteReady ? t.GameSiteActivePrefix : null);
        var resp = await _agent.WriteInfraConfigAsync(new InfraConfigCommand(kind, values, null, null), ct)
            ?? throw new InvalidOperationException("Trion Agent is not reachable. Is trion-agent.service running?");
        if (!resp.Success) throw new InvalidOperationException(resp.Output);
    }

    private async Task AgentAsync(PackageCommand cmd, CancellationToken ct)
    {
        var resp = await _agent.RunPackageCommandAsync(cmd, ct)
            ?? throw new InvalidOperationException("Trion Agent is not reachable. Is trion-agent.service running?");
        if (!resp.Success)
            throw new InvalidOperationException($"{cmd.Action} failed (exit {resp.ExitCode}): {LastLines(resp.Output)}");
    }

    // -- Package queries ------------------------------------------------------------------

    /// <param name="UpstreamNumbering">The version is PHP's own release number (Sury/ondrej, Remi, Arch,
    /// Fedora). Debian, Ubuntu and RHEL patch their own PHP packages without changing it.</param>
    private sealed record PhpInstall(string Line, string Version, string Package, string Unit, bool UpstreamNumbering = true);

    /// <summary>
    /// The installed PHP version when it can be compared with PHP's releases (see
    /// <see cref="PhpInstall.UpstreamNumbering"/>), else null: a distribution's own package keeps
    /// its old number when it is patched, so it can't be judged by the number.
    /// </summary>
    public string? ComparablePhpVersion() => InstalledPhp() is { UpstreamNumbering: true } php ? php.Version : null;

    /// <summary>The newest installed PHP-FPM.</summary>
    private static PhpInstall? InstalledPhp()
    {
        var d = D;
        if (d.IsPacman)
            return PacmanInstalled("php-fpm") is { } v ? new PhpInstall(MinorOf(v), Upstream(v)!, "php-fpm", "php-fpm") : null;

        if (d.IsApt)
        {
            return Run("/usr/bin/dpkg-query", ["-W", "-f=${Package} ${Status} ${Version}\n", "php*-fpm"]).Output
                .Split('\n').Select(l => DpkgPhp().Match(l)).Where(m => m.Success)
                .Select(m => new PhpInstall(m.Groups[1].Value, Upstream(m.Groups[2].Value)!, $"php{m.Groups[1].Value}-fpm", $"php{m.Groups[1].Value}-fpm",
                    UpstreamNumbering: m.Groups[2].Value.Contains("sury", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(p => Version.Parse(p.Line)).FirstOrDefault();
        }

        // Remi's side-by-side packages first, then the distribution's php-fpm
        var remi = Run("/usr/bin/rpm", ["-qa", "--qf", "%{NAME} %{VERSION}\n", "php*-php-fpm"]).Output
            .Split('\n').Select(l => RemiPhp().Match(l)).Where(m => m.Success)
            .Select(m => new PhpInstall($"{m.Groups[1].Value[0]}.{m.Groups[1].Value[1..]}", m.Groups[2].Value,
                $"php{m.Groups[1].Value}-php-fpm", $"php{m.Groups[1].Value}-php-fpm"))
            .OrderByDescending(p => Version.Parse(p.Line)).FirstOrDefault();
        if (remi is not null) return remi;
        return PackageVersion("php-fpm") is { } own
            ? new PhpInstall(MinorOf(own), Upstream(own)!, "php-fpm", "php-fpm", UpstreamNumbering: d.Family == "fedora")
            : null;
    }

    private static bool PhpRepoPresent(LinuxDistro d) => d.Family switch
    {
        "debian" => File.Exists("/etc/apt/sources.list.d/sury-php.list"),
        "ubuntu" => File.Exists("/etc/apt/sources.list.d/ondrej-php.list"),
        _        => File.Exists("/etc/yum.repos.d/remi.repo") || File.Exists("/etc/yum.repos.d/remi-safe.repo"),
    };

    /// <summary>The packages that provide these PHP extensions (the rest ship with PHP itself).</summary>
    private static IEnumerable<string> ExtensionPackages(LinuxDistro d, IEnumerable<string> extensions, string? line)
    {
        Dictionary<string, string> map = d.Family switch
        {
            "arch" => new() { ["gd"] = "php-gd", ["intl"] = "php-intl", ["sodium"] = "php-sodium", ["xsl"] = "php-xsl" },
            "debian" or "ubuntu" => new()
            {
                ["mysqli"] = "mysql", ["pdo_mysql"] = "mysql", ["mbstring"] = "mbstring", ["curl"] = "curl", ["gd"] = "gd",
                ["intl"] = "intl", ["zip"] = "zip", ["soap"] = "soap", ["bcmath"] = "bcmath", ["xsl"] = "xml",
            },
            _ => new()
            {
                ["mysqli"] = "mysqlnd", ["pdo_mysql"] = "mysqlnd", ["mbstring"] = "mbstring", ["gd"] = "gd", ["intl"] = "intl",
                ["zip"] = "pecl-zip", ["soap"] = "soap", ["bcmath"] = "bcmath", ["xsl"] = "xml", ["sodium"] = "sodium",
            },
        };
        var parts = extensions.Where(map.ContainsKey).Select(e => map[e]).Distinct();
        return d.Family switch
        {
            "arch"               => parts,
            "debian" or "ubuntu" => parts.Select(p => $"php{line}-{p}"),
            _                    => parts.Select(p => line is null ? $"php-{p}" : $"php{Compact(line)}-php-{p}"),
        };
    }

    private static string? FirstInstalled(string[] packages) => packages.Select(PackageVersion).FirstOrDefault(v => v is not null);

    private static string? PackageVersion(string package)
    {
        var d = D;
        if (d.IsApt)
        {
            var r = Run("/usr/bin/dpkg-query", ["-W", "-f=${Status}|${Version}", package]);
            var parts = r.Output.Split('|');
            return r.ExitCode == 0 && parts.Length == 2 && parts[0].EndsWith(" installed", StringComparison.Ordinal) ? parts[1].Trim() : null;
        }
        if (d.IsDnf)
        {
            var rpm = Run("/usr/bin/rpm", ["-q", "--qf", "%{VERSION}-%{RELEASE}", package]);
            return rpm.ExitCode == 0 ? rpm.Output.Trim() : null;
        }
        return PacmanInstalled(package);
    }

    private static string? PacmanInstalled(string package)
    {
        var r = Run("/usr/bin/pacman", ["-Q", package]);
        var parts = r.Output.Trim().Split(' ');
        return r.ExitCode == 0 && parts.Length == 2 ? parts[1] : null;
    }

    private static string? PacmanVersion(string package)
    {
        var m = PacmanSiVersion().Match(Run("/usr/bin/pacman", ["-Si", package]).Output);
        return m.Success ? Upstream(m.Groups[1].Value) : null;
    }

    // Newest first, one build per upstream version: the release pocket's "1.24.0-2ubuntu7" next to the
    // update "1.24.0-2ubuntu7.19" is the same nginx without its security fixes, and apt cannot even
    // install it (it needs nginx-common of that exact build while the newer one is what apt picks)
    private static List<string> AptVersions(string package) =>
        Run("/usr/bin/apt-cache", ["madison", package]).Output.Split('\n')
            .Select(l => l.Split('|')).Where(p => p.Length >= 2).Select(p => p[1].Trim())
            .Where(v => v.Length > 0).DistinctBy(Upstream).ToList();

    private static List<string> DnfVersions(string package) =>
        Run("/usr/bin/dnf", ["--showduplicates", "list", "--available", "-q", package]).Output.Split('\n')
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length >= 2 && p[0].StartsWith(package + ".", StringComparison.Ordinal))
            .Select(p => p[1]).Reverse().DistinctBy(Upstream).ToList();

    private static (int ExitCode, string Output) Run(string exe, string[] args)
    {
        if (!File.Exists(exe)) return (-1, "");
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["LC_ALL"] = "C";
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error  = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30_000)) { try { p.Kill(true); } catch { } return (-1, ""); }
            return (p.ExitCode, output.Result + error.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, "");
        }
    }

    private static string? Probe(string exe, string arg, Regex pattern)
    {
        var m = pattern.Match(Run(exe, [arg]).Output);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>"1:8.0.39-0ubuntu0.24.04.2" → "8.0.39".</summary>
    private static string? Upstream(string? packageVersion) =>
        packageVersion is null ? null : UpstreamPart().Match(packageVersion) is { Success: true } m ? m.Groups[1].Value : packageVersion;

    private static string MinorOf(string version) => string.Join('.', (Upstream(version) ?? version).Split('.').Take(2));

    private static string Compact(string line) => line.Replace(".", "");

    /// <summary>True when <paramref name="target"/> (a series or version) is older than the installed version's series.</summary>
    private static bool IsOlderSeries(string target, string installed)
    {
        if (!Version.TryParse(MinorOf(installed), out var have)) return false;
        if (target == "innovation") return false;
        return Version.TryParse(MinorOf(target), out var want) && want < have;
    }

    private void Report(InfraComponent c, bool busy, string message)
    {
        _state[c] = (busy, message);
        Changed?.Invoke(c);
    }

    private static string LastLines(string output) =>
        string.Join(" ", output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(3).Select(l => l.Trim()));

    private static string Name(InfraComponent c) => c switch
    {
        InfraComponent.MySql => "MySQL",
        InfraComponent.Nginx => "nginx",
        _                    => "PHP",
    };

    [GeneratedRegex(@"^php(\d+\.\d+)-fpm install ok installed (\S+)")]
    private static partial Regex DpkgPhp();

    [GeneratedRegex(@"^php(\d{2})-php-fpm (\S+)")]
    private static partial Regex RemiPhp();

    [GeneratedRegex(@"Ver (\d+\.\d+\.\d+)")]
    private static partial Regex MySqlVer();

    [GeneratedRegex(@"(?m)^Version\s*:\s*(\S+)")]
    private static partial Regex PacmanSiVersion();

    [GeneratedRegex(@"^(?:\d+:)?(\d+\.\d+(?:\.\d+)?)")]
    private static partial Regex UpstreamPart();
}

/// <summary>Linux: the certificate lives in /etc/trion/ssl (written by Trion.Agent), challenges in /var/lib/trion/acme.</summary>
public sealed class LinuxCertificateStore(IInfraSettings settings, IAgentClient agent, LinuxInfraBackend backend) : ICertificateStore
{
    private const string AcmeDir = "/var/lib/trion/acme/.well-known/acme-challenge";

    public int    HttpPort       => settings.WebServerPort > 0 ? settings.WebServerPort : 80;
    public string AccountKeyPath => "/var/lib/trion/letsencrypt-account.pem";

    public string? ReadCertificatePem() =>
        File.Exists("/etc/trion/ssl/cert.pem") ? File.ReadAllText("/etc/trion/ssl/cert.pem") : null;

    public async Task WriteAsync(string certificatePem, string privateKeyPem, CancellationToken ct)
    {
        var resp = await agent.WriteInfraConfigAsync(new InfraConfigCommand("tls", null, certificatePem, privateKeyPem), ct)
            ?? throw new InvalidOperationException("Trion Agent is not reachable.");
        if (!resp.Success) throw new InvalidOperationException(resp.Output);
    }

    public async Task WriteChallengeAsync(string token, string content, CancellationToken ct)
    {
        Directory.CreateDirectory(AcmeDir);
        await File.WriteAllTextAsync(Path.Combine(AcmeDir, token), content, ct);
    }

    public Task RemoveChallengeAsync(string token, CancellationToken ct)
    {
        var file = Path.Combine(AcmeDir, token);
        if (File.Exists(file)) File.Delete(file);
        return Task.CompletedTask;
    }

    public async Task ApplyAsync(CancellationToken ct)
    {
        settings.EnableHttps = true;
        settings.Save();
        await backend.ApplyWebConfigAsync(ct);
    }
}
