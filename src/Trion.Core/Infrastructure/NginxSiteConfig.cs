using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Trion.Plugins.Sdk.Infrastructure;

namespace Trion.Core.Infrastructure;

/// <summary>
/// Turns <see cref="NginxSiteOptions"/> into nginx's own lines, for the Windows generator and for Trion Agent
/// (Linux) alike. <see cref="Clean"/> comes first, on both sides: every free value (a rewrite, a forwarded path,
/// a page, an address) is matched against a narrow rule, and what does not pass is dropped, so nothing but
/// well-formed directives ever reaches a file that nginx reads as root. There is no free-text field on purpose.
/// </summary>
public static partial class NginxSiteConfig
{
    // A regular expression without the characters that end or open an nginx directive (; { } quotes, spaces)
    [GeneratedRegex(@"\A[A-Za-z0-9_\-./^$()\[\]|?*+\\:=!,%~]{1,200}\z")]
    private static partial Regex PatternRule();

    [GeneratedRegex(@"\A[A-Za-z0-9_\-./$?=&:%#~+,@]{1,300}\z")]
    private static partial Regex TargetRule();

    [GeneratedRegex(@"\A/[A-Za-z0-9_\-./]{1,100}\z")]
    private static partial Regex PathRule();

    // An address in numbers (or localhost), never a host name: nginx refuses to start at all while one name in its
    // configuration cannot be looked up, so a typing mistake or a DNS outage would take the whole site down
    [GeneratedRegex(@"\Ahttps?://(localhost|[0-9]{1,3}(\.[0-9]{1,3}){3})(:[0-9]{1,5})?(/[A-Za-z0-9_\-./]{0,100})?\z")]
    private static partial Regex ProxyTargetRule();

    [GeneratedRegex(@"\A[A-Za-z0-9_\-]+\.[A-Za-z0-9]{1,8}\z")]
    private static partial Regex IndexFileRule();

    private static readonly string[] ReferrerPolicies =
        ["no-referrer", "no-referrer-when-downgrade", "origin", "origin-when-cross-origin", "same-origin",
         "strict-origin", "strict-origin-when-cross-origin"];

    /// <summary>A copy with every value in its range and every entry that is not well-formed left out.</summary>
    public static NginxSiteOptions Clean(NginxSiteOptions? o)
    {
        o ??= new NginxSiteOptions();
        var index = (o.IndexFiles ?? "").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
            .Where(f => IndexFileRule().IsMatch(f)).Distinct().Take(8).ToList();
        return new NginxSiteOptions
        {
            UrlMode          = o.UrlMode is NginxUrlModes.Static or NginxUrlModes.Spa ? o.UrlMode : NginxUrlModes.Php,
            IndexFiles       = index.Count > 0 ? string.Join(' ', index) : "index.php index.html index.htm",
            DirectoryListing = o.DirectoryListing,
            NotFoundPage     = IsPath(o.NotFoundPage) ? o.NotFoundPage.Trim() : "",
            Rewrites         = [.. (o.Rewrites ?? []).Where(IsRewrite).Take(100)
                                   .Select(r => new NginxRewrite { Pattern = r.Pattern.Trim(), Target = r.Target.Trim(), Kind = Kind(r.Kind) })],
            Proxies          = [.. (o.Proxies ?? []).Where(IsProxy).DistinctBy(p => p.Path.Trim()).Take(30)
                                   .Select(p => new NginxProxy { Path = p.Path.Trim(), Target = p.Target.Trim(), WebSockets = p.WebSockets })],
            HideVersion      = o.HideVersion,
            BlockHiddenFiles = o.BlockHiddenFiles,
            NoSniff          = o.NoSniff,
            FrameOptions     = o.FrameOptions is "SAMEORIGIN" or "DENY" ? o.FrameOptions : "",
            ReferrerPolicy   = ReferrerPolicies.Contains(o.ReferrerPolicy) ? o.ReferrerPolicy : "",
            HstsDays         = Math.Clamp(o.HstsDays, 0, 730),
            RequestsPerSecond = Math.Clamp(o.RequestsPerSecond, 0, 10_000),
            BlockedAddresses = [.. (o.BlockedAddresses ?? []).Select(a => (a ?? "").Trim()).Where(IsAddress).Distinct().Take(500)],
            StaticCacheDays  = Math.Clamp(o.StaticCacheDays, 0, 365),
            KeepAliveSeconds = Math.Clamp(o.KeepAliveSeconds, 0, 3600),
            PhpTimeoutSeconds    = Math.Clamp(o.PhpTimeoutSeconds <= 0 ? 60 : o.PhpTimeoutSeconds, 5, 86_400),
            UploadTimeoutSeconds = Math.Clamp(o.UploadTimeoutSeconds <= 0 ? 60 : o.UploadTimeoutSeconds, 5, 3600),
            AccessLog        = o.AccessLog,
        };
    }

