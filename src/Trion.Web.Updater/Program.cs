using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Trion.Core.Services.Update;

// Privileged helper that actually performs a Trion Control Panel self-update: stop the
// service, back up the current install, extract the staged release, start the
// service again, and roll back automatically if anything fails.
//
// Windows: launched directly by Trion.Web as a child process (the Windows
// Service normally has enough privilege for this itself).
// Linux: launched as trion-web-updater@<escaped-path>.service (root, no
// sandboxing) -- see deploy/linux/. Never run this by hand as an unprivileged
// user on Linux; it will fail to stop/start the systemd unit.
// Since 2026-12-12 Trion updates only from its setup packages: on Linux that is TrionSetup-X-linux.tar.gz, whose
// install.sh this program runs (ApplyLinuxSetupAsync); on Windows the next TrionSetup runs by itself and this
// program is not used. The archive path below stays for installs that still hand it a TrionWeb archive.

var apply      = GetArg(args, "--apply");
var installDir = GetArg(args, "--install-dir");
var service    = GetArg(args, "--service");
var owner      = GetArg(args, "--owner") ?? "trion:trion";

if (apply is null || installDir is null || service is null)
{
    Console.Error.WriteLine("Usage: Trion.Web.Updater --apply <archive> --install-dir <dir> --service <name> [--owner user:group]");
    return 2;
}

// Units installed before the fix pass the archive with %I, which unescapes the instance without its leading "/"
// (var/lib/trion/...; %f is the absolute path). Relative to the unit's WorkingDirectory that is never the archive.
if (!OperatingSystem.IsWindows() && !Path.IsPathRooted(apply) && !File.Exists(apply) && File.Exists("/" + apply))
    apply = "/" + apply;

installDir = installDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

// Windows: this program is started from <install>\updater, and Windows lets nobody replace the files of a
// program that runs. So it copies itself out of the install folder first and goes on from the copy.
if (OperatingSystem.IsWindows() && !args.Contains("--relocated") && Relocate(args, installDir) is { } moved)
    return moved;
var logPath = Path.Combine(Path.GetDirectoryName(installDir) ?? installDir, "trion-web-update.log");

void Log(string msg)
{
    var line = $"{DateTimeOffset.UtcNow:O} {msg}";
    Console.WriteLine(line);
    try { File.AppendAllText(logPath, line + Environment.NewLine); } catch { /* logging is best-effort */ }
}

Log($"=== Update start === apply={apply} installDir={installDir} service={service}");

if (!File.Exists(apply))
{
    Log($"ERROR: archive not found: {apply}");
    return 1;
}

// The install package: its own install.sh replaces Trion.Web, Trion Agent and the units
if (!OperatingSystem.IsWindows() && Regex.Match(Path.GetFileName(apply), @"^TrionSetup-(\d{1,9}(?:\.\d{1,9}){3})-linux\.tar\.gz$") is { Success: true } setupMatch)
{
    var code = await ApplyLinuxSetupAsync(apply, setupMatch.Groups[1].Value, installDir, Log);
    if (code == 0) CleanStaging(apply);
    return code;
}

// -- 0. Verify the release signature -----------------------------------------
// The staging dir is writable by the unprivileged service user (and on Linux that
// user may start this unit with any path), so: copy the archive into a directory
// only we can write, verify that copy, and install from that same copy.
// The name is TrionWeb-<version>-<os>.<ext> (TrionWebUpdateService.DownloadAsync);
// version and os are part of the signed payload, so trusting the name is safe.
var staged     = apply;
var nameMatch  = Regex.Match(Path.GetFileName(staged), @"^TrionWeb-(\d{1,9}(?:\.\d{1,9}){3})-(windows|linux)\.(zip|tar\.gz)$");
var expectedOs = OperatingSystem.IsWindows() ? "windows" : "linux";
if (!nameMatch.Success || nameMatch.Groups[2].Value != expectedOs)
{
    Log($"ERROR: unexpected archive name: {Path.GetFileName(staged)}");
    return 1;
}
var newVersion = nameMatch.Groups[1].Value;

