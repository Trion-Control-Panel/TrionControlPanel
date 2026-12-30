using System.Diagnostics;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Hosting.WindowsServices;
using Trion.Core.Logging;

namespace Trion.Web.Services;

/// <summary>
/// Restarts Trion Control Panel so module installs, updates and removals take effect (modules
/// register their services at startup, so they cannot be loaded into a running app).
///
/// - Windows service: a detached PowerShell waits for this process to exit, then
///   starts the "TrionWeb" service again (the same rights the self-updater relies on).
/// - systemd: exits with a failure code; trion-web.service has Restart=on-failure.
/// - Anything else (portable Trion.Web.exe, the Trion window, dotnet run): a detached
///   helper waits for this process to exit and starts the same executable again, with
///   the same arguments, folder and environment.
/// </summary>
public sealed class TrionWebRestarter
{
    private const string ServiceName = "TrionWeb";

    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger                  _log;

    public TrionWebRestarter(IHostApplicationLifetime lifetime, TrionLogger trionLogger)
    {
        _lifetime = lifetime;
        _log      = trionLogger.CreateLogger(nameof(TrionWebRestarter));
    }

    /// <summary>Schedules the restart and stops the app a moment later. Returns an error, or null.</summary>
    public string? Restart()
    {
        try
        {
            var pid = Environment.ProcessId;

            if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
            {
                StartDetached("powershell.exe",
                    "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-Command",
                    $"Wait-Process -Id {pid} -Timeout 120 -ErrorAction SilentlyContinue; Start-Service -Name {ServiceName}");
            }
            else if (SystemdHelpers.IsSystemdService())
            {
                // Restart=on-failure brings the unit back after RestartSec
                Environment.ExitCode = 75;
            }
            else
            {
                var exe = Environment.ProcessPath
                       ?? throw new InvalidOperationException("The path of the running program is unknown.");
                var args = Environment.GetCommandLineArgs().Skip(1).ToArray();

                if (OperatingSystem.IsWindows())
                {
                    var argList = args.Length == 0 ? "" :
                        " -ArgumentList " + string.Join(",", args.Select(PsQuote));
                    StartDetached("powershell.exe",
                        "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-Command",
                        $"Wait-Process -Id {pid} -Timeout 120 -ErrorAction SilentlyContinue; " +
                        $"Start-Process -FilePath {PsQuote(exe)}{argList} " +
                        $"-WorkingDirectory {PsQuote(Environment.CurrentDirectory)} -WindowStyle Hidden");
                }
                else
                {
                    var cmd = string.Join(" ", new[] { exe }.Concat(args).Select(ShQuote));
                    StartDetached("/bin/sh", "-c",
                        $"while kill -0 {pid} 2>/dev/null; do sleep 1; done; cd {ShQuote(Environment.CurrentDirectory)} && nohup {cmd} >/dev/null 2>&1 &");
                }
            }

            _log.LogWarning("Restarting Trion Control Panel (requested from Modules).");
            _ = Task.Delay(TimeSpan.FromSeconds(1)).ContinueWith(_ => _lifetime.StopApplication());
            return null;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not schedule the Trion Control Panel restart.");
            return $"Could not restart Trion Control Panel: {ex.Message}. Restart it yourself to apply the changes.";
        }
    }

    private static void StartDetached(string fileName, params string[] args)
    {
        var psi = new ProcessStartInfo { FileName = fileName, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var _ = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {fileName}.");
    }

    private static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";
    private static string ShQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";
}