    /// <summary>Why a rewrite rule is not taken, or null. For the form, so a rule is refused with a reason instead of dropped.</summary>
    public static string? RewriteProblem(NginxRewrite r)
    {
        if (!PatternRule().IsMatch(r.Pattern?.Trim() ?? ""))
            return "The pattern can have letters, digits and the usual signs of a regular expression, but no spaces, quotes, ; or braces.";
        try { _ = new Regex(r.Pattern!.Trim(), RegexOptions.None, TimeSpan.FromSeconds(1)); }
        catch (ArgumentException) { return "The pattern is not a valid regular expression."; }
        return TargetRule().IsMatch(r.Target?.Trim() ?? "") ? null
            : "The new address can have letters, digits and / . - _ ? = & % $ : # ~ + only (no spaces, quotes or ;).";
    }

    /// <summary>Why a forwarded path is not taken, or null.</summary>
    public static string? ProxyProblem(NginxProxy p)
    {
        var path = p.Path?.Trim() ?? "";
        if (!PathRule().IsMatch(path) || path.Contains("..") || path.Contains("//"))
            return "The path starts with / and has letters, digits and / . - _ only, e.g. /api/.";
        if (path.StartsWith("/.well-known", StringComparison.OrdinalIgnoreCase))
            return "Paths under /.well-known are needed for certificates.";
        var target = p.Target?.Trim() ?? "";
        const string wrong = "The program's address is written in numbers, like http://127.0.0.1:3000 or http://192.168.1.20:8080 (host names are not taken: nginx would not start while one cannot be looked up).";
        if (!ProxyTargetRule().IsMatch(target) || target.Contains("..")) return wrong;
        var host = new Uri(target).Host;
        return host == "localhost" || IPAddress.TryParse(host, out _) ? null : wrong;
    }

    private static bool IsRewrite(NginxRewrite? r) => r is not null && RewriteProblem(r) is null;
    private static bool IsProxy(NginxProxy? p)     => p is not null && ProxyProblem(p) is null;
    private static bool IsPath(string? p)          => p is not null && PathRule().IsMatch(p.Trim()) && !p.Contains("..");
    private static string Kind(string? k)          => k is "redirect" or "permanent" ? k : "rewrite";

