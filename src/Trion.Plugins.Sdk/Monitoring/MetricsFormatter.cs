using System.Globalization;
using Trion.Plugins.Sdk.Localization;

namespace Trion.Plugins.Sdk.Monitoring;

/// <summary>
/// Human-readable formatting of sizes, rates, durations and dates, shared by the host and modules. The words
/// ("3 days ago", month names) are in Trion's language (<see cref="SdkText"/>); numbers and units stay as they are.
/// </summary>
public static class MetricsFormatter
{
    private static readonly CultureInfo _inv = CultureInfo.InvariantCulture;

    public static string FormatBps(long bps)
    {
        if (bps >= 1_073_741_824L) return (bps / 1_073_741_824.0).ToString("F2", _inv) + " GB/s";
        if (bps >= 1_048_576L)     return (bps / 1_048_576.0).ToString("F1", _inv) + " MB/s";
        if (bps >= 1_024L)         return (bps / 1_024.0).ToString("F1", _inv) + " KB/s";
        return bps.ToString(_inv) + " B/s";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1_099_511_627_776L) return (bytes / 1_099_511_627_776.0).ToString("F1", _inv) + " TB";
        if (bytes >= 1_073_741_824L) return (bytes / 1_073_741_824.0).ToString("F1", _inv) + " GB";
        if (bytes >= 1_048_576L)     return (bytes / 1_048_576.0).ToString("F0", _inv) + " MB";
        if (bytes >= 1_024L)         return (bytes / 1_024.0).ToString("F0", _inv) + " KB";
        return bytes.ToString(_inv) + " B";
    }

    /// <summary>A duration as an uptime: "3d 4h", "2h 15m", "7m". SDK 2.6.</summary>
    public static string FormatDuration(TimeSpan t) =>
        t.TotalDays  >= 1 ? SdkText.T("{0}d {1}h", (int)t.TotalDays, t.Hours)
      : t.TotalHours >= 1 ? SdkText.T("{0}h {1}m", (int)t.TotalHours, t.Minutes)
      : SdkText.T("{0}m", Math.Max(0, t.Minutes));

    /// <summary>A percentage with one decimal: "42.5%". SDK 2.6.</summary>
    public static string FormatPercent(double percent) => percent.ToString("F1", _inv) + "%";

    /// <summary>A date as "4 Mar 2026", in local time; the order and the month's name follow the language. SDK 2.6.</summary>
    public static string FormatDate(DateTimeOffset when) => when.LocalDateTime.ToString(SdkText.T("d MMM yyyy"), SdkText.Culture);

    /// <summary><see cref="FormatDate(DateTimeOffset)"/> for a date given as text (as Phoenix sends them); the text itself when it is not a date.</summary>
    public static string FormatDate(string? raw) =>
        DateTimeOffset.TryParse(raw, _inv, System.Globalization.DateTimeStyles.None, out var d) ? FormatDate(d) : raw ?? "";

    /// <summary>A day relative to today: "Today", "Yesterday", "3 days ago", else the date. SDK 2.6.</summary>
    public static string FormatDaysAgo(DateTimeOffset when)
    {
        var days = (DateTimeOffset.UtcNow.Date - when.UtcDateTime.Date).Days;
        return days switch
        {
            <= 0 => SdkText.T("Today"),
            1    => SdkText.T("Yesterday"),
            < 7  => SdkText.T("{0} days ago", days),
            _    => FormatDate(when),
        };
    }

    /// <summary>A moment relative to now: "just now", "5 min ago", "3 h ago", else <see cref="FormatDaysAgo"/>. SDK 2.6.</summary>
    public static string FormatAgo(DateTimeOffset when)
    {
        var age = DateTimeOffset.Now - when;
        return age.TotalMinutes < 1 ? SdkText.T("just now")
             : age.TotalHours   < 1 ? SdkText.T("{0} min ago", (int)age.TotalMinutes)
             : age.TotalHours   < 24 ? SdkText.T("{0} h ago", (int)age.TotalHours)
             : FormatDaysAgo(when);
    }
}
