namespace Trion.Plugins.Sdk.Platform;

/// <summary>
/// The Linux distribution, read from /etc/os-release, reduced to what decides how MySQL,
/// nginx and PHP are installed. Shared by Trion Control Panel (reading), Trion.Agent (installing)
/// and modules (<see cref="HostPlatform.Distro"/>).
///
/// Families: "debian", "ubuntu" (and derivatives such as Mint), "fedora", "rhel" (RHEL,
/// Rocky, AlmaLinux, CentOS Stream, Oracle Linux) and "arch" (Arch, Manjaro, EndeavourOS).
/// </summary>
/// <param name="Codename">Debian/Ubuntu release codename (bookworm, noble...); for derivatives the Ubuntu/Debian base.</param>
/// <param name="Major">Major release number (Fedora 42, EL 9...); 0 for rolling releases.</param>
public sealed record LinuxDistro(string Id, string Name, string Family, string Codename, int Major)
{
    public string PackageManager => Family switch
    {
        "debian" or "ubuntu" => "apt",
        "fedora" or "rhel"   => "dnf",
        _                    => "pacman",
    };

    public bool IsApt    => PackageManager == "apt";
    public bool IsDnf    => PackageManager == "dnf";
    public bool IsPacman => PackageManager == "pacman";

    /// <summary>repo.mysql.com path part: "el" for the RHEL family, "fc" for Fedora.</summary>
    public string YumOs => Family == "fedora" ? "fc" : "el";

    /// <summary>The distribution on this machine, or null when it is not Linux or not one Trion supports.</summary>
    public static LinuxDistro? Current { get; } = OperatingSystem.IsLinux() ? Detect() : null;

    public static LinuxDistro? Detect(string path = "/etc/os-release")
    {
        if (!File.Exists(path)) return null;
        return Parse(File.ReadAllLines(path));
    }

    /// <summary>The KEY=value pairs of an os-release file (quotes removed); empty when it is missing.</summary>
    public static IReadOnlyDictionary<string, string> ReadOsRelease(string path = "/etc/os-release") =>
        File.Exists(path) ? ParseOsRelease(File.ReadAllLines(path)) : new Dictionary<string, string>();

    public static Dictionary<string, string> ParseOsRelease(IEnumerable<string> osRelease)
    {
        var v = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in osRelease)
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            v[line[..eq].Trim()] = line[(eq + 1)..].Trim().Trim('"', '\'');
        }
        return v;
    }

    public static LinuxDistro? Parse(IEnumerable<string> osRelease)
    {
        var v = ParseOsRelease(osRelease);

        var id   = v.GetValueOrDefault("ID", "").ToLowerInvariant();
        var like = v.GetValueOrDefault("ID_LIKE", "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var name = v.GetValueOrDefault("PRETTY_NAME", v.GetValueOrDefault("NAME", id));
        var major = int.TryParse(v.GetValueOrDefault("VERSION_ID", "").Split('.')[0], out var m) ? m : 0;

        bool Is(params string[] ids) => ids.Contains(id) || like.Any(ids.Contains);

        string? family =
            Is("ubuntu")                                                  ? "ubuntu" :
            Is("debian")                                                  ? "debian" :
            id == "fedora"                                                ? "fedora" :
            Is("rhel", "centos", "rocky", "almalinux", "ol") || (like.Contains("fedora") && id != "fedora") ? "rhel" :
            Is("arch", "manjaro", "endeavouros")                          ? "arch"   :
            null;
        if (family is null) return null;

        // Derivatives name their base release: UBUNTU_CODENAME (Mint, Pop!_OS), DEBIAN_CODENAME
        var codename = family switch
        {
            "ubuntu" => v.GetValueOrDefault("UBUNTU_CODENAME", v.GetValueOrDefault("VERSION_CODENAME", "")),
            "debian" => v.GetValueOrDefault("DEBIAN_CODENAME", v.GetValueOrDefault("VERSION_CODENAME", "")),
            _        => "",
        };

        return new LinuxDistro(id, name, family, codename.ToLowerInvariant(), family == "arch" ? 0 : major);
    }
}
