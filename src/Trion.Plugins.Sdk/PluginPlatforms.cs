using Trion.Plugins.Sdk.Localization;

namespace Trion.Plugins.Sdk;

/// <summary>
/// The systems a module can say it runs on (<see cref="ITrionPlugin.Platforms"/> and
/// "platforms" in its module.json). A module that names none runs everywhere. SDK 2.6.
/// </summary>
public static class PluginPlatforms
{
    public const string Linux   = "linux";
    public const string Windows = "windows";

    /// <summary>This system: "linux" or "windows" (null elsewhere, e.g. macOS).</summary>
    public static string? Current { get; } =
        OperatingSystem.IsLinux() ? Linux : OperatingSystem.IsWindows() ? Windows : null;

    /// <summary>This system's name for messages: "Linux", "Windows" or "this system" (in Trion's language, as it reads after "on").</summary>
    public static string CurrentName => Current switch { Linux => "Linux", Windows => "Windows", _ => SdkText.T("this system") };

    /// <summary>True when a module for <paramref name="platforms"/> runs here (none named = everywhere).</summary>
    public static bool Supports(IReadOnlyCollection<string>? platforms) =>
        platforms is null || platforms.Count == 0
        || platforms.Any(p => string.Equals(p, Current, StringComparison.OrdinalIgnoreCase));

    /// <summary>"Linux only", "Windows only" (in Trion's language), or null when it runs everywhere.</summary>
    public static string? Label(IReadOnlyCollection<string>? platforms) =>
        platforms is null || platforms.Count == 0 || platforms.Count > 1 && platforms.Contains(Linux) && platforms.Contains(Windows)
            ? null
            : SdkText.T("{0} only", string.Join(" / ", platforms.Select(p => p.ToLowerInvariant() switch
              {
                  Linux   => "Linux",
                  Windows => "Windows",
                  _       => p,
              })));
}
