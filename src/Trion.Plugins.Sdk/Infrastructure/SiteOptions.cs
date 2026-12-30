namespace Trion.Plugins.Sdk.Infrastructure;

// The detailed web server and PHP options (Settings → Web Server → nginx / PHP). One type each, used by the
// module's forms, the host's settings and the writers of nginx's configuration and php.ini alike. New options
// are added as properties with a default, so a module built against an older SDK keeps working.
// Every value is checked by the host before it reaches a configuration file (NginxSiteConfig, PhpIniConfig):
// what does not pass is left out, never written.

/// <summary>How a request for an address that is no file is answered.</summary>
public static class NginxUrlModes
{
    /// <summary>Handed to <c>/index.php</c> (WordPress, Laravel, most PHP applications).</summary>
    public const string Php = "php";
    /// <summary>Files and folders only; anything else is "not found".</summary>
    public const string Static = "static";
    /// <summary>Handed to <c>/index.html</c> (a single-page application).</summary>
    public const string Spa = "spa";
}

/// <summary>One rewrite rule: addresses matching <see cref="Pattern"/> (a regular expression) go to <see cref="Target"/>.</summary>
public sealed class NginxRewrite
{
    public string Pattern { get; set; } = "";
    /// <summary>The new address; <c>$1</c>, <c>$2</c> are the pattern's groups.</summary>
    public string Target  { get; set; } = "";
    /// <summary>"rewrite" (inside the server, the visitor's address stays), "redirect" (302) or "permanent" (301).</summary>
    public string Kind    { get; set; } = "rewrite";
}

/// <summary>A path of the site that another program answers: <c>/api/</c> → <c>http://127.0.0.1:3000</c>.</summary>
public sealed class NginxProxy
{
    public string Path       { get; set; } = "";
    public string Target     { get; set; } = "";
    public bool   WebSockets { get; set; }
}

/// <summary>nginx options besides the ports, host names, upload size and gzip.</summary>
public sealed class NginxSiteOptions
{
    // -- Addresses ---------------------------------------------------------------------
    public string UrlMode          { get; set; } = NginxUrlModes.Php;
    /// <summary>The files tried for a folder, in order, separated by spaces.</summary>
    public string IndexFiles       { get; set; } = "index.php index.html index.htm";
    public bool   DirectoryListing { get; set; }
    /// <summary>The page shown for "not found", a path of the site such as <c>/404.html</c>. Empty: nginx's own.</summary>
    public string NotFoundPage     { get; set; } = "";
    public List<NginxRewrite> Rewrites { get; set; } = [];
    public List<NginxProxy>   Proxies  { get; set; } = [];

    // -- Security ----------------------------------------------------------------------
    /// <summary>Does not tell visitors nginx's version.</summary>
    public bool   HideVersion      { get; set; } = true;
    /// <summary>Refuses files and folders whose name begins with a dot (.git, .env, .htaccess).</summary>
    public bool   BlockHiddenFiles { get; set; } = true;
    public bool   NoSniff          { get; set; } = true;
    /// <summary>Who may show the site in a frame: "" (anyone), "SAMEORIGIN" or "DENY".</summary>
    public string FrameOptions     { get; set; } = "";
    /// <summary>The Referrer-Policy header's value; empty: none.</summary>
    public string ReferrerPolicy   { get; set; } = "";
    /// <summary>With HTTPS: browsers use HTTPS only for this many days (HSTS). 0: off.</summary>
    public int    HstsDays         { get; set; }
    /// <summary>Requests one address may send a second (bursts of twice that pass). 0: no limit.</summary>
    public int    RequestsPerSecond { get; set; }
    /// <summary>Addresses or networks (203.0.113.7, 198.51.100.0/24) that get no answer.</summary>
    public List<string> BlockedAddresses { get; set; } = [];

    // -- Speed and limits --------------------------------------------------------------
    /// <summary>Browsers keep images, styles, scripts and fonts for this many days. 0: not told to.</summary>
    public int    StaticCacheDays  { get; set; }
    public int    KeepAliveSeconds { get; set; } = 65;
    /// <summary>How long nginx waits for PHP's answer.</summary>
    public int    PhpTimeoutSeconds { get; set; } = 60;
    /// <summary>How long nginx waits for an upload's next piece.</summary>
    public int    UploadTimeoutSeconds { get; set; } = 60;
    public bool   AccessLog        { get; set; } = true;
}

/// <summary>One more php.ini line: <c>Name = Value</c>.</summary>
public sealed class PhpIniLine
{
    public string Name  { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>php.ini options besides memory, upload size, run time, time zone and extensions.</summary>
public sealed class PhpIniOptions
{
    // -- Errors ------------------------------------------------------------------------
    public bool   DisplayErrors { get; set; }
    public bool   LogErrors     { get; set; } = true;
    /// <summary>"all", "default" (all but deprecation notes), "production" (no notes and warnings about style) or "errors".</summary>
    public string ErrorLevel    { get; set; } = "default";

    // -- Requests and uploads ----------------------------------------------------------
    public bool   FileUploads         { get; set; } = true;
    /// <summary>Largest form with its files, in MB. 0: the same as the largest upload.</summary>
    public int    PostMaxMb           { get; set; }
    public int    MaxFileUploads      { get; set; } = 20;
    public int    MaxInputVars        { get; set; } = 1000;
    public int    MaxInputTimeSeconds { get; set; } = 60;
    public int    SocketTimeoutSeconds { get; set; } = 60;

    // -- Sessions ----------------------------------------------------------------------
    public int    SessionMinutes        { get; set; } = 24;
    public bool   SessionCookieHttpOnly { get; set; } = true;
    public bool   SessionCookieSecure   { get; set; }
    /// <summary>"", "Lax", "Strict" or "None".</summary>
    public string SessionSameSite       { get; set; } = "Lax";

    // -- Security ----------------------------------------------------------------------
    /// <summary>Tells visitors the PHP version (X-Powered-By).</summary>
    public bool   ExposePhp       { get; set; }
    public bool   AllowUrlFopen   { get; set; } = true;
    public bool   ShortOpenTag    { get; set; }
    /// <summary>PHP code may not start programs (exec, system, shell_exec, passthru, proc_open, popen).</summary>
    public bool   BlockShellFunctions { get; set; }

    // -- OPcache -----------------------------------------------------------------------
    public bool   OpCache           { get; set; } = true;
    public int    OpCacheMemoryMb   { get; set; } = 128;
    /// <summary>Looks whether a file changed before using its cached copy. Off is faster, but changes need a restart.</summary>
    public bool   OpCacheCheckFiles { get; set; } = true;

    /// <summary>Other php.ini settings. Settings that name a file, folder or extension are not taken.</summary>
    public List<PhpIniLine> Other { get; set; } = [];
}
