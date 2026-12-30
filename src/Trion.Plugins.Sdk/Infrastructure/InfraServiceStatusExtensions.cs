using Trion.Plugins.Sdk.Components;
using Trion.Plugins.Sdk.Localization;
using Trion.Plugins.Sdk.Monitoring;

namespace Trion.Plugins.Sdk.Infrastructure;

/// <summary>
/// The state colours and words for a bundled service (MySQL, the web server), and what the
/// modules that manage them (MySQL, Web Server) both need. SDK 2.6.
/// </summary>
public static class InfraServiceStatusExtensions
{
    /// <summary>"PID 1234" while it runs, else null.</summary>
    public static string? ProcessDetail(this InfraServiceStatus s) =>
        s.IsProcessRunning && s.ProcessId is { } pid ? $"PID {pid}" : null;

    /// <summary>
    /// Kept for modules built before the host's own <see cref="IInfrastructureServices.RestartAsync"/>:
    /// forwards to it (code calling infra.RestartAsync(...) binds to the interface member).
    /// </summary>
    public static Task RestartAsync(this IInfrastructureServices infra, InfraService service, CancellationToken ct = default) =>
        infra.RestartAsync(service, ct);

    /// <summary>
    /// True when choosing <paramref name="option"/> would install what is already there. Lists
    /// name a series ("8.5", installed "8.5.12") or a package version ("1.24.0-2ubuntu7.19",
    /// installed "1.24.0"), so an exact comparison is not enough.
    /// </summary>
    public static bool IsInstalledVersion(string? option, string? installed)
    {
        if (option is null || installed is null) return false;
        if (string.Equals(option, installed, StringComparison.OrdinalIgnoreCase)) return true;
        if (installed.StartsWith(option + ".", StringComparison.Ordinal)) return true;   // series
        return option.Length > installed.Length && installed.Length > 0
            && option.StartsWith(installed, StringComparison.Ordinal)
            && option[installed.Length] is '-' or '+' or '~';                          // package revision
    }

    /// <summary>The version to preselect in a list: the installed one, else the recommended one, else the newest.</summary>
    public static string? DefaultVersion(this IReadOnlyList<InfraVersion> versions, string? installed) =>
        versions.FirstOrDefault(v => IsInstalledVersion(v.Version, installed))?.Version
        ?? versions.FirstOrDefault(v => v.Recommended)?.Version
        ?? versions.FirstOrDefault()?.Version;

    /// <summary>
    /// (Neutral, "Managed by the system"), (Busy, its progress message), (Neutral, "Not
    /// installed"), (Neutral, "Stopped") or (Up, "Running 3h 10m"). Stopped is grey, as for game
    /// servers: red is for a crash.
    /// </summary>
    public static StatusInfo Describe(this InfraServiceStatus s) =>
          !s.IsManaged        ? new(StatusState.Neutral, SdkText.T("Managed by the system"))
        : s.IsBusy            ? new(StatusState.Busy, string.IsNullOrWhiteSpace(s.LastMessage) ? SdkText.T("Working...") : s.LastMessage)
        : !s.IsInstalled      ? new(StatusState.Neutral, SdkText.T("Not installed"))
        : !s.IsProcessRunning && s.Unmanaged is { } u
                              ? new(StatusState.Busy, u.IsTrionsOwn
                                    ? SdkText.T("Running, but not tracked by Trion (PID {0}): press Start", u.ProcessId)
                                    : SdkText.T("Another {0} is running (PID {1}): press Start", u.Name, u.ProcessId))
        : !s.IsProcessRunning ? new(StatusState.Neutral, SdkText.T("Stopped"))
        : s.Uptime > TimeSpan.Zero
                              ? new(StatusState.Up, SdkText.T("Running {0}", MetricsFormatter.FormatDuration(s.Uptime)))
                              : new(StatusState.Up, SdkText.T("Running"));
}
