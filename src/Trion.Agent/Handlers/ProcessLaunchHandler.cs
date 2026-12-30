using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Trion.Agent.Security;
using Trion.Core.Agent;
using Trion.Core.Logging;

namespace Trion.Agent.Handlers;

/// <summary>
/// Validates and launches an emulator process on behalf of Trion.Web.
/// Security: the executable path and every argument are checked against
/// <see cref="CommandAllowlist"/> before a process is started.
/// The process is started without a shell (UseShellExecute = false) and
/// with stdout/stderr redirected to the logger.
///
/// Linux: a game server is not the agent's child (the agent is root, in its own sandbox).
/// It runs as a transient unit of its own (<see cref="UnitName"/>, through systemd-run) as
/// the user who owns the executable (never root), with a sandbox (<see cref="SandboxProperties"/>);
/// its output goes to the journal (journalctl -u trion-server-...). A unit that already runs
/// is handed back instead of started twice, so a restarted Trion finds its servers again.
/// </summary>
public sealed class ProcessLaunchHandler
{
    private readonly CommandAllowlist _allowlist;
    private readonly ILogger          _log;

    public ProcessLaunchHandler(CommandAllowlist allowlist, TrionLogger trionLogger)
    {
        _allowlist = allowlist;
        _log       = trionLogger.CreateLogger(nameof(ProcessLaunchHandler));
    }

    public Task<LaunchProcessResponse> HandleAsync(LaunchProcessCommand cmd, CancellationToken ct = default)
    {
        // -- Security gate ----------------------------------------------------
        if (!_allowlist.IsPermitted(cmd.ExecutablePath, cmd.Arguments))
        {
            _log.LogWarning("Launch rejected -- not in allowlist: {Path}", cmd.ExecutablePath);
            return Task.FromResult(new LaunchProcessResponse(
                Success: false, Pid: null, StartTime: null,
                ErrorMessage: "Executable or arguments not permitted"));
        }

        var workDir = cmd.WorkingDirectory
                      ?? Path.GetDirectoryName(cmd.ExecutablePath)
                      ?? AppContext.BaseDirectory;

        if (OperatingSystem.IsLinux() && CommandAllowlist.IsGameExecutable(cmd.ExecutablePath))
            return LaunchUnitAsync(cmd, workDir, ct);

        // Windows: the program runs with the agent's rights, so an elevated agent starts only what
        // ordinary users cannot change (security.md S-08)
        if (OperatingSystem.IsWindows() && AgentIntegrityGuard.IsElevated() &&
            AgentIntegrityGuard.WhyNotStartElevated(cmd.ExecutablePath) is { } unsafeReason)
        {
            _log.LogWarning("Launch rejected -- {Reason}", unsafeReason);
            return Task.FromResult(new LaunchProcessResponse(
                Success: false, Pid: null, StartTime: null, ErrorMessage: unsafeReason));
        }

        var psi = new ProcessStartInfo
        {
            FileName               = cmd.ExecutablePath,
            WorkingDirectory       = workDir,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
        };

        // Use ArgumentList -- never the single Arguments string -- to avoid shell injection
        foreach (var arg in cmd.Arguments)
            psi.ArgumentList.Add(arg);

        Process process;
        try
        {
            process = Process.Start(psi)
                      ?? throw new InvalidOperationException("Process.Start returned null");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to start process: {Path}", cmd.ExecutablePath);
            return Task.FromResult(new LaunchProcessResponse(
                Success: false, Pid: null, StartTime: null,
                ErrorMessage: ex.Message));
        }

        // Relay stdout/stderr to logger -- fire and forget
        var procName = Path.GetFileNameWithoutExtension(cmd.ExecutablePath);
        _ = RelayStreamAsync(process.StandardOutput, procName, isError: false);
        _ = RelayStreamAsync(process.StandardError,  procName, isError: true);

        _log.LogInformation("Launched {Name} (PID {Pid})", procName, process.Id);

        return Task.FromResult(new LaunchProcessResponse(
            Success:      true,
            Pid:          process.Id,
            StartTime:    process.StartTime.ToUniversalTime(),
            ErrorMessage: null));
    }