    /// <summary>An IPv4 or IPv6 address, or a network in CIDR form.</summary>
    public static bool IsAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 50) return false;
        var parts = value.Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var ip) || parts[0].Contains('%')) return false;
        return parts.Length == 1
            || (int.TryParse(parts[1], out var bits) && bits >= 0 && bits <= (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
    }

    // -- nginx's lines ------------------------------------------------------------------------

    /// <summary>What belongs outside the server block (in <c>http</c>): the zone the request limit counts in.</summary>
    public static string HttpLevel(NginxSiteOptions options, string indent)
    {
        var o = Clean(options);
        return o.RequestsPerSecond > 0
            ? $"{indent}limit_req_zone $binary_remote_addr zone=trion_site:10m rate={o.RequestsPerSecond}r/s;\n"
            : "";
    }

    /// <summary>
    /// The server block's settings and the locations that come before the site's main one: rewrites, hidden files,
    /// the cache for static files, forwarded paths.
    /// </summary>
    /// <param name="tls">The block serves HTTPS (HSTS belongs only there).</param>
    /// <param name="missing">Where a static file that is not on disk goes: <c>=404</c>, or the named location of
    /// Trion's game website, which has files of its own.</param>
    public static string ServerLevel(NginxSiteOptions options, bool tls, string missing, string indent)
    {
        var o = Clean(options);
        var b = new StringBuilder();
        void Line(string text) => b.Append(indent).Append(text).Append('\n');

        Line($"index {o.IndexFiles};");
        if (o.HideVersion)      Line("server_tokens off;");
        if (o.DirectoryListing) Line("autoindex on;");
        if (!o.AccessLog)       Line("access_log off;");
        Line($"keepalive_timeout {o.KeepAliveSeconds}s;");
        Line($"client_body_timeout {o.UploadTimeoutSeconds}s;");
        Line($"fastcgi_read_timeout {o.PhpTimeoutSeconds}s;");
        if (o.NotFoundPage.Length > 0) Line($"error_page 404 {o.NotFoundPage};");

        if (o.NoSniff)                    Line("add_header X-Content-Type-Options \"nosniff\" always;");
        if (o.FrameOptions.Length > 0)    Line($"add_header X-Frame-Options \"{o.FrameOptions}\" always;");
        if (o.ReferrerPolicy.Length > 0)  Line($"add_header Referrer-Policy \"{o.ReferrerPolicy}\" always;");
        if (tls && o.HstsDays > 0)        Line($"add_header Strict-Transport-Security \"max-age={o.HstsDays * 86_400L}\" always;");

        if (o.RequestsPerSecond > 0)
        {
            Line($"limit_req zone=trion_site burst={o.RequestsPerSecond * 2} nodelay;");
            Line("limit_req_status 429;");
        }
        foreach (var address in o.BlockedAddresses) Line($"deny {address};");

        foreach (var r in o.Rewrites)
            Line($"rewrite {r.Pattern} {r.Target} {(r.Kind == "rewrite" ? "last" : r.Kind)};");

        if (o.BlockHiddenFiles)
        {
            // .well-known stays open: certificates (ACME) and other standard files live there
            Line(@"location ~ /\.(?!well-known/) {");
            Line("    deny all;");
            Line("}");
        }
        if (o.StaticCacheDays > 0)
        {
            Line(@"location ~* \.(?:css|js|mjs|png|jpe?g|gif|ico|svg|webp|avif|woff2?|ttf|otf|eot|mp4|webm)$ {");
            Line($"    expires {o.StaticCacheDays}d;");
            Line($"    try_files $uri {missing};");
            Line("}");
        }
        foreach (var p in o.Proxies)
        {
            Line($"location ^~ {p.Path} {{");
            Line($"    proxy_pass {p.Target};");
            Line("    proxy_http_version 1.1;");
            Line("    proxy_set_header Host $host;");
            Line("    proxy_set_header X-Real-IP $remote_addr;");
            Line("    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;");
            Line("    proxy_set_header X-Forwarded-Proto $scheme;");
            if (p.WebSockets)
            {
                Line("    proxy_set_header Upgrade $http_upgrade;");
                Line("    proxy_set_header Connection \"upgrade\";");
                Line("    proxy_read_timeout 1h;");
            }
            Line("}");
        }
        return b.ToString();
    }

    /// <summary>The site's main location: what happens to an address that is no file.</summary>
    public static string MainLocation(NginxSiteOptions options, string indent)
    {
        var tail = Clean(options).UrlMode switch
        {
            NginxUrlModes.Static => "=404",
            NginxUrlModes.Spa    => "/index.html",
            _                    => "/index.php?$query_string",
        };
        return $"{indent}location / {{\n{indent}    try_files $uri $uri/ {tail};\n{indent}}}\n";
    }
}
