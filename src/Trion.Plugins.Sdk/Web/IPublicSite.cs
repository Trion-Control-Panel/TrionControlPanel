using Microsoft.AspNetCore.Http;

namespace Trion.Plugins.Sdk.Web;

/// <summary>Where the web server stands, for a module that shows a site through it.</summary>
/// <param name="Url">The site's address when the web server is set up, else null.</param>
/// <param name="Prefix">The path the web server hands requests to right now, or null: no site is switched on.</param>
public sealed record PublicSiteState(bool WebServerInstalled, bool WebServerRunning, string? Url, string? Prefix);

/// <summary>
/// A website for people outside (players, not Trion users), shown through Trion's web server (nginx). A module maps
/// its pages in <c>ITrionPlugin.MapEndpoints</c> under a prefix of its own (<c>/gamesite</c>) and switches the site
/// on here: nginx then serves a file of the web root when there is one and hands every other request to that
/// prefix, with a key only nginx has. One site at a time. Host-provided. SDK 2.8.
/// <para>
/// Such endpoints are AllowAnonymous (the visitors have no Trion account), so each of them must check
/// <see cref="Accepts"/> first and answer 404 when it is false: that is what keeps the site off Trion's own port.
/// </para>
/// </summary>
public interface IPublicSite
{
    /// <summary>
    /// Switches the site on: writes the web server's configuration for <paramref name="prefix"/>
    /// (<c>/</c> + small letters, digits and -, up to 30) and applies it.
    /// </summary>
    Task EnableAsync(string prefix, CancellationToken ct = default);

    /// <summary>Switches it off: the web server answers as it did before.</summary>
    Task DisableAsync(CancellationToken ct = default);

    PublicSiteState GetState();

    /// <summary>The request came through the web server (it carries the key) for the prefix that is switched on.</summary>
    bool Accepts(HttpContext context);

    /// <summary>The visitor's address as the web server saw it. Only meaningful when <see cref="Accepts"/> is true.</summary>
    string VisitorAddress(HttpContext context);

    /// <summary>The visitor uses HTTPS (for the Secure flag of a cookie).</summary>
    bool IsHttps(HttpContext context);

    /// <summary>The request's path as the visitor sees it, without the prefix ("/players").</summary>
    string VisitorPath(HttpContext context);
}