    private async Task RelayStreamAsync(StreamReader reader, string name, bool isError)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                if (isError)
                    _log.LogError("[{Name}] {Line}", name, line);
                else
                    _log.LogInformation("[{Name}] {Line}", name, line);
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Stream relay ended for {Name}", name);
        }
    }

    // -- Linux: a unit per game server ------------------------------------------------------

    private const string SystemdRun = "/usr/bin/systemd-run";
    private const string Systemctl  = "/usr/bin/systemctl";

    private async Task<LaunchProcessResponse> LaunchUnitAsync(LaunchProcessCommand cmd, string workDir, CancellationToken ct)
    {
        var unit = UnitName(cmd.ExecutablePath);
        if (await MainPidAsync(unit, ct) is { } running && StartTime(running) is { } runningSince)
        {
            _log.LogInformation("{Unit} already runs (PID {Pid}); handing it back", unit, running);
            return new LaunchProcessResponse(true, running, runningSince, null);
        }

        if (!File.Exists(cmd.ExecutablePath))
            return Failed($"{cmd.ExecutablePath} does not exist.");
        if (!IsElf(cmd.ExecutablePath))
            return Failed($"{Path.GetFileName(cmd.ExecutablePath)} is not a Linux program (a Windows build?). Install a Linux build of this repack.");

        var owner = await OwnerAsync(cmd.ExecutablePath, ct);
        if (owner is not { } o)
            return Failed($"Cannot read who owns {cmd.ExecutablePath}.");
        if (o.Uid == 0)
            return Failed($"{cmd.ExecutablePath} belongs to root. Trion does not run game servers as root: give the folder to the user that should run it (chown).");

        var (code, output) = await RunAsync([SystemdRun, .. UnitArguments(unit, o.Uid, o.Gid, workDir, cmd.ExecutablePath), "--", cmd.ExecutablePath, .. cmd.Arguments], ct);
        if (code != 0)
            return Failed($"systemd-run failed ({code}): {output.Trim()}");

        // --service-type=exec returns once the program runs; it may still end right away
        if (await MainPidAsync(unit, ct) is not { } pid || StartTime(pid) is not { } started)
            return Failed($"{Path.GetFileName(cmd.ExecutablePath)} ended right after it started. See: journalctl -u {unit}");

        _log.LogInformation("Launched {Unit} (PID {Pid}, uid {Uid})", unit, pid, o.Uid);
        return new LaunchProcessResponse(true, pid, started, null);
    }

    /// <summary>"trion-server-worldserver-1a2b3c4d": the program's name and a hash of its path, one unit per executable.</summary>
    public static string UnitName(string executablePath)
    {
        var name = new string(Path.GetFileNameWithoutExtension(executablePath).ToLowerInvariant()
                                  .Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9').ToArray());
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(executablePath)))[..8];
        return $"trion-server-{(name.Length == 0 ? "game" : name)}-{hash}";
    }

    /// <summary>systemd-run's options before "--": the unit, its user and folder, and the sandbox.</summary>
    public static string[] UnitArguments(string unit, int uid, int gid, string workDir, string executablePath) =>
    [
        $"--unit={unit}", "--collect", "--quiet", "--service-type=exec",
        $"--uid={uid}", $"--gid={gid}",
        $"--property=WorkingDirectory={workDir}",
        .. SandboxProperties(executablePath).Select(p => $"--property={p}"),
    ];

    /// <summary>
    /// What a game server may not do: gain privileges, write the system (/usr, /etc, /boot) or read
    /// Trion's keys, settings and modules. Home folders are read-only, unless the server lives in one.
    /// </summary>
    public static IEnumerable<string> SandboxProperties(string executablePath)
    {
        yield return "NoNewPrivileges=yes";
        yield return "PrivateTmp=yes";
        yield return "ProtectSystem=full";
        if (!executablePath.StartsWith("/home/", StringComparison.Ordinal) && !executablePath.StartsWith("/root/", StringComparison.Ordinal))
            yield return "ProtectHome=read-only";
        yield return "InaccessiblePaths=-/etc/trion -/var/lib/trion/keys -/var/lib/trion/agent-secrets.json -/var/lib/trion/.secrets " +
                     "-/var/lib/trion/trion-db.json -/var/lib/trion/settings.db -/var/lib/trion/plugins";
    }

    private static async Task<int?> MainPidAsync(string unit, CancellationToken ct)
    {
        var (code, output) = await RunAsync([Systemctl, "show", "-p", "MainPID", "--value", unit], ct);
        return code == 0 && int.TryParse(output.Trim(), out var pid) && pid > 0 ? pid : null;
    }

    private static async Task<(int Uid, int Gid)?> OwnerAsync(string path, CancellationToken ct)
    {
        var (code, output) = await RunAsync(["/usr/bin/stat", "-c", "%u:%g", "--", path], ct);
        var parts = output.Trim().Split(':');
        return code == 0 && parts.Length == 2 && int.TryParse(parts[0], out var uid) && int.TryParse(parts[1], out var gid)
            ? (uid, gid) : null;
    }

    private static DateTimeOffset? StartTime(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited ? null : new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A Linux program (ELF), not a Windows .exe or a text file.</summary>
    public static bool IsElf(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> magic = stackalloc byte[4];
            return f.Read(magic) == 4 && magic.SequenceEqual("\u007fELF"u8);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(int Code, string Output)> RunAsync(string[] argv, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(argv[0]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{argv[0]} could not be started.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await stdout + await stderr);
    }

    private static LaunchProcessResponse Failed(string message) => new(false, null, null, message);
}
