namespace Trion.Core.Setup;

/// <summary>
/// Where Trion keeps its own state on Linux (agent key, secret store): /var/lib/trion, the
/// service's StateDirectory (writable for the trion user, readable for the root agent), or,
/// when Trion runs without the service (a portable copy started by a user), that user's
/// $XDG_DATA_HOME/trion (~/.local/share/trion). /etc/trion is read-only under the units'
/// ProtectSystem=strict, so nothing Trion writes at runtime may live there.
/// </summary>
public static class LinuxStateDirectory
{
    public const string ServicePath = "/var/lib/trion";

    private static readonly Lazy<string> _path = new(Resolve);

    public static string Path => _path.Value;

    private static string Resolve()
    {
        if (IsWritable(ServicePath)) return ServicePath;

        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var root = string.IsNullOrWhiteSpace(xdg)
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share")
            : xdg;
        return System.IO.Path.Combine(root, "trion");
    }

    private static bool IsWritable(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        try
        {
            var probe = System.IO.Path.Combine(dir, $".probe-{Environment.ProcessId}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
