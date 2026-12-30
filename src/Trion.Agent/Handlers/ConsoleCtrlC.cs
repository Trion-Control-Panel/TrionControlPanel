using System.Runtime.InteropServices;

namespace Trion.Agent.Handlers;

/// <summary>
/// Windows: Ctrl+C to a console program started without a window (a game server), so it shuts down by itself (a world
/// server saves its players then), as pressing Ctrl+C in its window would. A process can be attached to one console
/// only, so this runs in a short-lived copy of the agent (<c>Trion.Agent --ctrl-c &lt;pid&gt;</c>), never the agent itself.
/// </summary>
internal static class ConsoleCtrlC
{
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

    private const uint CtrlCEvent = 0;

    /// <summary>True when the event was sent to the program's console.</summary>
    public static bool Send(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        FreeConsole();
        if (!AttachConsole((uint)pid)) return false;
        // Ignore it here: it goes to every process on that console, this one too
        SetConsoleCtrlHandler(IntPtr.Zero, true);
        var sent = GenerateConsoleCtrlEvent(CtrlCEvent, 0);
        Thread.Sleep(500);
        FreeConsole();
        return sent;
    }
}
