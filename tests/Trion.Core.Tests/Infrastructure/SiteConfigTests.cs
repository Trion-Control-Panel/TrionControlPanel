using Trion.Core.Infrastructure;
using Trion.Plugins.Sdk.Infrastructure;
using Xunit;

namespace Trion.Core.Tests.Infrastructure;

/// <summary>
/// Settings → Web Server → nginx / PHP: what the options become in nginx's configuration and php.ini, and that
/// nothing but well-formed values gets there (both files are read by programs that start as root).
/// </summary>
public sealed class SiteConfigTests
{
    // -- nginx ---------------------------------------------------------------------------------

    [Fact]
    public void Defaults_are_the_site_as_it_was_plus_two_safe_refusals()
    {
        var o = new NginxSiteOptions();
        var server = NginxSiteConfig.ServerLevel(o, tls: false, "=404", "    ");
        Assert.Contains("index index.php index.html index.htm;", server);
        Assert.Contains("server_tokens off;", server);
        Assert.Contains(@"location ~ /\.(?!well-known/) {", server);
        Assert.DoesNotContain("rewrite", server);
        Assert.DoesNotContain("limit_req", server);
        Assert.DoesNotContain("Strict-Transport-Security", server);
        Assert.Equal("", NginxSiteConfig.HttpLevel(o, ""));
        Assert.Contains("try_files $uri $uri/ /index.php?$query_string;", NginxSiteConfig.MainLocation(o, "    "));
    }

    [Theory]
    [InlineData(NginxUrlModes.Static, "try_files $uri $uri/ =404;")]
    [InlineData(NginxUrlModes.Spa, "try_files $uri $uri/ /index.html;")]
    [InlineData("anything else", "try_files $uri $uri/ /index.php?$query_string;")]
    public void An_address_that_is_no_file(string mode, string expected) =>
        Assert.Contains(expected, NginxSiteConfig.MainLocation(new NginxSiteOptions { UrlMode = mode }, ""));

    [Fact]
    public void Rewrites_redirects_and_forwarded_paths()
    {
        var o = new NginxSiteOptions
        {
            Rewrites =
            [
                new() { Pattern = "^/old/(.*)$", Target = "/new/$1", Kind = "permanent" },
                new() { Pattern = "^/item/([0-9]+)$", Target = "/item.php?id=$1", Kind = "rewrite" },
            ],
            Proxies = [new() { Path = "/api/", Target = "http://127.0.0.1:3000", WebSockets = true }],
            StaticCacheDays = 30, RequestsPerSecond = 20, HstsDays = 180, FrameOptions = "DENY",
            BlockedAddresses = ["203.0.113.7", "198.51.100.0/24", "2001:db8::/32"],
            NotFoundPage = "/404.html", AccessLog = false,
        };
        var server = NginxSiteConfig.ServerLevel(o, tls: true, "@trion_gamesite", "");
        Assert.Contains("rewrite ^/old/(.*)$ /new/$1 permanent;", server);
        Assert.Contains("rewrite ^/item/([0-9]+)$ /item.php?id=$1 last;", server);
        Assert.Contains("location ^~ /api/ {", server);
        Assert.Contains("proxy_pass http://127.0.0.1:3000;", server);
        Assert.Contains("proxy_set_header Upgrade $http_upgrade;", server);
        Assert.Contains("expires 30d;", server);
        Assert.Contains("try_files $uri @trion_gamesite;", server);   // the game website's own files are not on disk
        Assert.Contains("limit_req zone=trion_site burst=40 nodelay;", server);
        Assert.Contains("max-age=15552000", server);
        Assert.Contains("add_header X-Frame-Options \"DENY\" always;", server);
        Assert.Contains("deny 198.51.100.0/24;", server);
        Assert.Contains("deny 2001:db8::/32;", server);
        Assert.Contains("error_page 404 /404.html;", server);
        Assert.Contains("access_log off;", server);
        Assert.Contains("rate=20r/s", NginxSiteConfig.HttpLevel(o, ""));
        // HSTS only where the block serves HTTPS
        Assert.DoesNotContain("Strict-Transport-Security", NginxSiteConfig.ServerLevel(o, tls: false, "=404", ""));
    }

    [Theory]
    [InlineData("^/a$; return 200 owned", "/b")]         // would end the directive and start another
    [InlineData("^/a$", "/b; include /etc/passwd")]
    [InlineData("^/a {", "/b")]
    [InlineData("^/a\"", "/b")]
    [InlineData("^/(unclosed", "/b")]                     // not a regular expression: nginx would not start
    [InlineData("", "/b")]
    public void A_rewrite_that_could_break_out_is_refused_and_never_written(string pattern, string target)
    {
        var rule = new NginxRewrite { Pattern = pattern, Target = target };
        Assert.NotNull(NginxSiteConfig.RewriteProblem(rule));
        Assert.DoesNotContain("rewrite", NginxSiteConfig.ServerLevel(new NginxSiteOptions { Rewrites = [rule] }, false, "=404", ""));
    }

