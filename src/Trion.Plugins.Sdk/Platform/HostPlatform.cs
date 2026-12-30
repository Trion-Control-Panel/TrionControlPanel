using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Trion.Plugins.Sdk.Platform;

/// <summary>
/// The machine Trion runs on: operating system, distribution, CPU, uptime, disks and the
/// Trion version. Static, so any module (and the host) can use it anywhere without injecting
/// anything: <c>if (HostPlatform.IsWindows) ...</c>. Works on Windows and Linux. SDK 2.6.
/// </summary>
public static class HostPlatform
{
    // The guards tell the platform analyzer that code inside "if (HostPlatform.IsWindows)" is
    // Windows-only, just as with OperatingSystem.IsWindows()
    [SupportedOSPlatformGuard("windows")] public static bool IsWindows => OperatingSystem.IsWindows();
    [SupportedOSPlatformGuard("linux")]   public static bool IsLinux   => OperatingSystem.IsLinux();
    [SupportedOSPlatformGuard("macos")]   public static bool IsMacOS   => OperatingSystem.IsMacOS();

    /// <summary>The Linux distribution, or null on Windows or a distribution Trion does not support.</summary>
    public static LinuxDistro? Distro => LinuxDistro.Current;

    /// <summary>A readable OS name: "Windows 11 Pro 24H2", "Ubuntu 24.04.1 LTS"...</summary>
    public static string OsName { get; } = ReadOsName();

    /// <summary>"x64", "arm64"...</summary>
    public static string Architecture { get; } = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();

    public static string MachineName    => Environment.MachineName;
    public static int    ProcessorCount => Environment.ProcessorCount;

    /// <summary>The CPU's model name, or an empty string when it cannot be read.</summary>
    public static string CpuModel { get; } = ReadCpuModel();

    /// <summary>How long the machine has been running since it booted.</summary>
    public static TimeSpan MachineUptime
    {
        get
        {
            // /proc/uptime counts time spent suspended too, like Windows' tick count
            if (IsLinux && TryReadFirst("/proc/uptime") is { } up
                && double.TryParse(up.Split(' ')[0], System.Globalization.NumberStyles.Float,
                                   System.Globalization.CultureInfo.InvariantCulture, out var secs))
                return TimeSpan.FromSeconds(secs);
            return TimeSpan.FromMilliseconds(Environment.TickCount64);
        }
    }

    /// <summary>The running Trion Control Panel's version (e.g. "1.4.2.17").</summary>
    public static string TrionVersion { get; } = ReadTrionVersion();

    /// <summary>
    /// The machine's real disks: drives on Windows; on Linux the mounted file systems that hold
    /// data (no tmpfs, snaps, containers or the same disk mounted twice).
    /// </summary>
    public static IReadOnlyList<DiskSpace> GetDisks()
    {
        var disks = new List<DiskSpace>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.TotalSize <= 0) continue;
                if (d.DriveType is not (DriveType.Fixed or DriveType.Network)) continue;
                if (IsLinux && !IsLinuxDataMount(d)) continue;
                var label = IsWindows ? d.VolumeLabel : "";
                disks.Add(new DiskSpace(d.Name, label, d.DriveFormat, d.TotalSize, d.AvailableFreeSpace));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        // Bind mounts show the same file system again under another path: keep the shortest one
        return [.. disks.GroupBy(d => (d.TotalBytes, d.Format))
                        .Select(g => g.OrderBy(d => d.Name.Length).First())
                        .OrderBy(d => d.Name, StringComparer.Ordinal)];
    }

    private static readonly string[] _skipFormats = ["squashfs", "overlay", "tmpfs", "devtmpfs", "ramfs", "iso9660", "fuse.snapfuse"];
    private static readonly string[] _skipPaths   = ["/snap/", "/var/lib/docker/", "/var/lib/containers/", "/run/", "/sys/", "/proc/", "/dev/"];

    private static bool IsLinuxDataMount(DriveInfo d)
    {
        if (_skipFormats.Contains(d.DriveFormat, StringComparer.OrdinalIgnoreCase)) return false;
        var path = d.Name.EndsWith('/') ? d.Name : d.Name + "/";
        return !_skipPaths.Any(p => path.StartsWith(p, StringComparison.Ordinal));
    }

    private static string ReadOsName()
    {
        try
        {
            if (IsLinux && LinuxDistro.ReadOsRelease().GetValueOrDefault("PRETTY_NAME") is { Length: > 0 } pretty)
                return pretty;

            if (IsWindows)
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                if (key?.GetValue("ProductName") is string product)
                {
                    // Windows 11 still reports "Windows 10" in ProductName; its builds start at 22000
                    if (Environment.OSVersion.Version.Build >= 22000 && product.StartsWith("Windows 10", StringComparison.Ordinal))
                        product = "Windows 11" + product["Windows 10".Length..];
                    return key.GetValue("DisplayVersion") is string ver ? $"{product} {ver}" : product;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return RuntimeInformation.OSDescription;
    }

    private static string ReadCpuModel()
    {
        try
        {
            if (IsWindows)
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "";
            }
            if (IsLinux && File.Exists("/proc/cpuinfo"))
            {
                // x86: "model name"; ARM boards: "Model" or "Hardware"
                foreach (var name in new[] { "model name", "Model", "Hardware" })
                    foreach (var line in File.ReadLines("/proc/cpuinfo"))
                        if (line.StartsWith(name, StringComparison.Ordinal) && line.IndexOf(':') is var c and > 0)
                            return line[(c + 1)..].Trim();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return "";
    }

    private static string ReadTrionVersion()
    {
        var asm = Assembly.GetEntryAssembly();
        var info = asm?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(info)) return info.Split('+')[0];   // drop the "+commit" suffix
        return asm?.GetName().Version?.ToString() ?? "0.0.0.0";
    }

    private static string? TryReadFirst(string path)
    {
        try { return File.Exists(path) ? File.ReadLines(path).FirstOrDefault() : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>One disk: <see cref="Name"/> is the drive ("C:\") or mount point ("/", "/home").</summary>
public sealed record DiskSpace(string Name, string Label, string Format, long TotalBytes, long FreeBytes)
{
    public long   UsedBytes   => TotalBytes - FreeBytes;
    public double UsedPercent => TotalBytes > 0 ? UsedBytes * 100.0 / TotalBytes : 0;
}
