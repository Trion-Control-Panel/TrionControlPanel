using System.Diagnostics;

namespace Trion.Web.Window;

internal static class Program
{
    private const string MutexName = @"Local\TrionWindow";
    private const string ShowEvent = @"Local\TrionWindowShow";

    /// <summary>
    /// Trion.exe [--install-dir &lt;dir&gt;] [--url &lt;url&gt;] [--tray]
    /// --install-dir defaults to this exe's folder, --url to Trion Control Panel's configured address;
    /// --tray starts in the tray without opening the window (start with Windows).
    /// </summary>
    [STAThread]
    private static void Main(string[] args)
    {
        // A relative --install-dir is from this exe's folder (the development profile points at Trion.Web's build output)
        var installDir = Path.GetFullPath(GetArg(args, "--install-dir") ?? ".", AppContext.BaseDirectory);

        // Run from a copy so the self-updater can replace Trion.exe in the install folder
        if (RelaunchFromShadowCopy(args, installDir)) return;

        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var first);
        using var show  = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent);
        if (!first)
        {
            show.Set(); // bring the open window to the front instead
            return;
        }

        ApplicationConfiguration.Initialize();

        // The installed service is the one to show when it runs from this folder, or when no Trion.Web.exe is here
        // (a copy of Trion.exe somewhere else: the old Trion Desktop's path, which the installer points at this app)
        var url = GetArg(args, "--url");
        if (TrionServer.FindService() is { } service
            && (string.Equals(Path.GetFullPath(service.Dir).TrimEnd('\\'), installDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                || !File.Exists(Path.Combine(installDir, "Trion.Web.exe"))))
        {
            installDir = service.Dir;
            url      ??= service.Urls;
        }

        using var server = new TrionServer(installDir, TrionServer.ResolveUrl(installDir, url));
        using var form   = new MainForm(server, startHidden: args.Contains("--tray"));

        var listener = new Thread(() =>
        {
            while (show.WaitOne())
            {
                try { form.BeginInvoke(() => BringToFront(form)); }
                catch (InvalidOperationException) { return; } // closed
            }
        }) { IsBackground = true };
        listener.Start();

        Application.Run(form);
    }

    private static void BringToFront(MainForm form) => form.ShowFromTray(null);

    /// <summary>
    /// When started as a single-file exe from the install folder, copies itself to
    /// %LOCALAPPDATA%\Trion\Window and starts that copy. True = this process should exit.
    /// </summary>
    private static bool RelaunchFromShadowCopy(string[] args, string installDir)
    {
        var self = Environment.ProcessPath;
        // Only single-file publishes: a normal build needs its DLLs next to it
#pragma warning disable IL3000 // an empty Location is exactly how a single-file exe is detected
        if (self is null || !string.IsNullOrEmpty(typeof(Program).Assembly.Location)) return false;
#pragma warning restore IL3000

        var shadowDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Trion", "Window", "bin");
        if (Path.GetDirectoryName(self)!.TrimEnd(Path.DirectorySeparatorChar).Equals(shadowDir, StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            Directory.CreateDirectory(shadowDir);
            var copy = Path.Combine(shadowDir, Path.GetFileName(self));
            var src  = new FileInfo(self);
            var dst  = new FileInfo(copy);
            if (!dst.Exists || dst.Length != src.Length || dst.LastWriteTimeUtc != src.LastWriteTimeUtc)
            {
                try
                {
                    File.Copy(self, copy, overwrite: true);
                    File.SetLastWriteTimeUtc(copy, src.LastWriteTimeUtc);
                }
                catch (IOException)
                {
                    // The copy is running (another window): it will bring itself to the front
                }
            }

            var psi = new ProcessStartInfo(copy) { UseShellExecute = false, WorkingDirectory = shadowDir };
            psi.ArgumentList.Add("--install-dir");
            psi.ArgumentList.Add(installDir);
            if (GetArg(args, "--url") is { } url)
            {
                psi.ArgumentList.Add("--url");
                psi.ArgumentList.Add(url);
            }
            if (args.Contains("--tray")) psi.ArgumentList.Add("--tray");
            Process.Start(psi);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false; // run from the install folder instead
        }
    }

    private static string? GetArg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
