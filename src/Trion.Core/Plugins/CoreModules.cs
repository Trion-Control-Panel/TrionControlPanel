namespace Trion.Core.Plugins;

/// <summary>
/// Store modules every Trion Control Panel has: the setup wizard installs them (no choice), a missing one is
/// installed at startup, and none can be removed. They stay modules so they update on their own.
/// </summary>
public static class CoreModules
{
    /// <summary>The start page (machine, services, game servers), Server Control (start and stop), Community (news, links).</summary>
    public static readonly IReadOnlyList<string> Slugs = ["dashboard", "server-control", "community"];

    public static bool Contains(string slug) => Slugs.Contains(slug, StringComparer.OrdinalIgnoreCase);
}
