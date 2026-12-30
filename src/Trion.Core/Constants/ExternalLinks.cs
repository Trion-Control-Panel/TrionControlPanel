namespace Trion.Core.Constants;

/// <summary>
/// All hard-coded external URLs that are not derived from the configurable API base.
/// Edit here when external services change their addresses.
/// </summary>
public static class ExternalLinks
{
    // -- Trion / Flying-Phoenix ------------------------------------------------

    /// <summary>
    /// The Phoenix server Trion talks to when none is configured. This source names none: the address is a
    /// stand-in that can never be reached (.invalid is reserved for that), so every call fails like a server
    /// that is offline. Set your own with Phoenix:Host (see docs/SETUP.md).
    /// </summary>
    public const string ApiDefaultHost = "https://phoenix.invalid";

    // Set these in your own build; empty means "no link".
    public const string WebSite  = "";
    public const string Support  = "";
    public const string Discord  = "";
    public const string Donation = "";

    /// <summary>Dev / local fallback when the main API host is unreachable.</summary>
    public const string ApiBackupHost = "http://localhost:5000";

    // -- Third-party services --------------------------------------------------

    /// <summary>Plain-text public IPv4 lookup -- returns the raw IP string.</summary>
    public const string PublicIpFallback = "https://api.ipify.org";

    // -- MySQL portable package ------------------------------------------------
    // Update both MySqlVersion and MySqlCdnDownload together whenever upgrading MySQL.

    /// <summary>MySQL version served by the Trion API and used for the local cache filename.</summary>
    public const string MySqlVersion = "8.4.11";

    /// <summary>
    /// Direct CDN fallback -- only used when the Trion API download fails.
    /// MySQL's CDN only keeps a rolling window of recent point releases at this path, so this
    /// WILL go stale again as new 8.4.x LTS releases come out and old ones get pruned -- the
    /// real fix is uploading a package via Phoenix's /admin/downloads Tool Packages page so the
    /// primary (Trion API) path never needs this fallback at all.
    /// </summary>
    public const string MySqlCdnDownload =
        "https://cdn.mysql.com/Downloads/MySQL-8.4/mysql-8.4.11-winx64.zip";

    // -- Web server package (nginx + PHP combined) ----------------------------
    // The combined webserver.zip is uploaded via the admin panel and served from the
    // Trion API only (no CDN fallback). Update NginxVersion and PhpVersion here
    // whenever nginx or PHP is upgraded -- these are used for display and php.ini / nginx.conf.

    /// <summary>nginx version bundled inside the web server package. Used for display and config generation.</summary>
    public const string NginxVersion = "1.28.2";

    /// <summary>PHP version bundled inside the web server package. Used for display and config generation.</summary>
    public const string PhpVersion = "8.5.12";

    // -- Emulator repositories -------------------------------------------------

    public static class Emulators
    {
        public const string AzerothCore = "https://github.com/AzerothCore/";
        public const string CMaNGOS     = "https://github.com/cmangos/";
        public const string CypherCore  = "https://github.com/CypherCore/";
        public const string TrinityCore = "https://github.com/TrinityCore/";
        public const string SkyFire     = "https://codeberg.org/ProjectSkyfire/";
        public const string VMaNGOS     = "https://github.com/vmangos/";
    }

    // -- DDNS provider sign-up / management websites ---------------------------

    public static class DdnsWebsites
    {
        public const string Afraid     = "https://freedns.afraid.org/";
        public const string AllInkl    = "https://all-inkl.com/";
        public const string Cloudflare = "https://www.cloudflare.com/";
        public const string DuckDns    = "https://www.duckdns.org/";
        public const string DynDns     = "https://account.dyn.com/";
        public const string Dynu       = "https://www.dynu.com/";
        public const string Enom       = "https://www.enom.com/";
        public const string Freemyip   = "https://freemyip.com/";
        public const string NoIp       = "https://www.noip.com/sign-up";
        public const string Ovh        = "https://www.ovhcloud.com/";
        public const string Strato     = "https://www.strato.de/";

        /// <summary>Returns the sign-up/management URL for the given provider name.</summary>
        public static string For(string service) => service switch
        {
            "Afraid"     => Afraid,
            "AllInkl"    => AllInkl,
            "Cloudflare" => Cloudflare,
            "DuckDNS"    => DuckDns,
            "DynDNS"     => DynDns,
            "Dynu"       => Dynu,
            "Enom"       => Enom,
            "Freemyip"   => Freemyip,
            "NoIP"       => NoIp,
            "OVH"        => Ovh,
            "STRATO"     => Strato,
            _            => WebSite,
        };
    }
}
