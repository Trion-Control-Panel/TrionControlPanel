using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Trion.Core.Agent;
using Trion.Core.Infrastructure;
using Trion.Plugins.Sdk.Platform;
using Trion.Core.Logging;

namespace Trion.Agent.Handlers;

/// <summary>
/// Linux: installs and removes MySQL, nginx and PHP, adds the repositories they come from,
/// and writes their Trion configuration (Settings → Infrastructure in Trion Control Panel).
/// Supports Debian, Ubuntu, Fedora, the RHEL family and Arch (<see cref="LinuxDistro"/>):
/// - MySQL from Oracle's own repositories (APT for Debian/Ubuntu, YUM for Fedora/RHEL) in
///   the chosen series; Arch has none, so Oracle's generic Linux build under /opt/mysql.
/// - PHP from Sury (Debian), the ondrej PPA (Ubuntu) or Remi (Fedora/RHEL, side-by-side
///   "phpXY-php-*" packages); Arch's own php.
/// - nginx from the distribution.
///
/// Security: package names come from a fixed list (<see cref="AllowedPackage"/>), versions
/// must be plain version strings, repositories and their keys are fixed addresses built
/// here from the detected distribution, and configuration is rendered here from typed
/// values; the only text taken over is a PEM certificate/key pair after checking it.
///
/// The agent's own unit is sandboxed (ProtectSystem=strict), so privileged steps run as
/// transient units through systemd-run (PID 1 starts them as root) and the agent waits.
/// </summary>
public sealed partial class InfraPackageHandler
{
    private const string SystemdRun = "/usr/bin/systemd-run";
    private const string AcmeRoot   = "/var/lib/trion/acme";
    private const string WebRoot    = "/var/www/trion";
    private const string TlsDir     = "/etc/trion/ssl";
    // Oracle's MySQL signing key (B7B3B788A8D3785C). Oracle extends its expiry under a new file
    // name and leaves the old file expired: -2023 ran out on 2025-10-22 (apt: EXPKEYSIG), -2025
    // is the same key valid until 2027-10-23. Check https://repo.mysql.com/ before then.
    private const string MySqlKey   = "https://repo.mysql.com/RPM-GPG-KEY-mysql-2025";
    private const string PortableMySql = "/opt/mysql";

