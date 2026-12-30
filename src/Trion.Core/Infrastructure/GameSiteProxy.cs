using System.Text;
using System.Text.RegularExpressions;

namespace Trion.Core.Infrastructure;

/// <summary>
/// The nginx lines that put a module's website for outside visitors (the SDK's IPublicSite; the module maps its
/// pages in Trion.Web under a prefix of its own, <c>/gamesite</c>) behind the web server: a file that exists in
/// the web root is served as before (downloads, the owner's own pages, .php), everything else goes to Trion,
/// under that prefix, with the key that proves it came through nginx and the visitor's address. Shared by the
/// Windows generator and Trion Agent (Linux), which both check the three values with these rules first.
/// </summary>
public static partial class GameSiteProxy
{
    public const string KeyHeader     = "X-Trion-Site-Key";
    public const string AddressHeader = "X-Real-IP";
    public const string SchemeHeader  = "X-Forwarded-Proto";
    /// <summary>The prefix of installs that switched the site on before the prefix became a setting.</summary>
    public const string DefaultPrefix = "/gamesite";

    [GeneratedRegex(@"\Ahttps?://127\.0\.0\.1:[0-9]{1,5}\z")]
    private static partial Regex UpstreamRule();

    [GeneratedRegex(@"\A[a-f0-9]{32,64}\z")]
    private static partial Regex KeyRule();

    // "/" + small letters, digits and -, up to 30: nothing that means anything to nginx
    [GeneratedRegex(@"\A/[a-z0-9-]{1,30}\z")]
    private static partial Regex PrefixRule();

    public static bool IsUpstream(string? value) => value is not null && UpstreamRule().IsMatch(value);
    public static bool IsKey(string? value)      => value is not null && KeyRule().IsMatch(value);
    public static bool IsPrefix(string? value)   => value is not null && PrefixRule().IsMatch(value);

    /// <summary>The two locations, each line indented by <paramref name="indent"/>. The three values must have passed the checks.</summary>
    public static string Locations(string upstream, string key, string prefix, string indent)
    {
        if (!IsUpstream(upstream) || !IsKey(key) || !IsPrefix(prefix))
            throw new ArgumentException("Not a loopback address, not a key or not a prefix.");
        var b = new StringBuilder();
        void Line(string text) => b.Append(indent).Append(text).Append('\n');
        Line("# A Trion module's website: files in the web root first, then the site");
        Line("location / {");
        Line("    try_files $uri @trion_gamesite;");
        Line("}");
        Line("location @trion_gamesite {");
        Line($"    rewrite ^(.*)$ {prefix}$1 break;");
        Line($"    proxy_pass {upstream};");
        Line("    proxy_http_version 1.1;");
        Line("    proxy_set_header Host $host;");
        Line($"    proxy_set_header {AddressHeader} $remote_addr;");
        Line($"    proxy_set_header {SchemeHeader} $scheme;");
        Line($"    proxy_set_header {KeyHeader} {key};");
        Line("    proxy_redirect off;");
        // Trion's own HTTPS rule is for its panel, not for this site's host name
        Line("    proxy_hide_header Strict-Transport-Security;");
        Line("    proxy_connect_timeout 5s;");
        Line("    proxy_read_timeout 30s;");
        Line("}");
        return b.ToString();
    }
}
