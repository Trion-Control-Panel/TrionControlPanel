using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Trion.Core.Agent;
using Trion.Core.Logging;
using Trion.Plugins.Sdk.Platform;

namespace Trion.Agent.Handlers;

/// <summary>
/// Builds a WoW server from git on Linux for the Repack Builder module: AzerothCore, TrinityCore (every
/// branch: 3.3.5, wotlk_classic, cata_classic, master) and its forks (ArgusCore), CMaNGOS, vMaNGOS, AscEmu, or
/// another cmake project. "check" and "deps" look at and
/// install the build tools from a fixed package list. "start" runs <see cref="Script"/>, a fixed
/// script with a recipe per core, in a unit of its own (trion-build-&lt;id&gt;) as the system user
/// <see cref="GamesUser"/>, never root, sandboxed like the game servers (no access to Trion's keys,
/// settings or agent socket): clone the core (and AzerothCore's modules), cmake, make, make install,
/// write the .conf files, get the map data (AzerothCore's download, or extracted from a WoW client
/// folder for the others) and fill the databases. Every value is checked here (<see cref="Validate"/>):
/// https git addresses without a login, branches, module names, folders under /var/lib/trion, the
/// database login, the client folder. The servers built later run as that same user.
/// </summary>
public sealed partial class RepackBuildHandler
{
    public const string GamesUser   = "trion-games";
    public const string BuildsRoot  = "/var/lib/trion/builds";
    public const string RepacksRoot = "/var/lib/trion/repacks";
    private const string SystemdRun = "/usr/bin/systemd-run";
    private const string Systemctl  = "/usr/bin/systemctl";

    private static readonly TimeSpan PackageTimeout = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan StepTimeout    = TimeSpan.FromMinutes(2);

    private readonly ILogger      _log;
    private readonly LinuxDistro? _distro = LinuxDistro.Current;

    public RepackBuildHandler(TrionLogger trionLogger) =>
        _log = trionLogger.CreateLogger(nameof(RepackBuildHandler));

    public async Task<RepackBuildResponse> HandleAsync(RepackBuildCommand cmd, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            return new(false, "The repack builder runs on Linux only.");
        try
        {
            return cmd.Action switch
            {
                "check"  => await CheckAsync(ct),
                "deps"   => await DepsAsync(ct),
                "start"  => await StartAsync(cmd, ct),
                "status" => Status(cmd.BuildId),
                "cancel" => await CancelAsync(cmd.BuildId, ct),
                "remove" => await RemoveAsync(cmd.BuildId, cmd.InstallDir, ct),
                "config_list"  => await ConfigListAsync(cmd.InstallDir, ct),
                "config_read"  => await ConfigReadAsync(cmd.InstallDir, cmd.File, ct),
                "config_write" => await ConfigWriteAsync(cmd.InstallDir, cmd.File, cmd.Content, ct),
                _        => new(false, $"Unknown action '{cmd.Action}'."),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "repack_build {Action} failed", cmd.Action);
            return new(false, ex.Message);
        }
    }

    // -- Build tools ---------------------------------------------------------------------

    /// <summary>
    /// Every core's build tools, per package manager (AzerothCore's, TrinityCore's, CMaNGOS',
    /// vMaNGOS' and AscEmu's Linux guides together): compilers, cmake, the libraries, git, 7-Zip (TrinityCore's
    /// world database), the MySQL client library matching the server and, when missing, its client.
    /// </summary>
    /// <param name="distroMySqlLib">The distribution has Oracle's client library (Ubuntu's libmysqlclient-dev): AzerothCore needs it
    /// (MariaDB's lacks the SSL mode API), and every other core builds with it too, so it is taken next to a MariaDB server as well.</param>
    public static string[] BuildPackages(LinuxDistro d, bool mariaDb, bool oracleMySql, bool hasMySqlClient, bool distroMySqlLib = false) => d.IsApt
        ? ["git", "cmake", "make", "gcc", "g++", "clang", "libssl-dev", "libbz2-dev", "libreadline-dev", "libncurses-dev",
           "libboost-all-dev", "zlib1g-dev", "libcurl4-openssl-dev", "curl", "unzip", "p7zip-full", "gzip", "ca-certificates",
           .. mariaDb && !oracleMySql && !distroMySqlLib ? new[] { "libmariadb-dev", "libmariadb-dev-compat" } : ["libmysqlclient-dev"],
           .. hasMySqlClient ? Array.Empty<string>() : [mariaDb ? "mariadb-client" : "mysql-client"]]
        : ["git", "cmake", "make", "gcc", "gcc-c++", "clang", "openssl-devel", "bzip2-devel", "readline-devel", "ncurses-devel",
           "boost-devel", "zlib-devel", "libcurl-devel", "curl", "unzip", "p7zip", "p7zip-plugins", "gzip",
           mariaDb ? "mariadb-connector-c-devel" : oracleMySql ? "mysql-community-devel" : "community-mysql-devel",
           .. hasMySqlClient ? Array.Empty<string>() : [mariaDb ? "mariadb" : oracleMySql ? "mysql-community-client" : "community-mysql"]];

    /// <summary>
    /// Newer Clangs than a distribution's default, newest first: TrinityCore's cata_classic and master need Clang 19
    /// (or GCC 14), and Ubuntu 24.04's "clang" is 18. The newest of them the package manager offers is installed too,
    /// and the build script compiles with the newest clang-NN it finds.
    /// </summary>
    public static readonly string[] NewerClangs = ["clang-21", "clang-20", "clang-19"];

    private async Task<string[]?> PackagesAsync(CancellationToken ct)
    {
        if (_distro is not { } d || d.IsPacman) return null;
        var mariaDb     = File.Exists("/usr/sbin/mariadbd") || File.Exists("/usr/sbin/mysqld") && IsMariaDbBinary("/usr/sbin/mysqld");
        var oracleMySql = File.Exists("/etc/yum.repos.d/mysql-community.repo") || File.Exists("/etc/apt/sources.list.d/mysql.list");
        var client      = File.Exists("/usr/bin/mysql") || File.Exists("/usr/bin/mariadb");
        // A real libmysqlclient-dev (Ubuntu); on Debian it is only a name MariaDB's package provides
        var distroLib   = d.IsApt && mariaDb && await Run(["/usr/bin/apt-cache", "show", "--no-all-versions", "libmysqlclient-dev"], ct) is { Code: 0, Output.Length: > 0 };
        var packages    = BuildPackages(d, mariaDb, oracleMySql, client, distroLib);
        if (!d.IsApt) return packages;
        foreach (var clang in NewerClangs)
            if (await Run(["/usr/bin/apt-cache", "show", "--no-all-versions", clang], ct) is { Code: 0, Output.Length: > 0 })
                return [.. packages, clang];
        return packages;
    }

    private const string Unsupported = "The repack builder supports Debian, Ubuntu, Fedora and the RHEL family.";

    private async Task<RepackBuildResponse> CheckAsync(CancellationToken ct)
    {
        if (await PackagesAsync(ct) is not { } packages) return new(false, Unsupported);
        var result = new List<RepackBuildPackage>();
        foreach (var p in packages)
        {
            var (code, output) = _distro!.IsApt
                ? await Run(["/usr/bin/dpkg-query", "-W", "-f=${db:Status-Status}", p], ct)
                : await Run(["/usr/bin/rpm", "-q", "--whatprovides", p], ct);
            result.Add(new(p, code == 0 && (!_distro.IsApt || output.Trim() == "installed")));
        }
        result.Add(new(CompilerEntry, await NewEnoughCompilerAsync(ct)));
        var user = await Run(["/usr/bin/id", "-u", GamesUser], ct);
        result.Add(new($"user {GamesUser}", user.Code == 0));
        var missing = result.Count(r => !r.Installed);
        return new(true, missing == 0 ? "Every build tool is installed." : $"{missing} missing.", Packages: [.. result]);
    }

    private async Task<RepackBuildResponse> DepsAsync(CancellationToken ct)
    {
        if (await PackagesAsync(ct) is not { } packages) return new(false, Unsupported);
        var output = new StringBuilder();
        if (_distro!.IsApt)
        {
            output.Append((await InfraPackageHandler.RunPrivilegedAsync(["/usr/bin/apt-get", "update", "-q"], null, PackageTimeout, ct, apt: true)).Output);
            packages = await PackagesAsync(ct) ?? packages;   // a newer clang the fresh lists know
            var install = await InfraPackageHandler.RunPrivilegedAsync(
                ["/usr/bin/apt-get", "install", "-y", "-q", "--no-install-recommends", .. packages], null, PackageTimeout, ct, apt: true);
            output.Append(install.Output);
            if (install.ExitCode != 0) return new(false, InfraPackageHandler.Tail(output.ToString()));
        }
        else
        {
            var install = await InfraPackageHandler.RunPrivilegedAsync(["/usr/bin/dnf", "install", "-y", "-q", .. packages], null, PackageTimeout, ct);
            output.Append(install.Output);
            if (install.ExitCode != 0) return new(false, InfraPackageHandler.Tail(output.ToString()));
        }

        // A compiler new enough for TrinityCore's newer branches (Clang 19 or GCC 14), the newest there is
        if (!await NewEnoughCompilerAsync(ct) && await InstallNewerCompilerAsync(output, ct) is { } compilerError)
            return new(false, compilerError);

        if (await EnsureUserAsync(ct) is { } error) return new(false, error);
        return new(true, "Build tools installed.", Packages: (await CheckAsync(ct)).Packages);
    }