    private static readonly TimeSpan PackageTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan StepTimeout    = TimeSpan.FromMinutes(2);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };

    private readonly ILogger _log;
    private readonly LinuxDistro? _distro = LinuxDistro.Current;

    public InfraPackageHandler(TrionLogger trionLogger) =>
        _log = trionLogger.CreateLogger(nameof(InfraPackageHandler));

    // -- Packages ------------------------------------------------------------------------

    public async Task<PackageResponse> HandleAsync(PackageCommand cmd, CancellationToken ct)
    {
        if (_distro is not { } d)
            return new PackageResponse(false, -1, "This Linux distribution is not supported (Debian, Ubuntu, Fedora, RHEL family, Arch).");
        if (Validate(cmd, d, out var specs) is { } error)
            return new PackageResponse(false, -1, error);

        try
        {
            (int ExitCode, string Output) r = cmd.Action switch
            {
                "refresh"        => await RefreshAsync(d, ct),
                "install"        => await InstallAsync(d, specs, cmd.Repo, ct),
                "remove"         => await RemoveAsync(d, specs, ct),
                "add-repo"       => await AddRepoAsync(d, cmd.Repo!, cmd.Series, ct),
                "mysql-portable" => await InstallPortableMySqlAsync(cmd.Series!, ct),
                "secure-mysql"   => await SecureMySqlAsync(cmd.AdminPassword!, ct),
                "mysql-admin"    => await CreateTrionAdminAsync(cmd.AdminPassword!, ct),
                "enable"         => (0, ""),
                _                => (-1, "Unknown action."),
            };
            if (r.ExitCode == 0 && cmd.EnableServices is { Length: > 0 } units)
            {
                foreach (var u in units)
                {
                    var e = await RunPrivilegedAsync(["/usr/bin/systemctl", "enable", "--now", u], null, StepTimeout, ct);
                    if (e.ExitCode != 0) r = (e.ExitCode, r.Output + e.Output);
                }
            }
            _log.LogInformation("{Action} {Repo}{Series} {Packages}: exit {Code}", cmd.Action, cmd.Repo, cmd.Series, string.Join(' ', specs), r.ExitCode);
            return new PackageResponse(r.ExitCode == 0, r.ExitCode, Tail(r.Output));
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            _log.LogWarning(ex, "{Action} failed", cmd.Action);
            return new PackageResponse(false, -1, ex.Message);
        }
    }

    /// <summary>
    /// Checks a request and turns its packages into package-manager arguments
    /// (apt name=version, dnf name-version, pacman name). Returns why it is refused, or null.
    /// </summary>
    public static string? Validate(PackageCommand cmd, LinuxDistro distro, out List<string> specs)
    {
        specs = [];
        switch (cmd.Action)
        {
            case "refresh":
                return null;
            case "add-repo":
                if (cmd.Repo == "mysql") return MySqlSeries().IsMatch(cmd.Series ?? "") ? null : "Unknown MySQL series.";
                return cmd.Repo == "php" ? null : "Unknown repository.";
            case "mysql-portable":
                return distro.IsPacman && PortableVersion().IsMatch(cmd.Series ?? "") ? null : "Bad MySQL version.";
            case "secure-mysql":
            case "mysql-admin":
                return PasswordRegex().IsMatch(cmd.AdminPassword ?? "") ? null : "Bad password.";
            case "enable":
                return cmd.EnableServices is { Length: > 0 } u && u.All(x => UnitRegex().IsMatch(x)) ? null : "Bad service name.";
            case "install" or "remove":
                break;
            default:
                return "Unknown action.";
        }

        if (cmd.Packages is not { Length: > 0 and <= 30 }) return "No packages given.";
        if (cmd.EnableServices is { } units && !units.All(x => UnitRegex().IsMatch(x))) return "Bad service name.";
        if (cmd.Repo is not (null or "remi")) return "Unknown repository.";
        foreach (var p in cmd.Packages)
        {
            if (!AllowedPackage().IsMatch(p.Name ?? ""))
                return $"Package not allowed: {p.Name}";
            if (p.Version is not null && !VersionRegex().IsMatch(p.Version))
                return $"Bad version for {p.Name}.";
            if (cmd.Action == "remove" || p.Version is null || distro.IsPacman) specs.Add(p.Name!);
            else specs.Add(distro.IsApt ? $"{p.Name}={p.Version}" : $"{p.Name}-{p.Version}");
        }
        return null;
    }

    private Task<(int ExitCode, string Output)> RefreshAsync(LinuxDistro d, CancellationToken ct) => d.PackageManager switch
    {
        "apt" => RunPrivilegedAsync(["/usr/bin/apt-get", "update", "-q"], null, PackageTimeout, ct, apt: true),
        "dnf" => RunPrivilegedAsync(["/usr/bin/dnf", "makecache", "-q"], null, PackageTimeout, ct),
        _     => RunPrivilegedAsync(["/usr/bin/pacman", "-Sy", "--noconfirm"], null, PackageTimeout, ct),
    };

    private async Task<(int ExitCode, string Output)> InstallAsync(LinuxDistro d, List<string> specs, string? repo, CancellationToken ct)
    {
        switch (d.PackageManager)
        {
            case "apt":
            {
                var update = await RefreshAsync(d, ct);
                if (update.ExitCode != 0) return update;
                return await RunPrivilegedAsync(
                    ["/usr/bin/apt-get", "install", "-y", "-q", "--no-install-recommends",
                     "-o", "Dpkg::Options::=--force-confdef", "-o", "Dpkg::Options::=--force-confold", .. specs],
                    null, PackageTimeout, ct, apt: true);
            }
            case "dnf":
                // Fedora keeps Remi's side-by-side PHP packages in its "remi" repository
                string[] extra = repo == "remi" && d.Family == "fedora" ? ["--enablerepo=remi"] : [];
                return await RunPrivilegedAsync(["/usr/bin/dnf", "install", "-y", "-q", .. extra, .. specs], null, PackageTimeout, ct);
            default:
                return await RunPrivilegedAsync(["/usr/bin/pacman", "-S", "--noconfirm", "--needed", .. specs], null, PackageTimeout, ct);
        }
    }

    private Task<(int ExitCode, string Output)> RemoveAsync(LinuxDistro d, List<string> specs, CancellationToken ct)
    {
        if (specs.Contains("mysql-portable"))
            return RemovePortableMySqlAsync(ct);
        return d.PackageManager switch
        {
            "apt" => RunPrivilegedAsync(["/usr/bin/apt-get", "remove", "-y", "-q", .. specs], null, PackageTimeout, ct, apt: true),
            "dnf" => RunPrivilegedAsync(["/usr/bin/dnf", "remove", "-y", "-q", .. specs], null, PackageTimeout, ct),
            _     => RunPrivilegedAsync(["/usr/bin/pacman", "-R", "--noconfirm", .. specs], null, PackageTimeout, ct),
        };
    }

    // -- Repositories --------------------------------------------------------------------

    private async Task<(int ExitCode, string Output)> AddRepoAsync(LinuxDistro d, string repo, string? series, CancellationToken ct)
    {
        if (d.IsPacman) return (0, "Arch uses its own repositories.");
        if (repo == "mysql")
        {
            if (d.IsApt)
            {
                // Oracle's APT repository; the component selects the series
                var component = series switch { "8.0" => "mysql-8.0", "8.4" => "mysql-8.4-lts", "9.7" => "mysql-9.7-lts", _ => "mysql-innovation" };
                return await AddAptRepoAsync(d, "MySQL", "/etc/apt/keyrings/mysql.asc",
                    System.Text.Encoding.UTF8.GetBytes(await GetTextAsync(MySqlKey, ct)), "/etc/apt/sources.list.d/mysql.list",
                    $"deb [signed-by=/etc/apt/keyrings/mysql.asc] http://repo.mysql.com/apt/{d.Family}/ {d.Codename} {component} mysql-tools", ct);
            }
            // Oracle's YUM repository (EL / Fedora) for the series
            var dir = series switch { "8.0" => "mysql-8.0-community", "8.4" => "mysql-8.4-community", "9.7" => "mysql-9.7-community", _ => "mysql-innovation-community" };
            await WriteFileAsync("/etc/yum.repos.d/mysql-community.repo",
                "# Written by Trion (Settings > Infrastructure)\n[mysql-community]\n" +
                $"name=MySQL {series} Community\nbaseurl=http://repo.mysql.com/yum/{dir}/{d.YumOs}/$releasever/$basearch/\n" +
                $"enabled=1\ngpgcheck=1\ngpgkey={MySqlKey}\nmodule_hotfixes=1\n", "0644", ct);
            if (d.Family == "rhel" && d.Major == 8)
                await RunPrivilegedAsync(["/usr/bin/dnf", "module", "disable", "-y", "-q", "mysql"], null, StepTimeout, ct);
            return await RefreshAsync(d, ct);
        }

        // PHP: several versions side by side
        switch (d.Family)
        {
            case "debian":
                return await AddAptRepoAsync(d, "PHP (Sury)", "/etc/apt/keyrings/sury-php.gpg",
                    await GetBytesAsync("https://packages.sury.org/php/apt.gpg", ct), "/etc/apt/sources.list.d/sury-php.list",
                    $"deb [signed-by=/etc/apt/keyrings/sury-php.gpg] https://packages.sury.org/php/ {d.Codename} main", ct);
            case "ubuntu":
                return await AddAptRepoAsync(d, "PHP (ondrej PPA)", "/etc/apt/keyrings/ondrej-php.asc",
                    System.Text.Encoding.UTF8.GetBytes(await GetTextAsync(
                        "https://keyserver.ubuntu.com/pks/lookup?op=get&search=0x14AA40EC0831756756D7F66C4F4EA0AAE5267A6C", ct)),
                    "/etc/apt/sources.list.d/ondrej-php.list",
                    $"deb [signed-by=/etc/apt/keyrings/ondrej-php.asc] https://ppa.launchpadcontent.net/ondrej/php/ubuntu {d.Codename} main", ct);
            default:
            {
                // Remi needs EPEL on the RHEL family; both are installed from their release packages
                if (d.Family == "rhel")
                {
                    var epel = d.Id == "rhel"
                        ? $"https://dl.fedoraproject.org/pub/epel/epel-release-latest-{d.Major}.noarch.rpm"
                        : "epel-release";
                    var r1 = await RunPrivilegedAsync(["/usr/bin/dnf", "install", "-y", "-q", epel], null, PackageTimeout, ct);
                    if (r1.ExitCode != 0) return r1;
                }
                var remi = d.Family == "fedora"
                    ? $"https://rpms.remirepo.net/fedora/remi-release-{d.Major}.rpm"
                    : $"https://rpms.remirepo.net/enterprise/remi-release-{d.Major}.rpm";
                return await RunPrivilegedAsync(["/usr/bin/dnf", "install", "-y", "-q", remi], null, PackageTimeout, ct);
            }
        }
    }

    /// <summary>
    /// Writes an APT repository's key and list, then refreshes. When the refresh fails (an expired or wrong key, a
    /// codename the repository does not have) both files are removed again: a repository apt cannot verify makes
    /// every later "apt-get update" on the machine fail, not only Trion's.
    /// </summary>
    private async Task<(int ExitCode, string Output)> AddAptRepoAsync(
        LinuxDistro d, string name, string keyPath, byte[] key, string listPath, string line, CancellationToken ct)
    {
        await WriteFileAsync(keyPath, key, "0644", ct);
        await WriteFileAsync(listPath, $"# Written by Trion (Settings > Infrastructure)\n{line}\n", "0644", ct);
        var r = await RefreshAsync(d, ct);
        if (r.ExitCode == 0) return r;

        await RunPrivilegedAsync(["/usr/bin/rm", "-f", listPath, keyPath], null, StepTimeout, ct);
        return (r.ExitCode, $"The {name} repository could not be added, so it was removed again: {r.Output}");
    }

    // -- MySQL on Arch: Oracle's generic Linux build ----------------------------------------

    private async Task<(int ExitCode, string Output)> InstallPortableMySqlAsync(string version, CancellationToken ct)
    {
        var series = string.Join('.', version.Split('.').Take(2));
        var name   = $"mysql-{version}-linux-glibc2.28-x86_64";
        var url    = $"https://cdn.mysql.com/Downloads/MySQL-{series}/{name}.tar.xz";
        var tmp    = Path.Combine(Path.GetTempPath(), name + ".tar.xz");   // the agent's private /tmp
        var output = new StringBuilder();

        // libaio is needed by the generic build
        output.Append((await RunPrivilegedAsync(["/usr/bin/pacman", "-S", "--noconfirm", "--needed", "libaio", "numactl"], null, PackageTimeout, ct)).Output);

        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            if (!resp.IsSuccessStatusCode)
            {
                using var archived = await Http.GetAsync($"https://downloads.mysql.com/archives/get/p/23/file/{name}.tar.xz", HttpCompletionOption.ResponseHeadersRead, ct);
                archived.EnsureSuccessStatusCode();
                await using var a = File.Create(tmp);
                await (await archived.Content.ReadAsStreamAsync(ct)).CopyToAsync(a, ct);
            }
            else
            {
                await using var f = File.Create(tmp);
                await (await resp.Content.ReadAsStreamAsync(ct)).CopyToAsync(f, ct);
            }
        }

        try
        {
            var target = $"{PortableMySql}/{name}";
            List<string[]> steps =
            [
                ["/usr/bin/install", "-d", "-m", "0755", PortableMySql],
                ["/usr/bin/tar", "-xJf", "/dev/stdin", "-C", PortableMySql],
                ["/usr/bin/ln", "-sfn", target, $"{PortableMySql}/current"],
                ["/usr/bin/sh", "-c", "id mysql >/dev/null 2>&1 || /usr/bin/useradd -r -s /usr/bin/nologin -d /var/lib/mysql mysql"],
                ["/usr/bin/install", "-d", "-m", "0750", "-o", "mysql", "-g", "mysql", "/var/lib/mysql"],
                ["/usr/bin/install", "-d", "-m", "0755", "/etc/mysql/conf.d"],
            ];
            foreach (var step in steps)
            {
                // The archive goes in through stdin, so the root step never reads a path the agent chose
                var stdin = step[1] == "-xJf" ? await File.ReadAllBytesAsync(tmp, ct) : null;
                var r = await RunPrivilegedAsync(step, stdin, PackageTimeout, ct);
                output.Append(r.Output);
                if (r.ExitCode != 0) return (r.ExitCode, output.ToString());
            }

            await WriteFileAsync("/etc/mysql/my.cnf",
                "# Written by Trion (Settings > Infrastructure)\n[mysqld]\nuser=mysql\nbasedir=/opt/mysql/current\ndatadir=/var/lib/mysql\n" +
                "socket=/run/mysqld/mysqld.sock\npid-file=/run/mysqld/mysqld.pid\n\n[client]\nsocket=/run/mysqld/mysqld.sock\n\n!includedir /etc/mysql/conf.d/\n",
                "0644", ct);
            await WriteFileAsync("/etc/systemd/system/mysqld.service",
                "# Written by Trion (Settings > Infrastructure)\n[Unit]\nDescription=MySQL Server (Oracle generic build, managed by Trion)\nAfter=network.target\n\n" +
                "[Service]\nType=notify\nUser=mysql\nGroup=mysql\nRuntimeDirectory=mysqld\nRuntimeDirectoryMode=0755\n" +
                "ExecStart=/opt/mysql/current/bin/mysqld --defaults-file=/etc/mysql/my.cnf\nLimitNOFILE=10000\nTimeoutSec=300\nRestart=on-failure\n\n" +
                "[Install]\nWantedBy=multi-user.target\n", "0644", ct);

            // Only a new data directory is initialised; an upgrade keeps it (mysqld upgrades it on start)
            if (!Directory.Exists("/var/lib/mysql/mysql"))
            {
                var init = await RunPrivilegedAsync(["/opt/mysql/current/bin/mysqld", "--defaults-file=/etc/mysql/my.cnf", "--initialize-insecure", "--user=mysql"],
                    null, PackageTimeout, ct);
                output.Append(init.Output);
                if (init.ExitCode != 0) return (init.ExitCode, output.ToString());
            }
            await RunPrivilegedAsync(["/usr/bin/systemctl", "daemon-reload"], null, StepTimeout, ct);
            var start = await RunPrivilegedAsync(["/usr/bin/systemctl", "restart", "mysqld"], null, StepTimeout, ct);
            output.Append(start.Output);
            return (start.ExitCode, output.ToString());
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { }
        }
    }

    private async Task<(int ExitCode, string Output)> RemovePortableMySqlAsync(CancellationToken ct)
    {
        await RunPrivilegedAsync(["/usr/bin/systemctl", "disable", "--now", "mysqld"], null, StepTimeout, ct);
        await RunPrivilegedAsync(["/usr/bin/rm", "-f", "/etc/systemd/system/mysqld.service", $"{PortableMySql}/current"], null, StepTimeout, ct);
        await RunPrivilegedAsync(["/usr/bin/systemctl", "daemon-reload"], null, StepTimeout, ct);
        // The program folders go; /var/lib/mysql (the data) stays, like a package removal
        foreach (var dir in Directory.Exists(PortableMySql) ? Directory.GetDirectories(PortableMySql, "mysql-*-linux-*") : [])
            await RunPrivilegedAsync(["/usr/bin/rm", "-rf", dir], null, StepTimeout, ct);
        return (0, "Removed MySQL; the data in /var/lib/mysql stays.");
    }

    /// <summary>
    /// Gives root a password so Trion can create the repack databases (like on Windows).
    /// A fresh install lets the OS root user in through the socket, or has an empty password,
    /// or (Oracle RPMs) logs a temporary one; whichever works is used once.
    /// </summary>
    private async Task<(int ExitCode, string Output)> SecureMySqlAsync(string password, CancellationToken ct)
    {
        var sql = $"ALTER USER 'root'@'localhost' IDENTIFIED BY '{password}'; " +
                  $"CREATE USER IF NOT EXISTS 'root'@'127.0.0.1' IDENTIFIED BY '{password}'; " +
                  "GRANT ALL PRIVILEGES ON *.* TO 'root'@'127.0.0.1' WITH GRANT OPTION; FLUSH PRIVILEGES;";
        var client = File.Exists("/opt/mysql/current/bin/mysql") ? "/opt/mysql/current/bin/mysql" : "/usr/bin/mysql";

        // 1. socket / empty password
        var r = await RunPrivilegedAsync([client, "-u", "root", "--batch"], Encoding.UTF8.GetBytes(sql), StepTimeout, ct);
        if (r.ExitCode == 0) return (0, "root password set.");

        // 2. Oracle's RPM writes a temporary root password into the log on first start
        foreach (var log in new[] { "/var/log/mysqld.log", "/var/log/mysql/error.log" })
        {
            if (!File.Exists(log)) continue;
            var temp = TempPassword().Matches(await File.ReadAllTextAsync(log, ct)).LastOrDefault()?.Groups[1].Value;
            if (temp is null) continue;
            // Through a private option file, never the command line (visible in ps)
            var opt = $"[client]\nuser=root\npassword=\"{temp.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"\n";
            await WriteFileAsync("/root/.trion-mysql.cnf", opt, "0600", ct);
            try
            {
                r = await RunPrivilegedAsync([client, "--defaults-extra-file=/root/.trion-mysql.cnf", "--connect-expired-password", "--batch"],
                    Encoding.UTF8.GetBytes(sql), StepTimeout, ct);
            }
            finally
            {
                await RunPrivilegedAsync(["/usr/bin/rm", "-f", "/root/.trion-mysql.cnf"], null, StepTimeout, ct);
            }
            if (r.ExitCode == 0) return (0, "root password set.");
        }
        return (r.ExitCode == 0 ? 1 : r.ExitCode, "Could not set the MySQL root password: " + r.Output);
    }

    private const string TrionAdminUser = MySqlLogins.TrionAdmin;

    /// <summary>
    /// A MySQL-compatible server Trion did not install (MariaDB, the distribution's MySQL someone else set up):
    /// Trion gets an administrator of its own, trion_admin on localhost and 127.0.0.1, for its settings database
    /// and the repacks' databases. Run as root through the server's socket, which MariaDB and Debian/Ubuntu's MySQL
    /// let the system's root user in through (unix_socket / auth_socket). Root's own login, every other user and
    /// the server's configuration stay as they are. Run again, it sets the password anew.
    /// </summary>
    private async Task<(int ExitCode, string Output)> CreateTrionAdminAsync(string password, CancellationToken ct)
    {
        var sql = string.Join(' ', new[] { "localhost", "127.0.0.1" }.Select(host =>
            $"CREATE USER IF NOT EXISTS '{TrionAdminUser}'@'{host}' IDENTIFIED BY '{password}'; " +
            $"ALTER USER '{TrionAdminUser}'@'{host}' IDENTIFIED BY '{password}'; " +
            $"GRANT ALL PRIVILEGES ON *.* TO '{TrionAdminUser}'@'{host}' WITH GRANT OPTION;")) + " FLUSH PRIVILEGES;";
        var client = new[] { "/usr/bin/mariadb", "/usr/bin/mysql", "/opt/mysql/current/bin/mysql" }.FirstOrDefault(File.Exists);
        if (client is null) return (1, "No mysql or mariadb client is installed.");

        var r = await RunPrivilegedAsync([client, "-u", "root", "--batch"], Encoding.UTF8.GetBytes(sql), StepTimeout, ct);
        return r.ExitCode == 0
            ? (0, $"{TrionAdminUser} is ready.")
            : (r.ExitCode, "The server does not let the system's root user in through its socket, so Trion cannot add its " +
                           "own login. Choose \"A server I already have\" and enter an administrator login instead. " + r.Output);
    }

    // -- Configuration -------------------------------------------------------------------

    public async Task<InfraConfigResponse> HandleAsync(InfraConfigCommand cmd, CancellationToken ct)
    {
        if (_distro is not { } d)
            return new InfraConfigResponse(false, "This Linux distribution is not supported.");
        try
        {
            return cmd.Kind switch
            {
                "mysql" when cmd.Values is { } v => await WriteMySqlAsync(d, v, ct),
                "php"   when cmd.Values is { } v => await WritePhpAsync(d, v, ct),
                "nginx" when cmd.Values is { } v => await WriteNginxAsync(d, v, ct),
                "tls"                            => await WriteTlsAsync(cmd.CertificatePem, cmd.PrivateKeyPem, ct),
                _                                => new InfraConfigResponse(false, "Unknown configuration."),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or CryptographicException)
        {
            _log.LogWarning(ex, "Writing {Kind} configuration failed", cmd.Kind);
            return new InfraConfigResponse(false, ex.Message);
        }
    }

    private async Task<InfraConfigResponse> WriteMySqlAsync(LinuxDistro d, InfraConfigValues v, CancellationToken ct)
    {
        var path = d.IsPacman ? "/etc/mysql/conf.d/zz-trion.cnf"
                 : d.IsApt    ? "/etc/mysql/mysql.conf.d/zz-trion.cnf"
                 :              "/etc/my.cnf.d/zz-trion.cnf";
        var ini = new StringBuilder("# Written by Trion (Settings > Infrastructure). Changes here are overwritten.\n[mysqld]\n");
        ini.Append($"bind-address = {(v.DbAllowRemote ? "0.0.0.0" : "127.0.0.1")}\n");
        if (v.DbMaxConnections > 0) ini.Append($"max_connections = {Math.Clamp(v.DbMaxConnections, 10, 100_000)}\n");
        if (v.DbBufferPoolMb > 0)   ini.Append($"innodb_buffer_pool_size = {Math.Clamp(v.DbBufferPoolMb, 128, 1_048_576)}M\n");
        ini.Append($"max_allowed_packet = {Math.Clamp(v.DbMaxPacketMb > 0 ? v.DbMaxPacketMb : 64, 1, 1024)}M\n");

        await WriteFileAsync(path, ini.ToString(), "0644", ct);
        return new InfraConfigResponse(true, $"Saved {path}. Restart MySQL to apply.");
    }

    private async Task<InfraConfigResponse> WritePhpAsync(LinuxDistro d, InfraConfigValues v, CancellationToken ct)
    {
        var tz  = TimeZoneRegex().IsMatch(v.PhpTimeZone ?? "") ? v.PhpTimeZone : "UTC";
        var up  = Math.Clamp(v.PhpUploadMaxMb > 0 ? v.PhpUploadMaxMb : 32, 1, 4096);
        var ini = new StringBuilder("; Written by Trion (Settings > Infrastructure). Changes here are overwritten.\n");
        ini.Append($"memory_limit = {Math.Clamp(v.PhpMemoryLimitMb > 0 ? v.PhpMemoryLimitMb : 128, 16, 16384)}M\n");
        ini.Append($"upload_max_filesize = {up}M\n");
        ini.Append($"max_execution_time = {Math.Clamp(v.PhpMaxExecutionSeconds, 0, 86400)}\n");
        ini.Append($"date.timezone = {tz}\n");
        // Errors, sessions, OPcache, other settings: every value checked again here (PhpIniConfig.Clean)
        foreach (var line in PhpIniConfig.Lines(v.PhpIni ?? new(), up)) ini.Append(line).Append('\n');

        // Arch builds most extensions as modules that php.ini leaves switched off
        if (d.IsPacman)
            foreach (var ext in (v.PhpExtensions ?? []).Where(e => ArchExtension().IsMatch(e) && File.Exists($"/usr/lib/php/modules/{e}.so")))
                ini.Append($"extension={ext}\n");

        var targets = PhpConfDirs(d).Select(dir => Path.Combine(dir, "99-trion.ini")).ToList();
        if (targets.Count == 0) return new InfraConfigResponse(false, "PHP-FPM is not installed.");
        foreach (var t in targets) await WriteFileAsync(t, ini.ToString(), "0644", ct);
        return new InfraConfigResponse(true, "Saved. Restart the web server to apply.");
    }

    private async Task<InfraConfigResponse> WriteNginxAsync(LinuxDistro d, InfraConfigValues v, CancellationToken ct)
    {
        const string path = "/etc/nginx/conf.d/trion.conf";
        var names  = string.Join(' ', (v.NginxServerName ?? "").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
                         .Where(n => HostRegex().IsMatch(n)).Take(20).DefaultIfEmpty("_"));
        var http   = v.HttpPort  is > 0 and <= 65535 ? v.HttpPort  : 80;
        var https  = v.HttpsPort is > 0 and <= 65535 ? v.HttpsPort : 443;
        var body   = Math.Clamp(v.NginxClientMaxBodyMb > 0 ? v.NginxClientMaxBodyMb : 32, 1, 4096);
        var tls    = v.EnableHttps && File.Exists($"{TlsDir}/cert.pem") && File.Exists($"{TlsDir}/key.pem");
        var socket = PhpFpmSocket(d);

        // A module's website: only a loopback address, a key of hex digits and a prefix of small letters, digits
        // and - ever reach the file (a Trion from before the prefix was a value sends none: "/gamesite")
        var prefix = v.SitePrefix ?? GameSiteProxy.DefaultPrefix;
        var site = GameSiteProxy.IsUpstream(v.SiteUpstream) && GameSiteProxy.IsKey(v.SiteKey) && GameSiteProxy.IsPrefix(prefix)
            ? GameSiteProxy.Locations(v.SiteUpstream!, v.SiteKey!, prefix, "    ") : null;
        // With the key in it the file is root's alone
        var mode = site is null ? "0644" : "0640";

        // Rewrites, headers, limits, forwarded paths: every value checked again here (NginxSiteConfig.Clean)
        var options = NginxSiteConfig.Clean(v.NginxSite);

        string Site(bool https) =>
            $"    root {WebRoot};\n" +
            NginxSiteConfig.ServerLevel(options, https, site is null ? "=404" : "@trion_gamesite", "    ") +
            (site ?? NginxSiteConfig.MainLocation(options, "    ")) +
            "    location ~ \\.php$ {\n" +
            "        include fastcgi_params;\n" +
            "        fastcgi_param SCRIPT_FILENAME $document_root$fastcgi_script_name;\n" +
            $"        fastcgi_pass unix:{socket};\n    }}\n";

        var conf = new StringBuilder("# Written by Trion (Settings > Infrastructure). Changes here are overwritten.\n");
        conf.Append(NginxSiteConfig.HttpLevel(options, ""));
        conf.Append($"server {{\n    listen {http};\n    server_name {names};\n    client_max_body_size {body}m;\n");
        conf.Append($"    gzip {(v.NginxGzip ? "on" : "off")};\n");
        conf.Append($"    location ^~ /.well-known/acme-challenge/ {{ root {AcmeRoot}; default_type text/plain; }}\n");
        conf.Append(tls ? "    location / { return 301 https://$host$request_uri; }\n" : Site(false));
        conf.Append("}\n");
        if (tls)
        {
            conf.Append($"server {{\n    listen {https} ssl;\n    server_name {names};\n    client_max_body_size {body}m;\n");
            conf.Append($"    ssl_certificate {TlsDir}/cert.pem;\n    ssl_certificate_key {TlsDir}/key.pem;\n");
            conf.Append("    ssl_protocols TLSv1.2 TLSv1.3;\n");
            conf.Append(Site(true));
            conf.Append("}\n");
        }

        // The ACME folder belongs to Trion Control Panel (user trion) and must be readable by nginx
        await RunPrivilegedAsync(["/usr/bin/install", "-d", "-m", "0755", "-o", "trion", "-g", "trion", "/var/lib/trion", AcmeRoot], null, StepTimeout, ct);
        await RunPrivilegedAsync(["/usr/bin/install", "-d", "-m", "0755", WebRoot, "/etc/nginx/conf.d"], null, StepTimeout, ct);
        if (d.IsPacman) await EnsureArchConfDAsync(ct);

        var previous = File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
        await WriteFileAsync(path, conf.ToString(), mode, ct);

        var test = await RunPrivilegedAsync(["/usr/sbin/nginx", "-t"], null, StepTimeout, ct);
        if (test.ExitCode != 0)
        {
            // Never leave nginx with a configuration it rejects
            if (previous is not null) await WriteFileAsync(path, previous, mode, ct);
            else await RunPrivilegedAsync(["/usr/bin/rm", "-f", path], null, StepTimeout, ct);
            return new InfraConfigResponse(false, "nginx rejected the configuration: " + Tail(test.Output));
        }
        await RunPrivilegedAsync(["/usr/bin/systemctl", "reload-or-restart", "nginx"], null, StepTimeout, ct);
        return new InfraConfigResponse(true, $"Saved {path} and reloaded nginx.");
    }

    /// <summary>Arch's nginx.conf does not read conf.d; add the include once, inside http { }.</summary>
    private async Task EnsureArchConfDAsync(CancellationToken ct)
    {
        const string main = "/etc/nginx/nginx.conf";
        if (!File.Exists(main)) return;
        var text = await File.ReadAllTextAsync(main, ct);
        if (text.Contains("conf.d/*.conf", StringComparison.Ordinal)) return;
        var http = HttpBlock().Match(text);
        if (!http.Success) return;
        await WriteFileAsync(main, text.Insert(http.Index + http.Length, "\n    include /etc/nginx/conf.d/*.conf;   # added by Trion\n"), "0644", ct);
    }

    private async Task<InfraConfigResponse> WriteTlsAsync(string? certPem, string? keyPem, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(certPem) || string.IsNullOrWhiteSpace(keyPem) || certPem.Length > 64_000 || keyPem.Length > 16_000)
            return new InfraConfigResponse(false, "Missing certificate or key.");
        // Throws when either is not PEM or the key does not belong to the certificate
        using (X509Certificate2.CreateFromPem(certPem, keyPem)) { }

        await RunPrivilegedAsync(["/usr/bin/install", "-d", "-m", "0755", TlsDir], null, StepTimeout, ct);
        await WriteFileAsync($"{TlsDir}/cert.pem", certPem.Trim() + "\n", "0644", ct);
        await WriteFileAsync($"{TlsDir}/key.pem",  keyPem.Trim() + "\n",  "0600", ct);
        return new InfraConfigResponse(true, "Certificate stored.");
    }

    // -- Paths per distribution ------------------------------------------------------------

    /// <summary>conf.d folders of every installed PHP-FPM.</summary>
    private static List<string> PhpConfDirs(LinuxDistro d)
    {
        var dirs = new List<string>();
        if (d.IsApt && Directory.Exists("/etc/php"))
            dirs.AddRange(Directory.GetDirectories("/etc/php")
                .Where(x => PhpLineDir().IsMatch(Path.GetFileName(x)))
                .Select(x => Path.Combine(x, "fpm", "conf.d")).Where(Directory.Exists));
        if (d.IsDnf)
        {
            if (Directory.Exists("/etc/opt/remi"))
                dirs.AddRange(Directory.GetDirectories("/etc/opt/remi", "php*").Select(x => Path.Combine(x, "php.d")).Where(Directory.Exists));
            if (File.Exists("/usr/sbin/php-fpm") && Directory.Exists("/etc/php.d")) dirs.Add("/etc/php.d");
        }
        if (d.IsPacman && Directory.Exists("/etc/php/conf.d")) dirs.Add("/etc/php/conf.d");
        return dirs;
    }

    /// <summary>The socket of the newest installed PHP-FPM.</summary>
    private static string PhpFpmSocket(LinuxDistro d)
    {
        if (d.IsPacman) return "/run/php-fpm/php-fpm.sock";
        if (d.IsApt)
        {
            var lines = Directory.Exists("/etc/php")
                ? Directory.GetDirectories("/etc/php").Select(Path.GetFileName).Where(n => n is not null && PhpLineDir().IsMatch(n))
                    .OrderByDescending(n => Version.Parse(n!)).ToList()
                : [];
            return lines.Count > 0 ? $"/run/php/php{lines[0]}-fpm.sock" : "/run/php/php-fpm.sock";
        }
        // Remi's side-by-side PHP (phpXY) before the distribution's own
        var remi = Directory.Exists("/etc/opt/remi")
            ? Directory.GetDirectories("/etc/opt/remi", "php*").Select(Path.GetFileName).OrderByDescending(n => n).FirstOrDefault()
            : null;
        return remi is not null ? $"/var/opt/remi/{remi}/run/php-fpm/www.sock" : "/run/php-fpm/www.sock";
    }

    // -- Helpers -------------------------------------------------------------------------

    private static async Task<string> GetTextAsync(string url, CancellationToken ct) => await Http.GetStringAsync(url, ct);

    private static async Task<byte[]> GetBytesAsync(string url, CancellationToken ct) => await Http.GetByteArrayAsync(url, ct);

    private Task WriteFileAsync(string path, string content, string mode, CancellationToken ct) =>
        WriteFileAsync(path, Encoding.UTF8.GetBytes(content), mode, ct);

    private async Task WriteFileAsync(string path, byte[] content, string mode, CancellationToken ct)
    {
        var r = await RunPrivilegedAsync(["/usr/bin/install", "-D", "-m", mode, "/dev/stdin", path], content, StepTimeout, ct);
        if (r.ExitCode != 0) throw new IOException($"Could not write {path}: {r.Output.Trim()}");
    }

    internal static async Task<(int ExitCode, string Output)> RunPrivilegedAsync(
        string[] argv, byte[]? stdin, TimeSpan timeout, CancellationToken ct, bool apt = false)
    {
        var psi = new ProcessStartInfo(SystemdRun)
        {
            UseShellExecute        = false,
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
        };
        foreach (var a in new[] { "--wait", "--pipe", "--collect", "--quiet", "--service-type=exec" }) psi.ArgumentList.Add(a);
        if (apt) psi.ArgumentList.Add("--setenv=DEBIAN_FRONTEND=noninteractive");
        psi.ArgumentList.Add("--");
        foreach (var a in argv) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("systemd-run could not be started.");
        if (stdin is not null) await p.StandardInput.BaseStream.WriteAsync(stdin, ct);
        p.StandardInput.Close();

        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return (-1, $"Timed out after {timeout.TotalMinutes:0} minute(s).");
        }
        return (p.ExitCode, await stdout + await stderr);
    }

    internal static string Tail(string s, int max = 4000) => s.Length <= max ? s : s[^max..];

    /// <summary>
    /// MySQL, nginx, PHP-FPM and extension packages: Debian/Ubuntu "phpX.Y-*", Remi "phpXY-php-*",
    /// RHEL/Fedora "php-*", Arch "php" / "php-*"; "mysql-portable" stands for the Arch build; the firewalls
    /// firewalld and ufw (Firewall module); fail2ban (Fail2ban module). Nothing else.
    /// </summary>
    [GeneratedRegex(@"^(mysql-server|mysql-client|mysql-community-server|mysql-community-client|community-mysql-server|mysql-portable|nginx|firewalld|ufw|fail2ban|php|php-fpm|" +
                    @"php(\d\.\d)?-(fpm|cli|common|mysql|mysqlnd|mbstring|curl|gd|intl|zip|xml|bcmath|soap|opcache|sodium|xsl)|" +
                    @"php\d{2}-php-(fpm|cli|common|mysqlnd|mbstring|gd|intl|pecl-zip|xml|bcmath|soap|opcache|sodium))$")]
    private static partial Regex AllowedPackage();

    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z.+~:_\-]{0,63}$")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"^(8\.0|8\.4|9\.7|innovation)$")]
    private static partial Regex MySqlSeries();

    [GeneratedRegex(@"^\d+\.\d+\.\d+$")]
    private static partial Regex PortableVersion();

    // Generated by Trion Control Panel: letters and digits only, so it is safe inside the SQL quotes
    [GeneratedRegex(@"^[A-Za-z0-9]{24,64}$")]
    private static partial Regex PasswordRegex();

    [GeneratedRegex(@"^(mysql|mysqld|nginx|php-fpm|php\d\.\d-fpm|php\d{2}-php-fpm)$")]
    private static partial Regex UnitRegex();

    [GeneratedRegex(@"^(mysqli|pdo_mysql|curl|gd|intl|zip|bcmath|exif|sodium|soap|xsl|iconv)$")]
    private static partial Regex ArchExtension();

    [GeneratedRegex(@"temporary password is generated for root@localhost: (\S+)")]
    private static partial Regex TempPassword();

    [GeneratedRegex(@"^[A-Za-z_]+(/[A-Za-z0-9_\-+]+)*$")]
    private static partial Regex TimeZoneRegex();

    [GeneratedRegex(@"^\d\.\d$")]
    private static partial Regex PhpLineDir();

    [GeneratedRegex(@"^(\*\.)?[A-Za-z0-9]([A-Za-z0-9\-\.]{0,251}[A-Za-z0-9])?$")]
    private static partial Regex HostRegex();

    [GeneratedRegex(@"(?m)^\s*http\s*\{")]
    private static partial Regex HttpBlock();
}