var privateDir = Directory.CreateTempSubdirectory("trion-web-update-");   // 0700 on Unix
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try { privateDir.Delete(recursive: true); } catch { /* best effort */ }
};
apply = Path.Combine(privateDir.FullName, Path.GetFileName(staged));

try
{
    File.Copy(staged, apply);
    var sigPath   = staged + ".sig";
    var signature = File.Exists(sigPath) ? File.ReadAllText(sigPath) : null;

    if (!ReleaseSignature.Verify(apply, newVersion, expectedOs, signature))
    {
        Log(signature is null
            ? "ERROR: release has no signature file; refusing to install."
            : "ERROR: release signature is invalid; refusing to install.");
        return 1;
    }

    var installedVersion = InstalledVersion(installDir);
    if (installedVersion is not null && Version.Parse(newVersion) < installedVersion)
    {
        Log($"ERROR: refusing to downgrade {installedVersion} -> {newVersion}.");
        return 1;
    }
    Log($"Signature verified for {newVersion} ({expectedOs}).");
}
catch (Exception ex)
{
    Log($"ERROR: signature check failed: {ex.Message}");
    return 1;
}

// -- 1. Verify archive integrity before touching anything -------------------
try
{
    if (OperatingSystem.IsWindows())
    {
        using var zip = ZipFile.OpenRead(apply);
        if (zip.Entries.Count == 0) throw new InvalidOperationException("Archive is empty.");
    }
    else
    {
        await using var fs = File.OpenRead(apply);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var reader    = new TarReader(gz);
        if (await reader.GetNextEntryAsync() is null) throw new InvalidOperationException("Archive is empty.");
    }
    Log("Archive verified.");
}
catch (Exception ex)
{
    Log($"ERROR: archive verification failed: {ex.Message}");
    return 1;
}

// -- 2. Stop the service ------------------------------------------------------
try
{
    await StopServiceAsync(service, Log);
}
catch (Exception ex)
{
    Log($"ERROR: failed to stop service: {ex.Message}");
    return 1;
}

// -- 3. Back up the current install, extract the new one ---------------------
var backupDir = $"{installDir}.bak-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";

try
{
    if (OperatingSystem.IsWindows())
    {
        // On Windows the install folder is also where Trion keeps its data (settings, keys, modules, repacks,
        // the web server), and programs run from inside it: it is never moved away. Each file of the release
        // replaces the one that is there, after that one was copied to the backup folder.
        Log($"Replacing the program files in {installDir} (the files they replace go to {backupDir})");
        ReplaceFiles(apply, installDir, backupDir);
    }
    else
    {
        if (Directory.Exists(installDir))
        {
            Log($"Backing up {installDir} -> {backupDir}");
            Directory.Move(installDir, backupDir);
        }
        Directory.CreateDirectory(installDir);

        Log($"Extracting {apply} -> {installDir}");
        await using var fs = File.OpenRead(apply);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gz, installDir, overwriteFiles: true);

        await RunAsync("chown", ["-R", owner, installDir], Log);

        var mainExe = Path.Combine(installDir, "Trion.Web");
        if (File.Exists(mainExe))
            File.SetUnixFileMode(mainExe,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }
}
catch (Exception ex)
{
    Log($"ERROR: extraction failed, rolling back: {ex.Message}");
    RollBack(installDir, backupDir, Log);
    await TryStartServiceAsync(service, Log);
    return 1;
}

// -- 4. Start the service, confirm it actually comes up -----------------------
try
{
    await StartServiceAsync(service, Log);

    var healthy = await WaitForHealthyAsync(service, TimeSpan.FromSeconds(30), Log);
    if (!healthy)
        throw new InvalidOperationException("Service did not report Running within 30s.");
}
catch (Exception ex)
{
    Log($"ERROR: service failed to start after update, rolling back: {ex.Message}");
    RollBack(installDir, backupDir, Log);
    await TryStartServiceAsync(service, Log);
    return 1;
}

Log("=== Update applied successfully ===");

// Windows: the backup held only the replaced program files and has done its job
if (OperatingSystem.IsWindows())
{
    try { Directory.Delete(backupDir, recursive: true); } catch { /* not fatal */ }
}