    public const string CompilerEntry = "clang 19 or gcc 14 (or newer)";

    /// <summary>The newest Clang or GCC this machine has, as a major version (0 for none): every clang-NN / gcc-NN and gcc-toolset.</summary>
    public static async Task<(int Clang, int Gcc)> CompilerVersionsAsync(CancellationToken ct)
    {
        static IEnumerable<string> Names(string dir, string prefix) =>
            Directory.Exists(dir) ? Directory.EnumerateFiles(dir, prefix + "*").Where(f => CompilerName().IsMatch(Path.GetFileName(f))) : [];
        var clang = 0; var gcc = 0;
        var candidates = new[] { "/usr/bin/clang", "/usr/bin/gcc" }.Where(File.Exists)
            .Concat(Names("/usr/bin", "clang-")).Concat(Names("/usr/bin", "gcc-"))
            .Concat(Directory.Exists("/opt/rh") ? Directory.EnumerateDirectories("/opt/rh", "gcc-toolset-*").Select(t => Path.Combine(t, "root/usr/bin/gcc")).Where(File.Exists) : []);
        foreach (var c in candidates)
        {
            var (code, output) = await Run([c, "--version"], ct);
            if (code != 0 || CompilerVersion().Match(output) is not { Success: true } m) continue;
            var major = int.Parse(m.Groups[1].Value);
            if (output.Contains("clang", StringComparison.OrdinalIgnoreCase)) clang = Math.Max(clang, major); else gcc = Math.Max(gcc, major);
        }
        return (clang, gcc);
    }

    private static async Task<bool> NewEnoughCompilerAsync(CancellationToken ct) =>
        await CompilerVersionsAsync(ct) is var (clang, gcc) && (clang >= 19 || gcc >= 14);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// Debian and Ubuntu without a Clang 19 of their own: LLVM's own repository (apt.llvm.org, signed with its key), its
    /// newest toolchain for this release. The RHEL family: gcc-toolset-14 from AppStream. Fedora's own clang is new enough.
    /// </summary>
    private async Task<string?> InstallNewerCompilerAsync(StringBuilder output, CancellationToken ct)
    {
        var d = _distro!;
        if (d.IsApt)
        {
            int? version = null;
            foreach (var v in new[] { 23, 22, 21, 20, 19 })
            {
                using var head = new HttpRequestMessage(HttpMethod.Head, $"https://apt.llvm.org/{d.Codename}/dists/llvm-toolchain-{d.Codename}-{v}/Release");
                try { using var r = await Http.SendAsync(head, ct); if (r.IsSuccessStatusCode) { version = v; break; } }
                catch (HttpRequestException) { }
            }
            if (version is not { } n) return $"No Clang 19 or newer for {d.Name}: neither the distribution nor apt.llvm.org has one.";
            var key = await Http.GetByteArrayAsync("https://apt.llvm.org/llvm-snapshot.gpg.key", ct);
            foreach (var (path, content) in new[]
            {
                ("/etc/apt/keyrings/llvm.asc", key),
                ("/etc/apt/sources.list.d/llvm.list", Encoding.UTF8.GetBytes(
                    $"# Written by Trion (Server Builder: a compiler new enough for TrinityCore)\n" +
                    $"deb [signed-by=/etc/apt/keyrings/llvm.asc] https://apt.llvm.org/{d.Codename}/ llvm-toolchain-{d.Codename}-{n} main\n")),
            })
            {
                var w = await InfraPackageHandler.RunPrivilegedAsync(["/usr/bin/install", "-D", "-m", "0644", "/dev/stdin", path], content, StepTimeout, ct);
                if (w.ExitCode != 0) return $"Could not write {path}: {w.Output.Trim()}";
            }
            var update  = await InfraPackageHandler.RunPrivilegedAsync(["/usr/bin/apt-get", "update", "-q"], null, PackageTimeout, ct, apt: true);
            var install = update.ExitCode == 0
                ? await InfraPackageHandler.RunPrivilegedAsync(["/usr/bin/apt-get", "install", "-y", "-q", "--no-install-recommends", $"clang-{n}"], null, PackageTimeout, ct, apt: true)
                : update;
            output.Append(install.Output);
            if (install.ExitCode == 0) return null;
            await InfraPackageHandler.RunPrivilegedAsync(["/usr/bin/rm", "-f", "/etc/apt/sources.list.d/llvm.list", "/etc/apt/keyrings/llvm.asc"], null, StepTimeout, ct);
            return $"Installing Clang {n} from apt.llvm.org failed, so its repository was removed again: {InfraPackageHandler.Tail(install.Output)}";
        }
        if (d.Family == "rhel")
        {
            var r = await InfraPackageHandler.RunPrivilegedAsync(["/usr/bin/dnf", "install", "-y", "-q", "gcc-toolset-14-gcc-c++"], null, PackageTimeout, ct);
            output.Append(r.Output);
            return r.ExitCode == 0 ? null : $"Installing gcc-toolset-14 failed: {InfraPackageHandler.Tail(r.Output)}";
        }
        return null;   // Fedora: its clang is the newest
    }

    [GeneratedRegex(@"^(clang|gcc)-\d+$")]
    private static partial Regex CompilerName();

    [GeneratedRegex(@"(?:clang version|\(GCC\)|gcc[^\n]*\)) (\d+)\.")]
    private static partial Regex CompilerVersion();

    private static bool IsMariaDbBinary(string path)
    {
        try { return File.ReadAllText(path).Contains("MariaDB", StringComparison.Ordinal); }
        catch { return false; }
    }

    // The user builds and game servers run as: no login, no home
    private static async Task<string?> EnsureUserAsync(CancellationToken ct)
    {
        if (await Run(["/usr/bin/id", "-u", GamesUser], ct) is { Code: 0 }) return null;
        var r = await InfraPackageHandler.RunPrivilegedAsync(
            ["/usr/sbin/useradd", "--system", "--user-group", "--no-create-home", "--home-dir", "/nonexistent",
             "--shell", "/usr/sbin/nologin", GamesUser], null, StepTimeout, ct);
        return r.ExitCode == 0 ? null : $"Could not create the user {GamesUser}: {r.Output.Trim()}";
    }

    // -- Build ---------------------------------------------------------------------------

    private async Task<RepackBuildResponse> StartAsync(RepackBuildCommand cmd, CancellationToken ct)
    {
        if (Validate(cmd.BuildId, cmd.Spec) is { } problem) return new(false, problem);
        var id   = cmd.BuildId!;
        var spec = cmd.Spec!;
        var unit = UnitName(id);
        if (await UnitActiveAsync(unit, ct)) return new(false, "This build is already running.");
        if (await EnsureUserAsync(ct) is { } userError) return new(false, userError);

        var work = Path.Combine(BuildsRoot, id);
        foreach (var step in new string[][]
        {
            ["/usr/bin/mkdir", "-p", BuildsRoot, RepacksRoot],
            ["/usr/bin/install", "-d", "-o", GamesUser, "-g", GamesUser, "-m", "0755", work, spec.InstallDir, Path.Combine(BuildsRoot, "cache")],
            ["/usr/bin/install", "-m", "0644", "-o", GamesUser, "-g", GamesUser, "/dev/null", Path.Combine(work, "build.log")],
            ["/usr/bin/install", "-m", "0644", "-o", GamesUser, "-g", GamesUser, "/dev/null", Path.Combine(work, "markers")],
        })
        {
            var r = await InfraPackageHandler.RunPrivilegedAsync(step, null, StepTimeout, ct);
            if (r.ExitCode != 0) return new(false, $"{step[0]} failed: {r.Output.Trim()}");
        }

        foreach (var (name, mode, content) in new[]
        {
            ("build.sh",    "0644", Script),
            ("build.env",   "0600", EnvironmentFile(spec, work)),
            ("modules.txt", "0644", string.Concat(spec.Modules.Select(m => $"{m.Name} {m.RepoUrl}\n"))),
            ("cmake-options.txt", "0644", string.Concat((spec.CmakeOptions ?? []).Select(o => $"{o}\n"))),
            ("sql-imports.txt",   "0644", string.Concat((spec.SqlImports ?? []).Select(o => $"{o}\n"))),
            ("config-values.txt", "0644", string.Concat((spec.ConfigValues ?? []).Select(o => $"{o}\n"))),
        })
        {
            var r = await InfraPackageHandler.RunPrivilegedAsync(
                ["/usr/bin/install", "-m", mode, "-o", GamesUser, "-g", GamesUser, "/dev/stdin", Path.Combine(work, name)],
                Encoding.UTF8.GetBytes(content), StepTimeout, ct);
            if (r.ExitCode != 0) return new(false, $"Could not write {name}: {r.Output.Trim()}");
        }

        var log = Path.Combine(work, "build.log");
        var (code, output) = await Run([SystemdRun, .. UnitArguments(unit, work, log), "--", "/bin/bash", Path.Combine(work, "build.sh")], ct);
        if (code != 0) return new(false, $"systemd-run failed ({code}): {output.Trim()}");

        _log.LogInformation("Started build {Unit} ({Kind} from {Repo}, {Modules} module(s)) into {Dir}",
            unit, spec.Kind, spec.RepoUrl, spec.Modules.Length, spec.InstallDir);
        return new(true, "Build started.", Status(id).Status);
    }

