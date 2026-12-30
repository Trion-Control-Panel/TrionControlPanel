using System.Globalization;
using System.Text.RegularExpressions;
using MudBlazor;
using Trion.Plugins.Sdk.Security;

namespace Trion.Plugin.Fail2ban;

/// <summary>Trion's jails in words, and what is switched on by default. The names and texts are English: the
/// components show them through their T(...), and Localization/*.json holds them.</summary>
public static class Fail2banPresets
{
    /// <summary>A component's T(...), for the texts made here.</summary>
    public delegate string Translate(string english, params object?[] args);

    public sealed record Preset(string Jail, string Name, string Icon, string Text, bool Recommended);

    public static readonly IReadOnlyList<Preset> All =
    [
        new(Fail2banJails.Ssh,              "SSH",                       Icons.Material.Filled.Terminal,      "Logins to this server over SSH.", true),
        new(Fail2banJails.SshScanners,      "SSH: scanners too",         Icons.Material.Filled.Radar,         "Also bans scanners and probes that connect without trying a password.", false),
        new(Fail2banJails.Trion,            "Trion Control Panel",       Icons.Material.Filled.Dashboard,     "Sign-ins to this panel.", true),
        new(Fail2banJails.MySql,            "MySQL logins",              Icons.Material.Filled.Storage,       "Wrong passwords at MySQL. Matters when other machines can reach it.", false),
        new(Fail2banJails.NginxAuth,        "Website: password prompts", Icons.Material.Filled.Lock,          "Wrong passwords at nginx's password prompts.", false),
        new(Fail2banJails.NginxBots,        "Website: scanners",         Icons.Material.Filled.BugReport,     "Bots looking for admin pages and scripts that are not there.", false),
        new(Fail2banJails.NginxBadRequests, "Website: bad requests",     Icons.Material.Filled.ReportProblem, "Malformed requests (error 400), as scanners and floods send them.", false),
        new(Fail2banJails.PhpProbes,        "Website: exploit probes",   Icons.Material.Filled.Code,          "Requests trying to make PHP load a script from another site.", false),
        new(Fail2banJails.RepeatOffenders,  "Repeat offenders",          Icons.Material.Filled.Gavel,         "Banned five times in a day: banned for a week, on every TCP port.", true),
    ];

    public static Preset? For(string jail) => All.FirstOrDefault(p => p.Jail == jail);

    /// <summary>What a save switches on: Trion's last save, else the recommended jails plus those already on.</summary>
    public static HashSet<string> Selection(Fail2banState s)
    {
        if (s.Saved is not null) return [.. s.SavedJails];
        return [.. All.Where(p => s.Available.Contains(p.Jail)
                                  && (p.Recommended || s.Jails.Any(j => j.Name == p.Jail && j.Enabled)))
                      .Select(p => p.Jail)];
    }

    /// <summary>fail2ban's time ("600", "10m", "1h30m", "1w", "-1") in words.</summary>
    public static string Time(string? value, Translate t)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (value.Trim() == "-1") return t("Until lifted");
        if (Seconds(value) is not { } seconds) return value;
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalDays >= 7 && span.TotalDays % 7 == 0 ? t("{0} wk", (span.TotalDays / 7).ToString("0"))
             : span.TotalDays >= 1 && span.TotalDays % 1 == 0 ? t("{0} d", span.TotalDays.ToString("0"))
             : span.TotalHours >= 1 && span.TotalHours % 1 == 0 ? t("{0} h", span.TotalHours.ToString("0"))
             : span.TotalMinutes >= 1 ? t("{0} min", span.TotalMinutes.ToString("0"))
             : t("{0} s", seconds);
    }

    // fail2ban's units: s, m, h, d, w, mo, y, also combined ("1h30m"); a bare number is seconds
    private static readonly Regex TimePart = new(@"(\d+)\s*(mo|y|w|d|h|m|s)?", RegexOptions.CultureInvariant);

    private static long? Seconds(string value)
    {
        var text = value.Trim();
        var matches = TimePart.Matches(text);
        if (matches.Count == 0 || string.Concat(matches.Select(m => m.Value)).Replace(" ", "") != text.Replace(" ", "")) return null;
        long total = 0;
        foreach (Match m in matches)
        {
            var n = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            total += n * (m.Groups[2].Value switch
            {
                "m"  => 60,
                "h"  => 3600,
                "d"  => 86_400,
                "w"  => 604_800,
                "mo" => 2_592_000,
                "y"  => 31_536_000,
                _    => 1,
            });
        }
        return total;
    }
}