CleanStaging(staged);

return 0;

// -- Helpers -------------------------------------------------------------------

// Best-effort cleanup of the staged archive's version folder.
// The path came from the caller (user trion): as root, delete only a real folder (no link anywhere in it)
// that holds nothing but the archive files.
static void CleanStaging(string staged)
{
    try
    {
        var stagingDir = Path.GetDirectoryName(Path.GetFullPath(staged))!;
        var linked = false;
        for (var d = new DirectoryInfo(stagingDir); d is not null; d = d.Parent)
            if (d.LinkTarget is not null) { linked = true; break; }
        if (!linked && Directory.GetDirectories(stagingDir).Length == 0)
        {
            foreach (var f in Directory.GetFiles(stagingDir))
                if (new FileInfo(f).LinkTarget is null) File.Delete(f);
            Directory.Delete(stagingDir, recursive: false);
        }
    }
    catch { /* not fatal */ }
}

// Linux, the install package (TrionSetup-X-linux.tar.gz): copied into a folder only root can write, its signature
// checked (os "linux-setup"), no downgrade, unpacked there, and its install.sh run. install.sh stops the services,
// replaces /opt/trion/web and /opt/trion/agent and the units, keeps /etc/trion/environment and the data, and starts
// and checks both services. When it fails, the programs from before come back and are started again.
static async Task<int> ApplyLinuxSetupAsync(string staged, string newVersion, string installDir, Action<string> log)
{
    var privateDir = Directory.CreateTempSubdirectory("trion-setup-");   // 0700
    try
    {
        var package = Path.Combine(privateDir.FullName, Path.GetFileName(staged));
        File.Copy(staged, package);
        var sigPath   = staged + ".sig";
        var signature = File.Exists(sigPath) ? File.ReadAllText(sigPath) : null;
        if (!ReleaseSignature.Verify(package, newVersion, "linux-setup", signature))
        {
            log(signature is null
                ? "ERROR: the install package has no signature file; refusing to install."
                : "ERROR: the install package's signature is invalid; refusing to install.");
            return 1;
        }
        if (InstalledVersion(installDir) is { } installed && Version.Parse(newVersion) < installed)
        {
            log($"ERROR: refusing to downgrade {installed} -> {newVersion}.");
            return 1;
        }
        log($"Signature verified for {newVersion} (linux-setup).");

        var unpacked = Path.Combine(privateDir.FullName, "package");
        Directory.CreateDirectory(unpacked);
        await using (var fs = File.OpenRead(package))
        await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(gz, unpacked, overwriteFiles: true);
        var script = Directory.EnumerateFiles(unpacked, "install.sh", SearchOption.AllDirectories).FirstOrDefault();
        if (script is null)
        {
            log("ERROR: the install package holds no install.sh.");
            return 1;
        }

        // What install.sh replaces, kept until it has succeeded
        var stamp   = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
        var folders = new[] { installDir, Path.Combine(Path.GetDirectoryName(installDir)!, "agent") }
            .Where(Directory.Exists).Select(dir => (Dir: dir, Backup: $"{dir}.bak-{stamp}")).ToList();
        foreach (var (dir, backup) in folders)
        {
            log($"Backing up {dir} -> {backup}");
            await RunAsync("cp", ["-a", dir, backup], log);
        }

        log($"Running {script}");
        var (exit, output) = await RunScriptAsync("bash", [script], Path.GetDirectoryName(script)!);
        if (!string.IsNullOrWhiteSpace(output)) log(output.TrimEnd());
        if (exit == 0)
        {
            foreach (var (_, backup) in folders)
                try { Directory.Delete(backup, recursive: true); } catch { /* not fatal */ }
            log("=== Update applied successfully ===");
            return 0;
        }

        log($"ERROR: install.sh exited {exit}, putting the programs from before back.");
        try { await RunAsync("systemctl", ["stop", "trion-web", "trion-agent"], log); } catch { /* may not run */ }
        foreach (var (dir, backup) in folders)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                Directory.Move(backup, dir);
            }
            catch (Exception ex) { log($"ERROR: could not put {dir} back: {ex.Message}. The copy is at {backup}."); }
        }
        foreach (var unit in new[] { "trion-agent", "trion-web" })
            try { await RunAsync("systemctl", ["start", unit], log); }
            catch (Exception ex) { log($"WARNING: {unit} did not start: {ex.Message}"); }
        return 1;
    }
    catch (Exception ex)
    {
        log($"ERROR: the update failed: {ex.Message}");
        return 1;
    }
    finally
    {
        try { privateDir.Delete(recursive: true); } catch { /* best effort */ }
    }
}