    /// <summary>systemd-run's options: the unit, its user, its log, a low priority and the game servers' sandbox (home folders read-only, for a client folder there).</summary>
    public static string[] UnitArguments(string unit, string work, string log) =>
    [
        $"--unit={unit}", "--collect", "--quiet",
        $"--uid={GamesUser}", $"--gid={GamesUser}",
        $"--property=WorkingDirectory={work}",
        $"--property=EnvironmentFile={Path.Combine(work, "build.env")}",
        $"--property=StandardOutput=append:{log}",
        $"--property=StandardError=append:{log}",
        "--property=Nice=10", "--property=CPUWeight=50", "--property=IOWeight=50",
        "--property=NoNewPrivileges=yes", "--property=PrivateTmp=yes",
        "--property=ProtectSystem=full", "--property=ProtectHome=read-only",
        "--property=InaccessiblePaths=-/etc/trion -/run/trion -/var/lib/trion/keys -/var/lib/trion/agent-secrets.json " +
        "-/var/lib/trion/.secrets -/var/lib/trion/trion-db.json -/var/lib/trion/settings.db -/var/lib/trion/plugins",
    ];

    public static string UnitName(string buildId) => $"trion-build-{buildId}";

    /// <summary>The build's values for the script, one KEY="value" per line (every value checked: no quotes or newlines).</summary>
    public static string EnvironmentFile(RepackBuildSpec s, string work) => string.Concat(new[]
    {
        ("TRION_WORK", work), ("TRION_INSTALL", s.InstallDir), ("TRION_KIND", s.Kind), ("EXPANSION", s.Expansion),
        ("CORE_REPO", s.RepoUrl), ("CORE_BRANCH", s.Branch), ("DB_REPO", s.DbRepoUrl ?? ""), ("CLIENT_PATH", s.ClientPath ?? ""), ("DATA_ZIP", s.DataZip ?? ""),
        ("JOBS", s.Jobs.ToString()),
        ("DB_HOST", s.DbHost), ("DB_PORT", s.DbPort.ToString()), ("DB_USER", s.DbUser), ("DB_PASS", s.DbPassword),
        ("AUTH_DB", s.AuthDatabase), ("WORLD_DB", s.WorldDatabase), ("CHAR_DB", s.CharacterDatabase), ("LOGS_DB", s.LogsDatabase),
        ("HOTFIX_DB", s.HotfixDatabase ?? ""),
        ("REALM_NAME", s.RealmName), ("CACHE_DIR", Path.Combine(BuildsRoot, "cache")), ("MODE", s.Update ? "update" : "install"),
    }.Select(kv => $"{kv.Item1}=\"{kv.Item2}\"\n"));

    // -- Status, cancel, remove ------------------------------------------------------------

    private static RepackBuildResponse Status(string? id)
    {
        if (!IsBuildId(id)) return new(false, "Bad build id.");
        var log = Path.Combine(BuildsRoot, id!, "build.log");
        if (!File.Exists(log)) return new(true, "", new RepackBuildStatus("none", null, null, ""));

        // The markers have a file of their own (a compile's output pushes them out of any tail of the log);
        // make's percent is in the log's end
        var text    = Tail(log, 64 * 1024);
        var markers = Path.Combine(BuildsRoot, id!, "markers");
        var marks   = File.Exists(markers) ? Tail(markers, 64 * 1024) : text;
        var running = UnitActiveAsync(UnitName(id!), CancellationToken.None).GetAwaiter().GetResult();
        var (state, step, _) = ParseLog(marks, running);
        var percent = step is "compile" or "install" && MakePercent().Matches(text).LastOrDefault() is { } m
            ? int.Parse(m.Groups[1].Value) : (int?)null;
        var warnings = WarnMarker().Matches(marks).Select(m => m.Groups[1].Value.Trim()).Distinct().ToArray();
        return new(true, "", new RepackBuildStatus(state, step, percent, string.Join('\n', text.Split('\n').TakeLast(80)), warnings));
    }

    /// <summary>The state, last step and compile percent from the script's markers (##STEP, ##RESULT) and make's "[ 45%]".</summary>
    public static (string State, string? Step, int? Percent) ParseLog(string log, bool running)
    {
        var step    = StepMarker().Matches(log).LastOrDefault()?.Groups[1].Value;
        var result  = ResultMarker().Matches(log).LastOrDefault()?.Groups[1].Value;
        var percent = MakePercent().Matches(log).LastOrDefault() is { } m ? int.Parse(m.Groups[1].Value) : (int?)null;
        var state   = running ? "running" : result == "ok" ? "succeeded" : "failed";
        return (state, step, step == "compile" || step == "install" ? percent : null);
    }

    private async Task<RepackBuildResponse> CancelAsync(string? id, CancellationToken ct)
    {
        if (!IsBuildId(id)) return new(false, "Bad build id.");
        await Run([Systemctl, "stop", UnitName(id!)], ct);
        return new(true, "Build stopped.", Status(id!).Status);
    }

    private async Task<RepackBuildResponse> RemoveAsync(string? id, string? installDir, CancellationToken ct)
    {
        if (!IsBuildId(id)) return new(false, "Bad build id.");
        if (installDir is not null && !IsInstallDir(installDir)) return new(false, "Bad install folder.");
        await Run([Systemctl, "stop", UnitName(id!)], ct);
        foreach (var dir in new[] { Path.Combine(BuildsRoot, id!), installDir }.OfType<string>())
        {
            var r = await InfraPackageHandler.RunPrivilegedAsync(["/usr/bin/rm", "-rf", "--", dir], null, StepTimeout, ct);
            if (r.ExitCode != 0) return new(false, $"Could not delete {dir}: {r.Output.Trim()}");
        }
        _log.LogInformation("Removed build {Id}", id);
        return new(true, "Removed.");
    }

    // -- A built server's configuration ---------------------------------------------------
    // Its files belong to trion-games and its etc is 0700 (the script's chmod), so Trion.Web cannot read them: the agent
    // reads and writes them as trion-games (runuser), never as root, inside the checked install folder only.