    [Theory]
    [InlineData("/api/", "http://127.0.0.1:3000", true)]
    [InlineData("/app", "https://192.168.1.20:8443/base/", true)]
    [InlineData("/app", "http://localhost:8080", true)]
    [InlineData("/app", "https://backend.example.com/base/", false)]   // a name nginx may not be able to look up: it would not start
    [InlineData("/app", "http://999.1.1.1:80", false)]
    [InlineData("/", "http://127.0.0.1:3000", false)]                  // the site's own location
    [InlineData("api/", "http://127.0.0.1:3000", false)]
    [InlineData("/a/../b/", "http://127.0.0.1:3000", false)]
    [InlineData("/.well-known/acme-challenge/", "http://127.0.0.1:3000", false)]
    [InlineData("/api/", "http://127.0.0.1:3000; }", false)]
    [InlineData("/api/", "unix:/run/x.sock", false)]
    [InlineData("/api/ {", "http://127.0.0.1:3000", false)]
    public void Forwarded_paths(string path, string target, bool ok) =>
        Assert.Equal(ok, NginxSiteConfig.ProxyProblem(new NginxProxy { Path = path, Target = target }) is null);

    [Theory]
    [InlineData("203.0.113.7", true)]
    [InlineData("198.51.100.0/24", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("198.51.100.0/33", false)]
    [InlineData("all; allow all", false)]
    [InlineData("example.com", false)]
    public void Blocked_addresses(string value, bool ok) => Assert.Equal(ok, NginxSiteConfig.IsAddress(value));

    [Fact]
    public void Values_out_of_range_are_brought_back()
    {
        var o = NginxSiteConfig.Clean(new NginxSiteOptions
        {
            IndexFiles = "index.php; evil ../x.html start.html", FrameOptions = "ALLOW-FROM x", ReferrerPolicy = "\"; bad",
            HstsDays = 99999, KeepAliveSeconds = -5, PhpTimeoutSeconds = 0, NotFoundPage = "404.html",
        });
        Assert.Equal("start.html", o.IndexFiles);   // "index.php;" is not a file name
        Assert.Equal("", o.FrameOptions);
        Assert.Equal("", o.ReferrerPolicy);
        Assert.Equal(730, o.HstsDays);
        Assert.Equal(0, o.KeepAliveSeconds);
        Assert.Equal(60, o.PhpTimeoutSeconds);
        Assert.Equal("", o.NotFoundPage);
    }

    // -- php.ini -------------------------------------------------------------------------------

    [Fact]
    public void PhpIni_defaults()
    {
        var lines = PhpIniConfig.Lines(new PhpIniOptions(), uploadMb: 32);
        Assert.Contains("error_reporting = E_ALL & ~E_DEPRECATED", lines);
        Assert.Contains("display_errors = Off", lines);
        Assert.Contains("post_max_size = 32M", lines);
        Assert.Contains("session.gc_maxlifetime = 1440", lines);
        Assert.Contains("session.cookie_samesite = \"Lax\"", lines);
        Assert.Contains("expose_php = Off", lines);
        Assert.Contains("opcache.enable = 1", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("disable_functions"));
    }

    [Fact]
    public void A_form_is_never_smaller_than_the_largest_file()
    {
        Assert.Contains("post_max_size = 64M", PhpIniConfig.Lines(new PhpIniOptions { PostMaxMb = 8 }, uploadMb: 64));
        Assert.Contains("post_max_size = 200M", PhpIniConfig.Lines(new PhpIniOptions { PostMaxMb = 200 }, uploadMb: 64));
    }

    [Fact]
    public void PhpIni_switches()
    {
        var lines = PhpIniConfig.Lines(new PhpIniOptions
        {
            DisplayErrors = true, ErrorLevel = "errors", BlockShellFunctions = true, OpCache = false, SessionMinutes = 120,
            Other = [new() { Name = "session.name", Value = "SITE" }, new() { Name = "Date.Default_Latitude", Value = "52.5" },
                     new() { Name = "highlight.comment", Value = "a b" }],
        }, 32);
        Assert.Contains("display_errors = On", lines);
        Assert.Contains(lines, l => l.StartsWith("error_reporting = E_ERROR | E_PARSE"));
        Assert.Contains(lines, l => l.StartsWith("disable_functions = exec,"));
        Assert.Contains("opcache.enable = 0", lines);
        Assert.Contains("session.gc_maxlifetime = 7200", lines);
        Assert.Contains("session.name = SITE", lines);
        Assert.Contains("date.default_latitude = 52.5", lines);
        Assert.Contains("highlight.comment = \"a b\"", lines);
    }

    [Theory]
    [InlineData("extension", "evil")]                     // code PHP-FPM would load as root
    [InlineData("zend_extension", "opcache")]
    [InlineData("error_log", "syslog")]                   // a file root opens
    [InlineData("auto_prepend_file", "x.php")]
    [InlineData("session.save_path", "N")]
    [InlineData("sendmail_path", "x")]
    [InlineData("open_basedir", "x")]
    [InlineData("disable_functions", "")]
    [InlineData("memory_limit", "1G")]                    // has its own field
    [InlineData("session.name", "a/b")]                   // no value can be a path
    [InlineData("session.name", "a\"\nextension=evil")]
    [InlineData("session name", "x")]
    [InlineData("[PHP]\nextension", "x")]
    public void A_setting_that_names_a_file_or_code_is_refused_and_never_written(string name, string value)
    {
        var line = new PhpIniLine { Name = name, Value = value };
        Assert.NotNull(PhpIniConfig.LineProblem(line));
        Assert.DoesNotContain(PhpIniConfig.Lines(new PhpIniOptions { Other = [line] }, 32), l => l.Contains("evil") || l.StartsWith(name + " ="));
    }
}
