namespace Trion.Core.Constants;

/// <summary>
/// Phoenix's API v1 (the calls Trion makes are listed in docs/SETUP.md). Paths are relative to <see cref="PhoenixBackend.Host"/>.
/// Every call carries X-API-Key (PhoenixIdentityService.AddKeyAsync), never in the address; only the guest key
/// itself is fetched without one.
/// </summary>
public static class ApiEndpoints
{
    private const string V1 = "/api/v1";

    // Keys and the account
    public const string GuestKey        = V1 + "/keys/guest";
    public const string AccountLogin    = V1 + "/auth/login";
    public const string AccountTwoFactor = V1 + "/auth/two-factor";
    public const string CurrentKey      = V1 + "/keys/current";
    public const string Me              = V1 + "/me";

    // Content
    public const string News         = V1 + "/news";
    public const string Supporters   = V1 + "/supporters";
    public const string SiteAds      = V1 + "/site-ads";
    public const string DonationGoal = V1 + "/donation-goal";
    public const string BugReports   = V1 + "/bug-reports";
    public const string Heartbeat    = V1 + "/heartbeat";
    public const string Ip           = V1 + "/ip";

    // Module store
    public const string Modules = V1 + "/modules";
    public static string ModuleDownload(string slug) => $"{Modules}/{Uri.EscapeDataString(slug)}/download";

    // Trion's own releases: ?channel=stable|beta&os=windows|linux|windows-setup
    public const string TrionUpdate = V1 + "/trion/update";

    // Repacks
    public const string Repacks             = V1 + "/repacks";
    public const string LinuxBuilderCatalog = V1 + "/linux-builder/catalog";
    public const string CustomRepacks       = V1 + "/custom-repacks";
    public static string RepackVersions(string slug)  => $"{Repacks}/{Uri.EscapeDataString(slug)}/versions";
    public static string RepackChangelog(string slug) => $"{Repacks}/{Uri.EscapeDataString(slug)}/changelog";
    public static string RepackFiles(string slug)     => $"{Repacks}/{Uri.EscapeDataString(slug)}/files";
    public static string RepackDownload(string slug)  => $"{Repacks}/{Uri.EscapeDataString(slug)}/download";

    // -- Full addresses -------------------------------------------------------------------------------------------

    public static string Url(string baseUrl, string path) => baseUrl.TrimEnd('/') + path;

    public static string WebUpdateUrl(string baseUrl, string channel, string os) =>
        $"{Url(baseUrl, TrionUpdate)}?channel={Uri.EscapeDataString(channel)}&os={Uri.EscapeDataString(os)}";

    /// <summary>The website's page for one build's changelog.</summary>
    public static string ChangelogPageUrl(string baseUrl, string slug, string version) =>
        $"{baseUrl.TrimEnd('/')}/changelog/{Uri.EscapeDataString(slug)}/{Uri.EscapeDataString(version)}";
}