// Runs a program and returns its exit code with stdout and stderr together, in order
static async Task<(int Exit, string Output)> RunScriptAsync(string fileName, string[] args, string workingDir)
{
    var psi = new ProcessStartInfo
    {
        FileName               = fileName,
        WorkingDirectory       = workingDir,
        UseShellExecute        = false,
        RedirectStandardOutput = true,
        RedirectStandardError  = true,
        CreateNoWindow         = true,
    };
    foreach (var a in args) psi.ArgumentList.Add(a);

    var output = new System.Text.StringBuilder();
    using var proc = new Process { StartInfo = psi };
    proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
    proc.ErrorDataReceived  += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
    proc.Start();
    proc.BeginOutputReadLine();
    proc.BeginErrorReadLine();
    await proc.WaitForExitAsync();
    lock (output) return (proc.ExitCode, output.ToString());
}

static Version? InstalledVersion(string installDir)
{
    var dll = Path.Combine(installDir, "Trion.Web.dll");
    if (!File.Exists(dll)) return null;
    var v = FileVersionInfo.GetVersionInfo(dll).FileVersion;
    return Version.TryParse(v, out var parsed) ? parsed : null;
}

static string? GetArg(string[] args, string name)
{
    var idx = Array.IndexOf(args, name);
    return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
}

static async Task StopServiceAsync(string service, Action<string> log)
{
    if (OperatingSystem.IsWindows())
    {
        using var sc = new ServiceController(service);
        if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending)
        {
            log($"Stopping Windows service '{service}'...");
            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        }
    }
    else
    {
        log($"Stopping systemd unit '{service}'...");
        await RunAsync("systemctl", ["stop", service], log);
    }
}

static async Task StartServiceAsync(string service, Action<string> log)
{
    if (OperatingSystem.IsWindows())
    {
        using var sc = new ServiceController(service);
        log($"Starting Windows service '{service}'...");
        sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
    }
    else
    {
        log($"Starting systemd unit '{service}'...");
        await RunAsync("systemctl", ["start", service], log);
    }
}

static async Task TryStartServiceAsync(string service, Action<string> log)
{
    try { await StartServiceAsync(service, log); }
    catch (Exception ex) { log($"WARNING: rollback start also failed: {ex.Message}"); }
}

static async Task<bool> WaitForHealthyAsync(string service, TimeSpan timeout, Action<string> log)
{
    var deadline = DateTimeOffset.UtcNow + timeout;
    while (DateTimeOffset.UtcNow < deadline)
    {
        if (OperatingSystem.IsWindows())
        {
            using var sc = new ServiceController(service);
            sc.Refresh();
            if (sc.Status == ServiceControllerStatus.Running) return true;
        }
        else
        {
            try
            {
                var output = await RunAndCaptureAsync("systemctl", ["is-active", service]);
                if (output.Trim() == "active") return true;
            }
            catch { /* is-active exits non-zero while inactive -- keep polling */ }
        }

        await Task.Delay(TimeSpan.FromSeconds(1));
    }

    log("Health check timed out.");
    return false;
}

