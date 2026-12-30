namespace Trion.Core.Infrastructure;

/// <summary>
/// Known-dangerous PHP versions. Trion warns when the PHP it runs is older than the fixed
/// release of its series, or is a series that no longer gets fixes. Add a row when PHP
/// publishes a new critical advisory (raise the fixed patch level per series).
/// </summary>
public static class PhpAdvisory
{
    /// <summary>The advisory the fixed versions below belong to, shown to the user.</summary>
    public const string Name = "PHP2Shell (CVE-2026-109618, CVE-2026-109619)";

    /// <summary>Oldest safe patch level per supported series (major.minor → patch).</summary>
    private static readonly Dictionary<(int Major, int Minor), int> FixedIn = new()
    {
        [(8, 2)] = 35,
        [(8, 3)] = 36,
        [(8, 4)] = 27,
        [(8, 5)] = 12,
    };

    /// <summary>The newest series in the table; anything newer was released after the fix.</summary>
    private static readonly (int Major, int Minor) Newest = FixedIn.Keys.Max();

    /// <summary>
    /// Null when <paramref name="version"/> is safe (or can't be read), else the version to
    /// move to, e.g. "8.4.27". A series without fixes any more (8.1 and older) gets the
    /// newest series' fixed release.
    /// </summary>
    public static string? SafeVersionFor(string? version)
    {
        if (!TryParse(version, out var major, out var minor, out var patch)) return null;
        if ((major, minor).CompareTo(Newest) > 0) return null;

        if (FixedIn.TryGetValue((major, minor), out var fixedPatch))
            return patch >= fixedPatch ? null : $"{major}.{minor}.{fixedPatch}";

        return $"{Newest.Major}.{Newest.Minor}.{FixedIn[Newest]}";
    }

    private static bool TryParse(string? version, out int major, out int minor, out int patch)
    {
        major = minor = patch = 0;
        if (string.IsNullOrWhiteSpace(version)) return false;
        var parts = version.Trim().Split('.', '-', '+', ' ');
        return parts.Length >= 3 &&
               int.TryParse(parts[0], out major) &&
               int.TryParse(parts[1], out minor) &&
               int.TryParse(parts[2], out patch);
    }
}
