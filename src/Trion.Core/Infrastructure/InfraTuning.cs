namespace Trion.Core.Infrastructure;

/// <summary>
/// User choices for the bundled MySQL / nginx / PHP (Settings → Infrastructure), applied
/// whenever Trion writes my.ini, nginx.conf and php.ini. 0 means "tune automatically".
/// Stored inside <see cref="IInfraSettings"/>.
/// </summary>
public sealed class InfraTuning
{
    // -- MySQL ---------------------------------------------------------------------
    /// <summary>Listen on all interfaces (true) or only 127.0.0.1 (false).</summary>
    public bool DbAllowRemote    { get; set; } = true;
    public int  DbMaxConnections { get; set; }
    public int  DbBufferPoolMb   { get; set; }
    public int  DbMaxPacketMb    { get; set; } = 512;

    // -- PHP -----------------------------------------------------------------------
    public int          PhpMemoryLimitMb       { get; set; } = 128;
    public int          PhpUploadMaxMb         { get; set; } = 32;
    public int          PhpMaxExecutionSeconds { get; set; } = 30;
    public string       PhpTimeZone            { get; set; } = "UTC";
    public List<string> PhpExtensions          { get; set; } = ["mysqli", "pdo_mysql", "mbstring", "openssl", "curl"];
    /// <summary>Everything else of php.ini (errors, sessions, OPcache...): Settings → Web Server → PHP.</summary>
    public Trion.Plugins.Sdk.Infrastructure.PhpIniOptions PhpIni { get; set; } = new();

    // -- nginx ---------------------------------------------------------------------
    public string NginxServerName      { get; set; } = "localhost";
    public int    NginxClientMaxBodyMb { get; set; } = 32;
    public bool   NginxGzip            { get; set; } = true;
    /// <summary>Everything else of the site (rewrites, headers, limits...): Settings → Web Server → nginx.</summary>
    public Trion.Plugins.Sdk.Infrastructure.NginxSiteOptions NginxSite { get; set; } = new();

    // -- A module's website for outside visitors (the SDK's IPublicSite; the players' site) ----
    /// <summary>nginx hands every request that is not a file in the web root to the module's site in Trion.Web.</summary>
    public bool   GameSite         { get; set; }
    /// <summary>The path in Trion.Web the site's pages are mapped under ("/gamesite"); the module that owns the site names it.</summary>
    public string GameSitePrefix   { get; set; } = "";
    /// <summary>Where Trion.Web listens on this machine: "http://127.0.0.1:57001".</summary>
    public string GameSiteUpstream { get; set; } = "";
    /// <summary>nginx sends it with every request (X-Trion-Site-Key); Trion answers under the prefix to nobody else.</summary>
    public string GameSiteKey      { get; set; } = "";

    /// <summary>The prefix in use: an install that switched the site on before the prefix was a setting has "/gamesite".</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string GameSiteActivePrefix => GameSitePrefix.Length > 0 ? GameSitePrefix : GameSiteProxy.DefaultPrefix;

    /// <summary>The site is on and the three values nginx needs are well-formed.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool GameSiteReady => GameSite && GameSiteProxy.IsUpstream(GameSiteUpstream) && GameSiteProxy.IsKey(GameSiteKey)
                                 && GameSiteProxy.IsPrefix(GameSiteActivePrefix);

    // -- Certificate ---------------------------------------------------------------
    /// <summary>"none", "self-signed", "uploaded" or "letsencrypt".</summary>
    public string       CertSource        { get; set; } = "none";
    public List<string> CertDomains       { get; set; } = [];
    public string       LetsEncryptEmail  { get; set; } = "";
    public bool         LetsEncryptStaging { get; set; }
    public string       CertLastError     { get; set; } = "";
}
