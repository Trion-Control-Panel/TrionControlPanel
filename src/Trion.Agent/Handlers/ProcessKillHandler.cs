using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Trion.Core.Agent;
using Trion.Core.Logging;
using Trion.Agent.Security;

namespace Trion.Agent.Handlers;

/// <summary>
/// Handles <c>kill_process</c> and <c>is_process_alive</c> agent commands.
/// PID-reuse guard: the caller must supply the expected process start time;
/// if the actual start time differs the operation is rejected.
/// A process first gets the signal to shut down by itself (a world server saves its players then): SIGTERM on Linux,
/// Ctrl+C to its console on Windows (<see cref="ConsoleCtrlC"/>). Only when it still runs after <see cref="GracePeriod"/>
/// (it hangs) is it killed.
/// </summary>
public sealed class ProcessKillHandler
{
    private static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(90);
    private const int SigTerm = 15;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    private readonly ILogger _log;

    public ProcessKillHandler(TrionLogger trionLogger)
    {
        _log = trionLogger.CreateLogger(nameof(ProcessKillHandler));
    }

    // -- Kill -----------------------------------------------------------------

    public async Task<KillProcessResponse> HandleAsync(KillProcessCommand cmd, CancellationToken ct = default)
    {
        if (Check(cmd) is { } refused) return refused;

        if (OperatingSystem.IsLinux() && kill(cmd.Pid, SigTerm) == 0
            || OperatingSystem.IsWindows() && await SendCtrlCAsync(cmd.Pid, ct))
        {
            var deadline = DateTime.UtcNow + GracePeriod;
            while (DateTime.UtcNow < deadline && IsAlive(cmd.Pid, cmd.ExpectedStartTime))
                await Task.Delay(500, ct);
            if (!IsAlive(cmd.Pid, cmd.ExpectedStartTime))
            {
                _log.LogInformation("PID {Pid} shut down by itself", cmd.Pid);
                return new KillProcessResponse(Success: true, ErrorMessage: null);
            }
            _log.LogWarning("PID {Pid} still runs {Seconds} s after it was told to shut down; killing it", cmd.Pid, GracePeriod.TotalSeconds);
        }

        return Kill(cmd);
    }

    // Windows: a copy of the agent sends the Ctrl+C (see ConsoleCtrlC); false when it could not
    private async Task<bool> SendCtrlCAsync(int pid, CancellationToken ct)
    {
        try
        {
            var self = Environment.ProcessPath;
            if (self is null) return false;
            var psi = new ProcessStartInfo(self) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("--ctrl-c");
            psi.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var helper = Process.Start(psi);
            if (helper is null) return false;
            await helper.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
            var sent = helper.ExitCode == 0;
            if (sent) _log.LogInformation("Sent Ctrl+C to PID {Pid}; waiting up to {Seconds} s for it to shut down", pid, GracePeriod.TotalSeconds);
            else      _log.LogWarning("Could not send Ctrl+C to PID {Pid}; killing it", pid);
            return sent;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or TimeoutException)
        {
            _log.LogWarning(ex, "Could not send Ctrl+C to PID {Pid}", pid);
            return false;
        }
    }

    /// <summary>Null when the process exists and started when expected, else why not.</summary>
    private KillProcessResponse? Check(KillProcessCommand cmd)
    {
        Process? process;
        try
        {
            process = Process.GetProcessById(cmd.Pid);
        }
        catch (ArgumentException)
        {
            return new KillProcessResponse(Success: false, ErrorMessage: $"No process with PID {cmd.Pid}");
        }

        using (process)
        {
            try
            {
                var actualStart = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
                if (Math.Abs((actualStart - cmd.ExpectedStartTime).TotalSeconds) <= 1.0)
                {
                    // Only what the agent starts can be stopped through it: a game server or an
                    // extraction tool, never sshd, the database or any other process on the machine.
                    if (IsGameProcess(process)) return null;
                    _log.LogWarning("PID {Pid} is not a game server process; not killing it", cmd.Pid);
                    return new KillProcessResponse(Success: false, ErrorMessage: "Not a game server process.");
                }
                _log.LogWarning("PID {Pid} start-time mismatch: expected {Expected}, actual {Actual}",
                    cmd.Pid, cmd.ExpectedStartTime, actualStart);
                return new KillProcessResponse(Success: false, ErrorMessage: "PID start time mismatch -- possible PID reuse");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Cannot read StartTime for PID {Pid}", cmd.Pid);
                return new KillProcessResponse(Success: false, ErrorMessage: "Cannot verify process start time");
            }
        }
    }

    private static bool IsAlive(int pid, DateTimeOffset expectedStart)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited
                && Math.Abs((new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero) - expectedStart).TotalSeconds) <= 1.0;
        }
        catch
        {
            return false;
        }
    }

    // Checked again: the process may have ended (and its PID been reused) during the grace period
    private KillProcessResponse Kill(KillProcessCommand cmd)
    {
        if (Check(cmd) is { } refused) return refused;
        try
        {
            using var process = Process.GetProcessById(cmd.Pid);
            process.Kill(entireProcessTree: true);
            // Ended, not only told to: what follows a stop (an update or uninstall replacing its files, a restart)
            // must not meet the program still in use
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
                _log.LogWarning("PID {Pid} was killed but has not ended after 10 s", cmd.Pid);
            _log.LogInformation("Killed PID {Pid}", cmd.Pid);
            return new KillProcessResponse(Success: true, ErrorMessage: null);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to kill PID {Pid}", cmd.Pid);
            return new KillProcessResponse(Success: false, ErrorMessage: ex.Message);
        }
    }

    /// <summary>The program the process runs, by its file name (see <see cref="CommandAllowlist.IsGameExecutable"/>).</summary>
    private static bool IsGameProcess(Process process)
    {
        try
        {
            string? path;
            if (OperatingSystem.IsLinux())
            {
                // A program replaced on disk while it runs reads "<path> (deleted)"
                path = new FileInfo($"/proc/{process.Id}/exe").LinkTarget;
                const string deleted = " (deleted)";
                if (path is not null && path.EndsWith(deleted, StringComparison.Ordinal)) path = path[..^deleted.Length];
            }
            else
            {
                path = process.MainModule?.FileName;
            }
            return !string.IsNullOrEmpty(path) && CommandAllowlist.IsGameExecutable(path);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;   // cannot tell what it is: not ours to kill
        }
    }

    // -- Is-alive probe --------------------------------------------------------

    public Task<IsProcessAliveResponse> IsAliveAsync(IsProcessAliveCommand cmd, CancellationToken ct = default)
    {
        Process? process;
        try
        {
            process = Process.GetProcessById(cmd.Pid);
        }
        catch (ArgumentException)
        {
            return Task.FromResult(new IsProcessAliveResponse(Alive: false));
        }

        using (process)
        {
            if (process.HasExited)
                return Task.FromResult(new IsProcessAliveResponse(Alive: false));

            DateTimeOffset actualStart;
            try
            {
                actualStart = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
            }
            catch
            {
                return Task.FromResult(new IsProcessAliveResponse(Alive: false));
            }

            var diff = Math.Abs((actualStart - cmd.ExpectedStartTime).TotalSeconds);
            return Task.FromResult(new IsProcessAliveResponse(Alive: diff <= 1.0));
        }
    }
}