    private async Task<RepackBuildResponse> ConfigListAsync(string? installDir, CancellationToken ct)
    {
        if (installDir is null || !IsInstallDir(installDir)) return new(false, "Bad install folder.");
        var r = await InfraPackageHandler.RunPrivilegedAsync(
            ["/usr/sbin/runuser", "-u", GamesUser, "--", "/usr/bin/find", installDir, "-maxdepth", "5",
             "(", "-path", installDir + "/data", "-o", "-path", installDir + "/logs", ")", "-prune", "-o",
             "-type", "f", "(", "-name", "*.conf", "-o", "-name", "*.conf.dist", ")", "-printf", "%P\t%s\n"], null, StepTimeout, ct);
        if (r.ExitCode != 0) return new(false, $"Could not list the configuration: {InfraPackageHandler.Tail(r.Output)}");
        // Only names the checks accept go back
        var lines = r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Split('\t') is [var p, var n] && RepackBuildChecks.IsConfigPath(p, allowDist: true) && long.TryParse(n, out _));
        return new(true, string.Join("\n", lines));
    }

    private async Task<RepackBuildResponse> ConfigReadAsync(string? installDir, string? file, CancellationToken ct)
    {
        if (installDir is null || !IsInstallDir(installDir)) return new(false, "Bad install folder.");
        if (!RepackBuildChecks.IsConfigPath(file, allowDist: true)) return new(false, "Bad configuration file name.");
        var r = await InfraPackageHandler.RunPrivilegedAsync(
            ["/usr/sbin/runuser", "-u", GamesUser, "--", "/usr/bin/head", "-c", (ServerConfigMax + 1).ToString(), "--", $"{installDir}/{file}"],
            null, StepTimeout, ct);
        if (r.ExitCode != 0) return new(false, $"Could not read {file}.");
        if (r.Output.Length > ServerConfigMax) return new(false, $"{file} is larger than 2 MB.");
        return new(true, r.Output);
    }

    private async Task<RepackBuildResponse> ConfigWriteAsync(string? installDir, string? file, string? content, CancellationToken ct)
    {
        if (installDir is null || !IsInstallDir(installDir)) return new(false, "Bad install folder.");
        if (!RepackBuildChecks.IsConfigPath(file)) return new(false, "Bad configuration file name: only a .conf is written.");
        if (content is null || content.Length > ServerConfigMax || content.Contains('\0')) return new(false, "Bad configuration text.");
        var path = $"{installDir}/{file}";
        // The file before as .conf.bak (when there is one), then the new text through dd: no shell, the path is one argument
        var keep = await InfraPackageHandler.RunPrivilegedAsync(
            ["/usr/sbin/runuser", "-u", GamesUser, "--", "/usr/bin/cp", "-p", "--", path, path + ".bak"], null, StepTimeout, ct);
        _ = keep;
        var r = await InfraPackageHandler.RunPrivilegedAsync(
            ["/usr/sbin/runuser", "-u", GamesUser, "--", "/usr/bin/dd", "of=" + path, "status=none"],
            System.Text.Encoding.UTF8.GetBytes(content), StepTimeout, ct);
        if (r.ExitCode != 0) return new(false, $"Could not save {file}: {InfraPackageHandler.Tail(r.Output)}");
        _log.LogInformation("Saved {File} of {Dir}", file, installDir);
        return new(true, "Saved.");
    }

    private const int ServerConfigMax = 2 * 1024 * 1024;

    // -- Checks ----------------------------------------------------------------------------

    /// <summary>Why <paramref name="spec"/> may not be built, or null (<see cref="RepackBuildChecks"/>, shared with Trion.Web).</summary>
    public static string? Validate(string? id, RepackBuildSpec? spec) => RepackBuildChecks.Validate(id, spec);

    public static bool IsGitUrl(string? url) => RepackBuildChecks.IsGitUrl(url);

    private static bool IsBuildId(string? id) => RepackBuildChecks.IsBuildId(id);

    private static bool IsInstallDir(string dir) => RepackBuildChecks.IsInstallDir(dir);

    [GeneratedRegex(@"^##STEP (\w+)", RegexOptions.Multiline)]
    private static partial Regex StepMarker();

    [GeneratedRegex(@"^##RESULT (\w+)", RegexOptions.Multiline)]
    private static partial Regex ResultMarker();

    [GeneratedRegex(@"^##WARN (.+)$", RegexOptions.Multiline)]
    private static partial Regex WarnMarker();

    [GeneratedRegex(@"^\[\s*(\d{1,3})%\]", RegexOptions.Multiline)]
    private static partial Regex MakePercent();

    // -- Helpers ---------------------------------------------------------------------------

    private static async Task<bool> UnitActiveAsync(string unit, CancellationToken ct)
    {
        var (code, output) = await Run([Systemctl, "show", "-p", "ActiveState", "--value", unit], ct);
        return code == 0 && output.Trim() is "active" or "activating" or "reloading" or "deactivating";
    }

    // The build's own user owns the folder these files are in, and the agent reads them as root.
    // So the file that was really opened must be this very path: a link put in its place (to
    // /etc/shadow, say), or a linked folder above it, opens something else and is not read.
    private static string Tail(string path, int bytes)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (OperatingSystem.IsLinux())
        {
            var opened = new FileInfo($"/proc/self/fd/{(long)f.SafeFileHandle.DangerousGetHandle()}").LinkTarget;
            if (!string.Equals(opened, Path.GetFullPath(path), StringComparison.Ordinal)) return "";
        }
        if (f.Length > bytes) f.Seek(-bytes, SeekOrigin.End);
        using var r = new StreamReader(f);
        return r.ReadToEnd().Replace("\r", "");
    }

    private static async Task<(int Code, string Output)> Run(string[] argv, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(argv[0]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{argv[0]} could not be started.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await stdout + await stderr);
    }

    /// <summary>
    /// The build, step by step, with a recipe per core (TRION_KIND); its markers (##STEP name,
    /// ##WARN text, ##RESULT ok|failed) are what Status reads. Every value comes from build.env,
    /// checked by <see cref="Validate"/>.
    /// </summary>
    public const string Script = """
        #!/bin/bash
        # Trion repack build (written by Trion Agent; values in build.env). Runs as trion-games.
        set -Eeuo pipefail
        umask 022
        export HOME="$TRION_WORK" GIT_TERMINAL_PROMPT=0
        SRC="$TRION_WORK/src"; ETC="$TRION_INSTALL/etc"; DATA="$TRION_INSTALL/data"; BIN="$TRION_INSTALL/bin"
        STEP=start
        # Markers go to the log and to a small file of their own, which Status reads whole
        mark() { echo "$*"; echo "$*" >> "$TRION_WORK/markers"; }
        step() { STEP="$1"; mark "##STEP $1"; }
        warn() { mark "##WARN $*"; }
        : > "$TRION_WORK/markers"
        touch "$TRION_WORK/modules.txt" "$TRION_WORK/cmake-options.txt" "$TRION_WORK/sql-imports.txt" "$TRION_WORK/config-values.txt"
        exec 4>&1 5>&2
        DBLOG="$TRION_WORK/database.log"; INDB=""
        trap '[ -n "$INDB" ] && { exec 1>&4 2>&5; INDB=""; echo "Filling the databases failed. The end of database.log:"; tail -n 40 "$DBLOG"; }; mark "##RESULT failed $STEP"' ERR
        sql() { MYSQL_PWD="$DB_PASS" mysql -h "$DB_HOST" -P "$DB_PORT" -u "$DB_USER" "$@"; }
        # A key of a .conf file set to a value (keys may hold dots: vMaNGOS' LoginDatabase.Info)
        setkey() { [ -e "$1" ] || return 0; local k="${2//./\\.}"; sed -i -E "s|^$k[[:space:]]*=.*|$2 = \"$3\"|" "$1"; }
        setnum() { [ -e "$1" ] || return 0; local k="${2//./\\.}"; sed -i -E "s|^$k[[:space:]]*=.*|$2 = $3|" "$1"; }
        dbinfo() { echo "$DB_HOST;$DB_PORT;$DB_USER;$DB_PASS;$1"; }
        # AscEmu's configuration is blocks of <Section Key = "value" ...>: a key of a section set to a value
        # (file, section, key, value); fails when the section has no such key
        aeset() {
            [ -e "$1" ] || return 0
            awk -v s="$2" -v k="$3" -v v="$4" '
                BEGIN { re = "(^|[[:space:]])" k "[[:space:]]*=[[:space:]]*\"[^\"]*\""; hit = 0 }
                {
                    if ($0 ~ ("^<" s "[[:space:]]")) inb = 1
                    if (inb && match($0, re)) {
                        m = substr($0, RSTART, RLENGTH)
                        $0 = substr($0, 1, RSTART - 1) substr(m, 1, index(m, "\"")) v "\"" substr($0, RSTART + RLENGTH)
                        hit = 1
                    }
                    if (inb && $0 ~ />[[:space:]]*$/) inb = 0
                    print
                }
                END { exit hit ? 0 : 3 }' "$1" > "$1.new" && cat "$1.new" > "$1" && rm -f "$1.new" || { rm -f "$1.new"; return 1; }
        }
        ae() { aeset "$@" || warn "$(basename "$1") has no $3 in <$2>: set it there by hand"; }
        # The newest release asset of a GitHub repository whose tag and file match
        release() { curl -fsSL "https://api.github.com/repos/$1/releases?per_page=100" \
            | grep -oE '"browser_download_url": *"[^"]*"' | sed -E 's/.*"(https[^"]*)"/\1/' | grep -E "$2" | head -n1; }
        fetch() { local out="$CACHE_DIR/$(echo "${1#*/releases/download/}" | tr '/' '-')"; if [ ! -s "$out" ]; then curl -fL --retry 3 -o "$out.part" "$1"; mv "$out.part" "$out"; fi; echo "$out"; }
        # owner/repo of a github.com address, else nothing
        ghrepo() { echo "$1" | sed -nE 's#^https://github\.com/([^/]+)/([^/]+)/?$#\1/\2#p' | sed -E 's/\.git$//'; }
        tool() { local n p; for n in "$@"; do p=$(find "$TRION_INSTALL" "$TRION_WORK/build" -type f -name "$n" -perm -u+x 2>/dev/null | head -n1); [ -n "$p" ] && { echo "$p"; return 0; }; done; return 1; }

        # The newest commit of a branch into a folder: a fresh clone, or (an update of the same repository) fetch and reset
        sync() {
            local url="$1" dir="$2" branch="${3:-}"
            if [ "$MODE" = update ] && [ -d "$dir/.git" ] && [ "$(git -C "$dir" remote get-url origin)" = "$url" ]; then
                git -C "$dir" fetch --depth 1 origin ${branch:+"$branch"}
                git -C "$dir" reset --hard FETCH_HEAD
                git -C "$dir" clean -fdq
            else
                rm -rf "$dir"
                git clone --depth 1 ${branch:+--branch "$branch"} "$url" "$dir"
            fi
        }

        step clone
        sync "$CORE_REPO" "$SRC" "$CORE_BRANCH"
        echo "Core at $(git -C "$SRC" log -1 --format='%h %s')"
        # Modules this build had before but no longer lists go; the rest are cloned or brought up to date
        [ -f "$TRION_WORK/modules.cloned" ] && while read -r old; do
            [ -n "$old" ] && ! grep -q " .*/$old\(\.git\)\?/\?$" "$TRION_WORK/modules.txt" && { echo "Module $old removed"; rm -rf "$SRC/modules/$old"; }
        done < "$TRION_WORK/modules.cloned"
        : > "$TRION_WORK/modules.cloned"
        while read -r name url; do
            [ -n "$name" ] || continue
            # The repository's own name: AzerothCore calls a module's loader Add<folder>Scripts
            dir="${url%/}"; dir="${dir##*/}"; dir="${dir%.git}"
            echo "Module $name ($dir)"
            sync "$url" "$SRC/modules/$dir"
            echo "$dir" >> "$TRION_WORK/modules.cloned"
        done < "$TRION_WORK/modules.txt"
        # A server Trion starts has no terminal: the console threads of AscEmu's world and logon servers would then read
        # "end of input" in an endless loop, keep a CPU core busy and fill the log. They wait a second instead (the one
        # change this build makes to the source; a file that reads differently is left as it is)
        if [ "$TRION_KIND" = ascemu ]; then
            f="$SRC/src/world/Server/Console/ConsoleThread.cpp"
            if grep -qF 'std::getline(std::cin, cmd);' "$f" 2>/dev/null && ! grep -qF 'std::cin.good()' "$f"; then
                sed -i 's|std::getline(std::cin, cmd);|std::getline(std::cin, cmd); if (!std::cin.good()) { std::this_thread::sleep_for(std::chrono::seconds(1)); continue; }|' "$f"
                echo "World console: waits while there is no terminal"
            fi
            f="$SRC/src/logonserver/Console/LogonConsole.cpp"
            if grep -qF 'fgets(cmd, 80, stdin);' "$f" 2>/dev/null && grep -qF 'tv.tv_usec = 0;' "$f"; then
                sed -i 's|^\([[:space:]]*\)fgets(cmd, 80, stdin);|\1if (fgets(cmd, 80, stdin) == NULL) { tv.tv_sec = 1; tv.tv_usec = 0; select(0, NULL, NULL, NULL, \&tv); continue; }|' "$f"
                echo "Logon console: waits while there is no terminal"
            fi
        fi

        step configure
        # An update keeps the build folder: make compiles only what changed
        [ "$MODE" = update ] || rm -rf "$TRION_WORK/build"
        mkdir -p "$TRION_WORK/build"; cd "$TRION_WORK/build"
        # The compiler: the oldest Clang the core accepts (normally the distribution's own: bundled libraries such as
        # ArgusCore's fmt 10 break on a newer one), a newer clang-NN only when the core's CLANG_EXPECTED_VERSION asks for
        # it (19 for TrinityCore after 3.3.5), else a GCC it accepts (gcc-NN, gcc-toolset)
        major() { local v; v=$("$1" --version 2>/dev/null | head -n1 | grep -oE '(clang version |\) )[0-9]+' | grep -oE '[0-9]+$' | head -n1 || true); echo "${v:-0}"; }
        # AscEmu names its minimum in cmake/Compilers/<compiler>.cmake (CLANG_SUPPORTS_VERSION 17.0.0)
        expected() {
            local v; v=$(grep -oE "$1_EXPECTED_VERSION +[0-9]+" "$SRC/cmake/compiler/$2/settings.cmake" 2>/dev/null | grep -oE '[0-9]+$' | sort -n | tail -n1 || true)
            [ -n "$v" ] || v=$(grep -oE "$1_SUPPORTS_VERSION +[0-9]+" "$SRC/cmake/Compilers/$2.cmake" 2>/dev/null | grep -oE '[0-9]+$' | sort -n | tail -n1 || true)
            echo "${v:-0}"
        }
        want=$(expected CLANG clang); CC=""; CXX=""
        for c in /usr/bin/clang $(ls /usr/bin/clang-[0-9]* 2>/dev/null | grep -E '/clang-[0-9]+$' | sort -t- -k2 -n); do
            [ -x "$c" ] || continue
            cxx="${c/clang/clang++}"; [ -x "$cxx" ] || continue
            v=$(major "$c"); [ "$v" -ge "$want" ] || continue
            if [ -z "$CC" ] || [ "$v" -lt "$(major "$CC")" ]; then CC="$c"; CXX="$cxx"; fi
        done
        if [ -z "$CC" ]; then
            for g in /opt/rh/gcc-toolset-*/root/usr/bin/gcc $(ls /usr/bin/gcc-[0-9]* 2>/dev/null | grep -E '/gcc-[0-9]+$' | sort -t- -k2 -n) /usr/bin/gcc; do
                [ -x "$g" ] || continue
                gxx="${g%gcc*}g++${g##*gcc}"; [ -x "$gxx" ] || continue
                if [ "$(major "$g")" -ge "$(expected GCC gcc)" ]; then CC="$g"; CXX="$gxx"; break; fi
            done
        fi
        [ -n "$CC" ] || { echo "No compiler new enough: the core needs Clang $want (or its GCC minimum). Install the build tools again."; false; }
        echo "Compiler: $("$CC" --version | head -n1)"
        # CMake: the system's, or (older than the core's cmake_minimum_required) Kitware's newest release, checked
        # against its SHA-256 list and kept in the cache
        CMAKE=cmake
        need=$(grep -oiE 'cmake_minimum_required *\( *VERSION +[0-9]+\.[0-9]+' "$SRC/CMakeLists.txt" | grep -oE '[0-9]+\.[0-9]+$' | head -n1 || true)
        have=$(cmake --version 2>/dev/null | grep -oE '[0-9]+\.[0-9]+' | head -n1 || echo 0.0)
        if [ -n "$need" ] && [ "$(printf '%s\n%s\n' "$need" "$have" | sort -V | head -n1)" != "$need" ]; then
            arch=$(uname -m)
            tag=$(curl -fsSL https://api.github.com/repos/Kitware/CMake/releases/latest | grep -oE '"tag_name": *"v[0-9.]+"' | grep -oE '[0-9.]+' | head -n1)
            [ -n "$tag" ] || { echo "CMake $need or newer is needed (this server has $have) and Kitware's newest release could not be found"; false; }
            dir="$CACHE_DIR/cmake-$tag-linux-$arch"
            if [ ! -x "$dir/bin/cmake" ]; then
                echo "CMake $need or newer is needed (this server has $have): downloading CMake $tag"
                base="https://github.com/Kitware/CMake/releases/download/v$tag"
                tgz=$(fetch "$base/cmake-$tag-linux-$arch.tar.gz"); sums=$(fetch "$base/cmake-$tag-SHA-256.txt")
                (cd "$(dirname "$tgz")" && grep " cmake-$tag-linux-$arch.tar.gz\$" "$sums" | sed "s| cmake-| v$tag-cmake-|" | sha256sum -c -) \
                    || { echo "The CMake download does not match Kitware's SHA-256"; rm -f "$tgz"; false; }
                tar -xzf "$tgz" -C "$CACHE_DIR"
            fi
            CMAKE="$dir/bin/cmake"
        fi
        echo "CMake: $("$CMAKE" --version | head -n1)"
        # AzerothCore builds only against Oracle's MySQL client library; MariaDB's lacks its SSL mode API
        if [ "$TRION_KIND" = azerothcore ] && ! grep -q 'mysql_ssl_mode' /usr/include/mysql/mysql.h 2>/dev/null; then
            echo "AzerothCore needs Oracle's MySQL client library (libmysqlclient-dev, MySQL 8.0 or newer); this server has only MariaDB's."
            echo "Install it (Build tools does on Ubuntu, or with MySQL installed by Trion) and build again."
            false
        fi
        common=(-DCMAKE_C_COMPILER="$CC" -DCMAKE_CXX_COMPILER="$CXX" -DCMAKE_BUILD_TYPE=RelWithDebInfo)
        case "$TRION_KIND" in
            azerothcore) defaults=(-DWITH_WARNINGS=0 -DTOOLS_BUILD=db-only -DSCRIPTS=static -DMODULES=static) ;;
            trinitycore) defaults=(-DWITH_WARNINGS=0 -DTOOLS=1 -DSCRIPTS=static) ;;
            cmangos)     defaults=(-DBUILD_EXTRACTORS=ON -DPCH=ON) ;;
            vmangos)     defaults=(-DBUILD_EXTRACTORS=ON -DUSE_SCRIPTS=ON) ;;
            ascemu)      defaults=(-DBUILD_WITH_WARNINGS=OFF) ;;
            *)           defaults=() ;;
        esac
        # The user's options (checked NAME=VALUE lines) after the defaults, so they win; the install folder last: Trion's
        user=()
        while read -r o; do [ -n "$o" ] && user+=("-D$o"); done < "$TRION_WORK/cmake-options.txt"
        # Maps from a client: AzerothCore needs its extractors (map_extractor, vmap4_extractor, vmap4_assembler)
        extra=()
        if [ "$TRION_KIND" = azerothcore ] && [ -n "$CLIENT_PATH" ]; then extra=(-DTOOLS_BUILD=all); fi
        # AscEmu's too (map_extractor, vmap4_extractor, vmap4_assembler). They use std::sort without its header, which
        # the standard library of Ubuntu 24.04 no longer brings along: <algorithm> is included for every file
        if [ "$TRION_KIND" = ascemu ] && [ -n "$CLIENT_PATH" ]; then extra=(-DBUILD_TOOLS=ON "-DCMAKE_CXX_FLAGS=-include algorithm"); fi
        args=("${common[@]}" "${defaults[@]}" "${user[@]}" "${extra[@]}" -DCMAKE_INSTALL_PREFIX="$TRION_INSTALL")
        echo "cmake ${args[*]}"
        "$CMAKE" "$SRC" "${args[@]}"

        step compile
        make -j"$JOBS"

        step install
        make install

        step config
        mkdir -p "$TRION_INSTALL/logs" "$DATA"
        # AscEmu writes world.conf and logon.conf into its source's configs folder and installs neither: a new server
        # takes them from there (its servers read configs/ of the folder they start in)
        if [ "$TRION_KIND" = ascemu ]; then
            mkdir -p "$TRION_INSTALL/configs"
            for f in "$SRC"/configs/*.conf; do
                [ -e "$f" ] || continue
                [ -e "$TRION_INSTALL/configs/$(basename "$f")" ] || cp "$f" "$TRION_INSTALL/configs/"
            done
        fi
        # The folder the core installed its configuration to (its CONF_DIR, which its servers read by default): etc for
        # TrinityCore, AzerothCore and the MaNGOS family, configs for ArgusCore and AscEmu, else wherever a .conf.dist landed
        for d in etc configs; do [ -d "$TRION_INSTALL/$d" ] && { ETC="$TRION_INSTALL/$d"; break; }; done
        if [ ! -d "$ETC" ]; then
            f=$(find "$TRION_INSTALL" -maxdepth 3 -name '*.conf.dist' -not -path '*/modules/*' 2>/dev/null | head -n1 || true)
            [ -n "$f" ] && ETC=$(dirname "$f")
        fi
        [ -d "$ETC" ] && echo "Configuration in $ETC"
        if [ -d "$ETC" ]; then
            cd "$ETC"
            for f in *.conf.dist modules/*.conf.dist; do
                [ -e "$f" ] || continue
                [ -e "${f%.dist}" ] || cp "$f" "${f%.dist}"
            done
            case "$TRION_KIND" in
                azerothcore|trinitycore)
                    # bnetserver: TrinityCore after 3.3.5 (cata_classic, master) and its forks (ArgusCore)
                    for f in authserver.conf bnetserver.conf worldserver.conf dbimport.conf; do
                        setkey "$f" LoginDatabaseInfo "$(dbinfo "$AUTH_DB")"
                        setkey "$f" WorldDatabaseInfo "$(dbinfo "$WORLD_DB")"
                        setkey "$f" CharacterDatabaseInfo "$(dbinfo "$CHAR_DB")"
                        [ -n "$HOTFIX_DB" ] && setkey "$f" HotfixDatabaseInfo "$(dbinfo "$HOTFIX_DB")"
                        setkey "$f" LogsDir "$TRION_INSTALL/logs"
                    done
                    setkey worldserver.conf DataDir "$DATA"
                    setnum worldserver.conf Console.Enable 0
                    if [ "$TRION_KIND" = trinitycore ]; then
                        # login 1, characters 2, world 4, hotfixes 8 (only the branches that have it)
                        dbs=7; grep -qE '^HotfixDatabaseInfo[[:space:]]*=' worldserver.conf && dbs=15
                        setnum worldserver.conf Updates.EnableDatabases "$dbs"
                        setnum worldserver.conf Updates.AutoSetup 1
                        setkey worldserver.conf Updates.SourcePath "$SRC"
                    fi
                    # bnetserver's TLS certificate by full path (its default is relative to where it starts)
                    if [ -e bnetserver.conf ]; then
                        for pair in CertificatesFile:bnetserver.cert.pem PrivateKeyFile:bnetserver.key.pem; do
                            k="${pair%%:*}"; n="${pair#*:}"
                            p=$(find "$TRION_INSTALL" -type f -name "$n" 2>/dev/null | head -n1)
                            if [ -z "$p" ]; then
                                p=$(find "$SRC/src" -type f -name "$n" 2>/dev/null | head -n1)
                                [ -n "$p" ] && { mkdir -p "$ETC/certs"; cp "$p" "$ETC/certs/$n"; p="$ETC/certs/$n"; }
                            fi
                            if [ -n "$p" ]; then setkey bnetserver.conf "$k" "$p"; else warn "bnetserver has no $n: set $k in $ETC/bnetserver.conf"; fi
                        done
                    fi ;;
                cmangos)
                    setkey mangosd.conf LoginDatabaseInfo "$(dbinfo "$AUTH_DB")"
                    setkey mangosd.conf WorldDatabaseInfo "$(dbinfo "$WORLD_DB")"
                    setkey mangosd.conf CharacterDatabaseInfo "$(dbinfo "$CHAR_DB")"
                    setkey mangosd.conf LogsDatabaseInfo "$(dbinfo "$LOGS_DB")"
                    setkey mangosd.conf DataDir "$DATA"
                    setkey mangosd.conf LogsDir "$TRION_INSTALL/logs"
                    setnum mangosd.conf Console.Enable 0
                    setkey realmd.conf LoginDatabaseInfo "$(dbinfo "$AUTH_DB")"
                    setkey realmd.conf LogsDir "$TRION_INSTALL/logs" ;;
                vmangos)
                    setkey mangosd.conf LoginDatabase.Info "$(dbinfo "$AUTH_DB")"
                    setkey mangosd.conf WorldDatabase.Info "$(dbinfo "$WORLD_DB")"
                    setkey mangosd.conf CharacterDatabase.Info "$(dbinfo "$CHAR_DB")"
                    setkey mangosd.conf LogsDatabase.Info "$(dbinfo "$LOGS_DB")"
                    setkey mangosd.conf DataDir "$DATA"
                    setkey mangosd.conf LogsDir "$TRION_INSTALL/logs"
                    setnum mangosd.conf Console.Enable 0
                    setkey realmd.conf LoginDatabaseInfo "$(dbinfo "$AUTH_DB")"
                    setkey realmd.conf LogsDir "$TRION_INSTALL/logs" ;;
                ascemu)
                    [ -e world.conf ] && [ -e logon.conf ] || warn "The build made no world.conf and logon.conf: set the configuration up by hand in $ETC"
                    aedb() {
                        ae "$1" "$2" Hostname "$DB_HOST"; ae "$1" "$2" Port "$DB_PORT"; ae "$1" "$2" Username "$DB_USER"
                        ae "$1" "$2" Password "$DB_PASS"; ae "$1" "$2" Name "$3"
                    }
                    aedb world.conf WorldDatabase "$WORLD_DB"
                    aedb world.conf CharacterDatabase "$CHAR_DB"
                    aedb logon.conf LogonDatabase "$AUTH_DB"
                    # One build serves every expansion: the realm's ClientVersion says which (1 Classic ... 12 Midnight)
                    case "$EXPANSION" in
                        classic) cv=1 ;; tbc) cv=2 ;; wotlk) cv=3 ;; cata) cv=4 ;; mop) cv=5 ;; wod) cv=6 ;;
                        legion) cv=7 ;; bfa) cv=8 ;; sl) cv=9 ;; df) cv=10 ;; tww) cv=11 ;; midnight) cv=12 ;; *) cv=3 ;;
                    esac
                    ae world.conf Realm1 ClientVersion "$cv"
                    ae world.conf Realm1 Name "$REALM_NAME"
                    # dbc, maps, vmaps and mmaps in data/ of the folder the world server starts in
                    ae world.conf Server DataDir data
                    if [ "$MODE" != update ]; then
                        # The world port every server of Trion has (AscEmu's own is 8129); an update keeps the address
                        ae world.conf Listen WorldServerPort 8085
                        ae world.conf Realm1 Address "127.0.0.1:8085"
                    fi
                    # The world server's password at the logon server: a random one in place of the default everyone knows
                    if grep -qE 'RemotePassword[[:space:]]*=[[:space:]]*"change_me_logon"' world.conf 2>/dev/null; then
                        ae world.conf LogonServer RemotePassword "$(head -c 18 /dev/urandom | od -An -tx1 | tr -d ' \n')"
                    fi ;;
                *)  [ -s "$TRION_WORK/config-values.txt" ] || warn "A custom core: set its configuration up by hand in $ETC" ;;
            esac
        elif [ ! -s "$TRION_WORK/config-values.txt" ]; then
            warn "The build installed no etc folder: set its configuration up by hand"
        fi
        # The user's own values (checked "file.conf|Key|Value" lines), after Trion's: a key that is missing is added
        while IFS='|' read -r file key value; do
            [ -n "$file" ] || continue
            conf=""
            for d in "$ETC" "$TRION_INSTALL" "$BIN"; do [ -e "$d/$file" ] || [ -e "$d/$file.dist" ] && { conf="$d/$file"; break; }; done
            [ -n "$conf" ] || conf=$(find "$TRION_INSTALL" -maxdepth 3 \( -name "$(basename "$file")" -o -name "$(basename "$file").dist" \) 2>/dev/null | head -n1)
            conf="${conf%.dist}"
            if [ -z "$conf" ]; then warn "$file was not found in the install folder: $key not set"; continue; fi
            [ -e "$conf" ] || cp "$conf.dist" "$conf"
            value="${value//\{db:auth\}/$(dbinfo "$AUTH_DB")}"; value="${value//\{db:world\}/$(dbinfo "$WORLD_DB")}"
            value="${value//\{db:characters\}/$(dbinfo "$CHAR_DB")}"; value="${value//\{db:logs\}/$(dbinfo "$LOGS_DB")}"
            value="${value//\{db:hotfixes\}/$(dbinfo "$HOTFIX_DB")}"; value="${value//\{db\}/$DB_HOST;$DB_PORT;$DB_USER;$DB_PASS}"
            value="${value//\{data\}/$DATA}"; value="${value//\{logs\}/$TRION_INSTALL/logs}"
            # AscEmu: the key is Section.Key (Realm1.Address), set inside that section's block
            if [ "$TRION_KIND" = ascemu ]; then
                if [[ "$key" == *.* ]] && aeset "$conf" "${key%%.*}" "${key#*.}" "$value"; then echo "Set $key in ${conf#$TRION_INSTALL/}"
                else warn "$key was not found in $(basename "$conf"): AscEmu's keys are written Section.Key (Realm1.Address)"; fi
                continue
            fi
            k="${key//./\\.}"
            if [[ "$value" =~ ^-?[0-9]+([.][0-9]+)?$ ]]; then line="$key = $value"; else line="$key = \"$value\""; fi
            if grep -qE "^$k[[:space:]]*=" "$conf"; then sed -i -E "s|^$k[[:space:]]*=.*|$line|" "$conf"; else echo "$line" >> "$conf"; fi
            echo "Set $key in ${conf#$TRION_INSTALL/}"
        done < "$TRION_WORK/config-values.txt"
        [ -d "$ETC" ] && chmod -R go-rwx "$ETC"

        step data
        # AscEmu's extractors read the client from the folder they start in (its Wow.exe or .build.info tells them the
        # version) and write Buildings there: a folder of links to the client's files stands in for it, since the
        # client's own folder may be read-only. map_extractor ends with 0 also when it found no client.
        extract_ascemu() {
            local m v a w="$TRION_WORK/vmap"
            m=$(tool map_extractor) || { echo "No map extractor was built"; return 1; }
            v=$(tool vmap4_extractor) || { echo "No vmap extractor was built"; return 1; }
            a=$(tool vmap4_assembler) || { echo "No vmap assembler was built"; return 1; }
            rm -rf "$w"; mkdir -p "$w" "$DATA/vmaps"
            find "$CLIENT_PATH" -mindepth 1 -maxdepth 1 -exec ln -s {} "$w/" \;
            (cd "$w" && "$m" -o "$DATA" < /dev/null && [ -n "$(ls -A "$DATA/maps" 2>/dev/null)" ] \
                && "$v" < /dev/null && "$a" Buildings "$DATA/vmaps") || { rm -rf "$w"; return 1; }
            rm -rf "$w"
        }
        extract() {
            local m v a
            if [ "$TRION_KIND" = ascemu ]; then extract_ascemu; return; fi
            m=$(tool mapextractor map_extractor ad MapExtractor map-extractor) || { echo "No map extractor was built"; return 1; }
            "$m" -i "$CLIENT_PATH" -o "$DATA" || return 1
            v=$(tool vmap4extractor vmap4_extractor vmap_extractor VMapExtractor vmap-extractor) || { echo "No vmap extractor was built"; return 1; }
            a=$(tool vmap4assembler vmap4_assembler vmap_assembler VMapAssembler vmap-assembler) || { echo "No vmap assembler was built"; return 1; }
            rm -rf "$TRION_WORK/vmap"; mkdir -p "$TRION_WORK/vmap" "$DATA/vmaps"
            # A client with CASC storage (.build.info: Cataclysm Classic, Legion, retail) is read from its folder,
            # an MPQ client (1.12 to 3.3.5a) from its Data folder
            local src="$CLIENT_PATH/Data"; [ -e "$CLIENT_PATH/.build.info" ] && src="$CLIENT_PATH"
            (cd "$TRION_WORK/vmap" && "$v" -d "$src" && "$a" Buildings "$DATA/vmaps") || return 1
            rm -rf "$TRION_WORK/vmap"
        }
        # A zip of map data the user made from their own client: dbc and maps (vmaps, mmaps, Cameras if it has them),
        # at its top or one or two folders down
        unpack() {
            local zip="$DATA_ZIP" root
            case "$zip" in https://*) zip=$(fetch "$DATA_ZIP") ;; esac
            [ -r "$zip" ] || { echo "Cannot read $DATA_ZIP"; return 1; }
            rm -rf "$TRION_WORK/datazip"; mkdir -p "$TRION_WORK/datazip"
            unzip -oq "$zip" -d "$TRION_WORK/datazip" || return 1
            root=$(dirname "$(find "$TRION_WORK/datazip" -maxdepth 3 -type d -name maps | head -n1)")
            [ -d "$root/maps" ] && [ -d "$root/dbc" ] || { echo "The zip has no dbc and maps folders"; return 1; }
            for d in dbc gt maps vmaps mmaps Cameras cameras; do
                [ -d "$root/$d" ] && { rm -rf "$DATA/$d"; mv "$root/$d" "$DATA/$d"; }
            done
            rm -rf "$TRION_WORK/datazip"
        }
        # Trion provides no game data: the maps come from the user's client or their own zip, else later by hand
        SOURCE=""
        [ -n "$CLIENT_PATH" ] && SOURCE="client:$CLIENT_PATH"
        [ -n "$DATA_ZIP" ] && SOURCE="zip:$DATA_ZIP"
        if [ "$MODE" = update ] && [ -n "$(ls -A "$DATA/maps" 2>/dev/null)" ] \
           && { [ -z "$SOURCE" ] || grep -qxF "$SOURCE" "$DATA/data-source" 2>/dev/null; }; then
            echo "Keeping the map data in $DATA"
        elif [ -n "$DATA_ZIP" ]; then
            echo "Map data from $DATA_ZIP"
            if unpack; then echo "$SOURCE" > "$DATA/data-source"; else warn "The map data zip could not be used: see the output above"; fi
        elif [ -n "$CLIENT_PATH" ] && [ -d "$CLIENT_PATH/Data" ]; then
            echo "Extracting the maps from $CLIENT_PATH"
            if extract; then echo "$SOURCE" > "$DATA/data-source"; else warn "Extracting the maps from $CLIENT_PATH failed: see the output above"; fi
        elif [ -n "$CLIENT_PATH" ]; then
            warn "$CLIENT_PATH has no Data folder: is it a WoW client? The world server needs maps (dbc, maps, vmaps) in $DATA."
        elif [ -z "$(ls -A "$DATA/maps" 2>/dev/null)" ]; then
            warn "No map data: the world server needs dbc, maps and vmaps in $DATA. Extract them from your WoW client (set its folder and build again) or copy them there."
        fi
        # Pathfinding only with movement maps (mmaps), which client extraction does not make
        mm=0; [ -n "$(ls -A "$DATA/mmaps" 2>/dev/null)" ] && mm=1
        if [ -d "$ETC" ]; then
            case "$TRION_KIND" in
                azerothcore) setnum "$ETC/worldserver.conf" MoveMaps.Enable "$mm" ;;
                trinitycore) setnum "$ETC/worldserver.conf" mmap.enablePathFinding "$mm" ;;
                cmangos|vmangos) setnum "$ETC/mangosd.conf" mmap.enabled "$mm" ;;
                ascemu)
                    # Collision needs vmaps, pathfinding both: a world server stops when a folder it was told to use is missing
                    vm=0; [ -n "$(ls -A "$DATA/vmaps" 2>/dev/null)" ] && vm=1
                    ae "$ETC/world.conf" Terrain Collision "$vm"
                    ae "$ETC/world.conf" Terrain Pathfinding "$((vm & mm))" ;;
            esac
        fi

        step database
        echo "Filling the databases: their output goes to $DBLOG"
        : > "$DBLOG"; INDB=1; exec >>"$DBLOG" 2>&1
        case "$TRION_KIND" in
            azerothcore)
                cd "$BIN"
                ./dbimport -c "$ETC/dbimport.conf" ;;
            trinitycore)
                # The full world (and hotfixes) databases the source names in revision_data.h.in.cmake (TDB_ of
                # TrinityCore's branches, ADB_ of ArgusCore) next to worldserver, which fills every database from
                # them and its source on a first install; an update applies the source's database updates only.
                # They come from the source's sql/base, else a release of the core's own GitHub repository whose
                # file holds that version, else TrinityCore's.
                cd "$BIN"
                if [ "$MODE" != update ]; then
                    full=$(grep -oE '"[TA]DB_[A-Za-z0-9_.-]+[.]sql"' "$SRC/revision_data.h.in.cmake" | tr -d '"' || true)
                    [ -n "$full" ] || { echo "revision_data.h.in.cmake names no full database"; false; }
                    echo "Full databases: $full"
                    missing() { local f; for f in $full; do [ -e "$f" ] || return 0; done; return 1; }
                    for f in $full; do
                        if [ ! -e "$f" ] && [ -e "$SRC/sql/base/$f" ]; then cp "$SRC/sql/base/$f" .; fi
                    done
                    if missing; then
                        ver=$(echo "$full" | head -n1 | sed -E 's/^[TA]DB_(full_)?(world_|hotfixes_)?//; s/[.]sql$//')
                        url=""
                        for r in $(ghrepo "$CORE_REPO") TrinityCore/TrinityCore; do
                            url=$(release "$r" "/[^/]*${ver//./[.]}[^/]*[.](7z|zip)$" || true)
                            [ -n "$url" ] && break
                        done
                        [ -n "$url" ] || { echo "No release holds the databases $ver"; false; }
                        echo "Downloading $url"
                        a=$(fetch "$url")
                        case "$a" in *.7z) 7z x -y "$a" >/dev/null ;; *) unzip -oq "$a" ;; esac
                        # An archive with a folder in it: its files next to worldserver
                        for f in $full; do
                            if [ ! -e "$f" ]; then p=$(find . -mindepth 2 -type f -name "$f" | head -n1); [ -n "$p" ] && mv "$p" .; fi
                        done
                    fi
                    if missing; then echo "Missing after the download: $full"; false; fi
                fi
                ./worldserver -c "$ETC/worldserver.conf" --update-databases-only ;;
            cmangos)
                sync "$DB_REPO" "$TRION_WORK/db"
                cd "$TRION_WORK/db"
                {
                    echo "MYSQL_HOST=\"$DB_HOST\""; echo "MYSQL_PORT=\"$DB_PORT\""
                    echo "MYSQL_USERNAME=\"$DB_USER\""; echo "MYSQL_PASSWORD=\"$DB_PASS\""; echo "MYSQL_USERIP=\"localhost\""
                    echo "WORLD_DB_NAME=\"$WORLD_DB\""; echo "REALM_DB_NAME=\"$AUTH_DB\""
                    echo "CHAR_DB_NAME=\"$CHAR_DB\""; echo "LOGS_DB_NAME=\"$LOGS_DB\""
                    echo "MYSQL_PATH=\"$(command -v mysql)\""; echo "MYSQL_DUMP_PATH=\"$(command -v mysqldump || true)\""
                    echo "CORE_PATH=\"$SRC\""; echo 'LOCALES="NO"'; echo 'FORCE_WAIT="NO"'
                    echo 'DEV_UPDATES="NO"'
                    # The AuctionHouse Bot's and the Playerbots' tables when the build has them
                    if grep -qiE '^BUILD_AHBOT=(ON|1|YES|TRUE)$' "$TRION_WORK/cmake-options.txt"; then echo 'AHBOT="YES"'; else echo 'AHBOT="NO"'; fi
                    if grep -qiE '^BUILD_PLAYERBOTS=(ON|1|YES|TRUE)$' "$TRION_WORK/cmake-options.txt"; then echo 'PLAYERBOTS_DB="YES"'; else echo 'PLAYERBOTS_DB="NO"'; fi
                } > InstallFullDB.config
                if [ "$MODE" = update ]; then
                    # The core's database updates for every database; the world's content stays
                    bash ./InstallFullDB.sh -UpdateCore
                else
                    bash ./InstallFullDB.sh -World
                    sql "$AUTH_DB" < "$SRC/sql/base/realmd.sql"
                    sql "$CHAR_DB" < "$SRC/sql/base/characters.sql"
                    if [ -e "$SRC/sql/base/logs.sql" ]; then sql "$LOGS_DB" < "$SRC/sql/base/logs.sql"; fi
                fi ;;
            vmangos)
                if [ "$MODE" = update ]; then
                    # vMaNGOS' migrations, in order, each to its database (each checks itself whether it ran already)
                    for f in $(ls "$SRC/sql/migrations"/*.sql 2>/dev/null | sort); do
                        case "$f" in
                            *_world.sql)      sql "$WORLD_DB" < "$f" ;;
                            *_characters.sql) sql "$CHAR_DB"  < "$f" ;;
                            *_logon.sql)      sql "$AUTH_DB"  < "$f" ;;
                            *_logs.sql)       sql "$LOGS_DB"  < "$f" ;;
                        esac
                    done
                    echo "Migrations applied"
                else
                # vMaNGOS' full databases (db_latest), one dump each
                url=$(release vmangos/core '/db_latest/db-[0-9a-f]+\.zip$')
                [ -n "$url" ] || { echo "No vMaNGOS database release found"; false; }
                rm -rf "$TRION_WORK/db"; mkdir -p "$TRION_WORK/db"
                unzip -oq "$(fetch "$url")" -d "$TRION_WORK/db"
                d=$(dirname "$(find "$TRION_WORK/db" -name mangos.sql | head -n1)")
                sql "$AUTH_DB"  < "$d/logon.sql"
                sql "$WORLD_DB" < "$d/mangos.sql"
                sql "$CHAR_DB"  < "$d/characters.sql"
                sql "$LOGS_DB"  < "$d/logs.sql"
                fi ;;
            ascemu)
                # AscEmu's servers apply the updates in sql/<database>/updates (installed next to them) by themselves
                # each time they start, so only the bases are imported here: logon and character from the source, the
                # world from the source too when it has one, else OneDB's world_base.zip (AscEmu's world database).
                # A first build starts from empty databases, so one that failed half way can be built again.
                if [ "$MODE" != update ]; then
                    wipe() { local t; for t in $(sql -N -e "SHOW TABLES" "$1"); do sql "$1" -e "SET FOREIGN_KEY_CHECKS = 0; DROP TABLE IF EXISTS \`$t\`"; done; }
                    base="$SRC/sql/world/world_base.sql"
                    if [ ! -e "$base" ]; then
                        rm -rf "$TRION_WORK/db"; mkdir -p "$TRION_WORK/db"
                        echo "Downloading OneDB's world database"
                        curl -fsSL --retry 3 -o "$TRION_WORK/db/world_base.zip" https://github.com/AscEmu/OneDB/raw/master/world_base.zip
                        unzip -oq "$TRION_WORK/db/world_base.zip" -d "$TRION_WORK/db"
                        base=$(find "$TRION_WORK/db" -type f -name world_base.sql | head -n1)
                        [ -n "$base" ] || { echo "OneDB's world_base.zip holds no world_base.sql"; false; }
                    fi
                    for pair in "$AUTH_DB:$SRC/sql/logon/logon_base.sql" "$CHAR_DB:$SRC/sql/character/character_base.sql" "$WORLD_DB:$base"; do
                        db="${pair%%:*}"; f="${pair#*:}"
                        [ -e "$f" ] || { echo "$f is missing"; false; }
                        echo "Importing $(basename "$f") into $db"
                        wipe "$db"
                        sql "$db" < "$f"
                    done
                    rm -rf "$TRION_WORK/db"
                else
                    echo "AscEmu applies the updates in $TRION_INSTALL/sql when its servers start"
                fi
                # The realm at the logon server, with the password world.conf has
                rp=$(grep -oE 'RemotePassword[[:space:]]*=[[:space:]]*"[A-Za-z0-9_]+"' "$ETC/world.conf" 2>/dev/null | grep -oE '"[^"]+"' | tr -d '"' | head -n1 || true)
                if [ -n "$rp" ]; then
                    sql "$AUTH_DB" -e "INSERT INTO realms (id, password, status) VALUES (1, '$rp', 0) ON DUPLICATE KEY UPDATE password = '$rp'"
                else
                    echo "world.conf has no plain RemotePassword: the realm's row in $AUTH_DB.realms is left as it is"
                fi ;;
            *)  [ -s "$TRION_WORK/sql-imports.txt" ] || warn "A custom core: fill its databases by hand ($AUTH_DB, $WORLD_DB, $CHAR_DB, $LOGS_DB)" ;;
        esac
        # The user's SQL (checked "database|source" lines), on the first build only, after the core's own, in order:
        # a file or folder of the source (every .sql in a folder, by name) or an https .sql/.gz/.zip/.7z
        if [ "$MODE" != update ]; then
            n=0
            while IFS='|' read -r db source; do
                [ -n "$db" ] || continue
                case "$db" in auth) name="$AUTH_DB" ;; world) name="$WORLD_DB" ;; characters) name="$CHAR_DB" ;; logs) name="$LOGS_DB" ;; hotfixes) name="$HOTFIX_DB" ;; *) continue ;; esac
                n=$((n + 1)); files=()
                case "$source" in
                    https://*)
                        f=$(fetch "$source"); x="$TRION_WORK/sqlimport/$n"; rm -rf "$x"; mkdir -p "$x"
                        case "$f" in
                            *.zip|*.ZIP) unzip -oq "$f" -d "$x" ;;
                            *.7z)  7z x -y -o"$x" "$f" >/dev/null ;;
                            *.gz)  gunzip -c "$f" > "$x/import.sql" ;;
                            *)     cp "$f" "$x/import.sql" ;;
                        esac
                        mapfile -t files < <(find "$x" -type f -iname '*.sql' | sort) ;;
                    *)
                        p=$(realpath -m "$SRC/$source")
                        case "$p" in "$SRC"/*) ;; *) echo "$source is outside the source"; false ;; esac
                        if [ -d "$p" ]; then mapfile -t files < <(find "$p" -maxdepth 1 -type f -iname '*.sql' | sort)
                        elif [ -f "$p" ]; then files=("$p")
                        else echo "$source is not in the source"; false; fi ;;
                esac
                [ "${#files[@]}" -gt 0 ] || { echo "$source holds no .sql file"; false; }
                for f in "${files[@]}"; do echo "Importing ${f#$TRION_WORK/} into $name"; sql "$name" < "$f"; done
            done < "$TRION_WORK/sql-imports.txt"
            rm -rf "$TRION_WORK/sqlimport"
        fi
        exec 1>&4 2>&5; INDB=""
        echo "Databases ready"
        if [ "$TRION_KIND" = ascemu ]; then
            :   # its realm's name is in world.conf (Realm1), not in a table
        elif [ "$TRION_KIND" != other ]; then
            sql "$AUTH_DB" -e "UPDATE realmlist SET name = '$REALM_NAME' WHERE id = 1" || warn "Could not set the realm's name"
        else
            sql "$AUTH_DB" -e "UPDATE realmlist SET name = '$REALM_NAME' WHERE id = 1" 2>/dev/null || true
        fi
        case "$TRION_KIND" in
            azerothcore|trinitycore)
                # Offline until its world server is ready. A world server stopped while loading (dbimport above) leaves
                # flag 1, which the authserver's own "offline" bit turns into 3, a realm it skips: it would exit
                sql "$AUTH_DB" -e "UPDATE realmlist SET flag = 2 WHERE id = 1" || warn "Could not reset the realm's flag" ;;
        esac

        step done
        mark "##RESULT ok"
        """;
}
