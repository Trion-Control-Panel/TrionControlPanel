using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Trion.Plugins.Sdk.Web;

namespace Trion.Plugin.WebServer.PublicSite;

/// <summary>Who is signed in on the players' website: a game account of one server.</summary>
public sealed record SiteUser(string Slug, long AccountId, string Name);

/// <summary>
/// The players' website's own sign-in: a cookie (<c>trion_site</c>) sealed with Trion's data protection keys,
/// valid for seven days and for the server it was made for. It has nothing to do with Trion's own sign-in
/// (<c>trion_auth</c>): a player is never a Trion user. Forms carry a token that must equal the
/// <c>trion_site_csrf</c> cookie, so another site cannot send them.
/// </summary>
public sealed class SiteSession(IDataProtectionProvider protection)
{
    private const string Cookie     = "trion_site";
    private const string CsrfCookie = "trion_site_csrf";
    private static readonly TimeSpan Life = TimeSpan.FromDays(7);

    private readonly ITimeLimitedDataProtector _protector =
        protection.CreateProtector("Trion.GameSite.Session.v1").ToTimeLimitedDataProtector();

    public SiteUser? Read(HttpContext ctx, string slug)
    {
        if (ctx.Request.Cookies[Cookie] is not { Length: > 0 and < 2048 } value) return null;
        try
        {
            var parts = _protector.Unprotect(value).Split('\n');
            return parts.Length == 3 && parts[0] == slug && long.TryParse(parts[1], out var id)
                ? new SiteUser(parts[0], id, parts[2]) : null;
        }
        catch (CryptographicException)
        {
            return null;   // expired, or not ours
        }
    }

    public void SignIn(HttpContext ctx, SiteUser user) =>
        ctx.Response.Cookies.Append(Cookie, _protector.Protect($"{user.Slug}\n{user.AccountId}\n{user.Name}", Life), Options(ctx, Life));

    public void SignOut(HttpContext ctx) => ctx.Response.Cookies.Delete(Cookie, Options(ctx, null));

    /// <summary>The form token of this browser; made on its first page.</summary>
    public string Csrf(HttpContext ctx)
    {
        if (ctx.Request.Cookies[CsrfCookie] is { Length: 32 } have && have.All(Uri.IsHexDigit)) return have;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        ctx.Response.Cookies.Append(CsrfCookie, token, Options(ctx, Life));
        return token;
    }

    public static bool CsrfMatches(HttpContext ctx, string? sent) =>
        ctx.Request.Cookies[CsrfCookie] is { Length: 32 } have && sent is { Length: 32 }
        && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(have), System.Text.Encoding.ASCII.GetBytes(sent));

    /// <summary>The options of every cookie of the site; Secure when the visitor uses HTTPS, which the host knows.</summary>
    public static CookieOptions Options(HttpContext ctx, TimeSpan? life) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure   = ctx.RequestServices.GetService<IPublicSite>()?.IsHttps(ctx) ?? false,
        Path     = "/",
        MaxAge   = life,
        IsEssential = true,
    };
}

/// <summary>
/// Counts what one address (or one account name) did lately, in memory: new accounts per day, wrong
/// passwords per quarter of an hour. Enough to stop guessing and mass sign-ups; a restart forgets it.
/// </summary>
public sealed class SiteThrottle
{
    private readonly ConcurrentDictionary<string, List<DateTime>> _hits = new();
    private DateTime _swept = DateTime.UtcNow;

    /// <summary>How many times <paramref name="key"/> was counted within <paramref name="window"/>.</summary>
    public int Count(string key, TimeSpan window)
    {
        if (!_hits.TryGetValue(key, out var list)) return 0;
        lock (list)
        {
            list.RemoveAll(t => DateTime.UtcNow - t > window);
            return list.Count;
        }
    }

    public void Add(string key)
    {
        var list = _hits.GetOrAdd(key, _ => []);
        lock (list) list.Add(DateTime.UtcNow);
        Sweep();
    }

    public void Clear(string key) => _hits.TryRemove(key, out _);

    // Nothing here is kept longer than a day
    private void Sweep()
    {
        if (DateTime.UtcNow - _swept < TimeSpan.FromMinutes(10)) return;
        _swept = DateTime.UtcNow;
        foreach (var (key, list) in _hits)
        {
            lock (list)
            {
                list.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromDays(1));
                if (list.Count == 0) _hits.TryRemove(key, out _);
            }
        }
    }
}
