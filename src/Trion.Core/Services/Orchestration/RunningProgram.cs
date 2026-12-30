using System.Diagnostics;

namespace Trion.Core.Services.Orchestration;

/// <summary>Looks through the machine's processes for one running a given program file.</summary>
public static class RunningProgram
{
    /// <summary>
    /// The process whose program is exactly <paramref name="executablePath"/> (the oldest, when several): its PID
    /// and start time, as Trion Agent wants them to stop it. Null when none runs, or off Windows.
    /// </summary>
    public static (int Pid, DateTimeOffset StartedAt)? Find(string executablePath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(executablePath)) return null;

        var wanted = Path.GetFullPath(executablePath);
        (int Pid, DateTimeOffset StartedAt)? found = null;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(wanted)))
        {
            using (process)
            {
                try
                {
                    if (process.HasExited) continue;
                    var path = process.MainModule?.FileName;
                    if (path is null || !string.Equals(Path.GetFullPath(path), wanted, StringComparison.OrdinalIgnoreCase)) continue;
                    var started = new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
                    if (found is null || started < found.Value.StartedAt) found = (process.Id, started);
                }
                // Another user's process, or one that ended meanwhile: not one Trion can take back
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        return found;
    }
}