// Windows: starts a copy of this program from a temporary folder (only when it runs from inside the install
// folder) and returns the exit code to end with; null when it runs from elsewhere already.
static int? Relocate(string[] args, string installDir)
{
    var here = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
    var root = Path.GetFullPath(installDir) + Path.DirectorySeparatorChar;
    if (!(here + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;

    var temp = Path.GetTempPath();
    // Copies of earlier updates
    foreach (var old in Directory.GetDirectories(temp, "trion-web-updater-*"))
    {
        try { Directory.Delete(old, recursive: true); } catch { /* still running, or not ours to delete */ }
    }
    var copy = Path.Combine(temp, "trion-web-updater-" + Guid.NewGuid().ToString("N"));
    foreach (var file in Directory.GetFiles(here, "*", SearchOption.AllDirectories))
    {
        var target = Path.Combine(copy, Path.GetRelativePath(here, file));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target, overwrite: true);
    }

    var psi = new ProcessStartInfo
    {
        FileName = Path.Combine(copy, Path.GetFileName(Environment.ProcessPath!)), UseShellExecute = false, CreateNoWindow = true,
        WorkingDirectory = copy,
    };
    foreach (var a in args) psi.ArgumentList.Add(a);
    psi.ArgumentList.Add("--relocated");
    Process.Start(psi);
    return 0;
}

// Windows: every file of the release over the one in the install folder; what it replaces is kept in backupDir
// under the same relative path. A file another program still holds for a moment is tried again for 20 seconds.
static void ReplaceFiles(string archive, string installDir, string backupDir)
{
    var root = Path.GetFullPath(installDir) + Path.DirectorySeparatorChar;
    using var zip = ZipFile.OpenRead(archive);
    foreach (var entry in zip.Entries)
    {
        var target = Path.GetFullPath(Path.Combine(installDir, entry.FullName));
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"The archive names a file outside the install folder: {entry.FullName}");
        if (entry.Name.Length == 0)
        {
            Directory.CreateDirectory(target);
            continue;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target))
        {
            var kept = Path.Combine(backupDir, Path.GetRelativePath(installDir, target));
            Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
            File.Copy(target, kept, overwrite: true);
        }
        Retry(() => entry.ExtractToFile(target, overwrite: true));
    }
}

static void Retry(Action action)
{
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            action();
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 40)
        {
            Thread.Sleep(500);
        }
    }
}

static void RollBack(string installDir, string backupDir, Action<string> log)
{
    if (!Directory.Exists(backupDir))
    {
        log("No backup available to roll back to.");
        return;
    }

    if (OperatingSystem.IsWindows())
    {
        // The backup holds the program files that were replaced: they go back over the new ones
        try
        {
            foreach (var kept in Directory.GetFiles(backupDir, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(installDir, Path.GetRelativePath(backupDir, kept));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Retry(() => File.Copy(kept, target, overwrite: true));
            }
            log($"Rolled back: the program files from {backupDir} are in {installDir} again");
        }
        catch (Exception ex)
        {
            log($"ERROR: rollback itself failed: {ex.Message}. Manual recovery needed -- the replaced files are in {backupDir}.");
        }
        return;
    }

    try
    {
        if (Directory.Exists(installDir))
            Directory.Delete(installDir, recursive: true);

        Directory.Move(backupDir, installDir);
        log($"Rolled back {backupDir} -> {installDir}");
    }
    catch (Exception ex)
    {
        log($"ERROR: rollback itself failed: {ex.Message}. Manual recovery needed -- backup is at {backupDir}.");
    }
}

static async Task RunAsync(string fileName, string[] args, Action<string> log)
{
    var output = await RunAndCaptureAsync(fileName, args);
    if (!string.IsNullOrWhiteSpace(output)) log(output.Trim());
}

static async Task<string> RunAndCaptureAsync(string fileName, string[] args)
{
    var psi = new ProcessStartInfo
    {
        FileName               = fileName,
        UseShellExecute        = false,
        RedirectStandardOutput = true,
        RedirectStandardError  = true,
        CreateNoWindow         = true,
    };
    foreach (var a in args) psi.ArgumentList.Add(a);

    using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
    var stdout = await proc.StandardOutput.ReadToEndAsync();
    var stderr = await proc.StandardError.ReadToEndAsync();
    await proc.WaitForExitAsync();

    if (proc.ExitCode != 0)
        throw new InvalidOperationException($"'{fileName}' exited {proc.ExitCode}: {stderr}");

    return stdout;
}
