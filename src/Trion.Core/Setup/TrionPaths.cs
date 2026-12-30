namespace Trion.Core.Setup;

/// <summary>
/// Where Trion Control Panel keeps what it writes: settings.db, trion-db.json, keys/ (sign-in
/// cookie keys), plugins/ (modules) and GameData/. As a systemd service that is the unit's
/// state folder ($STATE_DIRECTORY, /var/lib/trion): the program folder is read-only there
/// (ProtectSystem=strict), so it can stay root-owned. Everywhere else (Windows, a portable copy
/// started by hand) it is the program folder, as it always was.
/// </summary>
public static class TrionPaths
{
    /// <summary>The names an older version kept next to the program, moved by <see cref="MoveLegacyData"/>.</summary>
    private static readonly string[] DataNames = ["settings.db", "trion-db.json", "keys", "plugins", "GameData"];

    public static string DataDirectory { get; } = Resolve();

    /// <summary>A path in <see cref="DataDirectory"/>.</summary>
    public static string Data(params string[] parts) => Path.Combine([DataDirectory, .. parts]);

    private static string Resolve()
    {
        var state = Environment.GetEnvironmentVariable("STATE_DIRECTORY")?.Split(':')[0];
        return !OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(state) ? state : AppContext.BaseDirectory;
    }

    /// <summary>
    /// Once, when Trion first runs with a data folder of its own: copies what an older version
    /// wrote next to the program (settings, keys, modules...) into it. Only what is missing
    /// there is copied; the originals stay (the program folder may be read-only).
    /// </summary>
    public static void MoveLegacyData(Action<string> log)
    {
        var from = Path.GetFullPath(AppContext.BaseDirectory);
        var to   = Path.GetFullPath(DataDirectory);
        if (string.Equals(from.TrimEnd('/', '\\'), to.TrimEnd('/', '\\'), StringComparison.Ordinal)) return;

        foreach (var name in DataNames)
        {
            var src = Path.Combine(from, name);
            var dst = Path.Combine(to, name);
            try
            {
                if (File.Exists(src) && !File.Exists(dst))
                {
                    File.Copy(src, dst);
                    log($"Moved {name} from {from} to {to}.");
                }
                else if (Directory.Exists(src) && !Directory.Exists(dst))
                {
                    CopyDirectory(src, dst);
                    log($"Moved {name}/ from {from} to {to}.");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log($"Could not move {name} to {to}: {e.Message}");
            }
        }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(src))
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }
}
