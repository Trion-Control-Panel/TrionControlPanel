using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Trion.Plugin.WebServer.PublicSite.Pages;
using Trion.Plugins.Sdk.Game;
using Trion.Plugins.Sdk.Phoenix;
using Trion.Plugins.Sdk.Web;

namespace Trion.Plugin.WebServer.PublicSite;

/// <summary>
/// The players' website (Settings, Web Server, Game website), under <see cref="GameWebsite.Prefix"/>: start page,
/// Players, Create account, Sign in, the account with its characters and password. Plain pages rendered here
/// (<c>PublicSite/Pages</c>), with a sign-in of their own (<see cref="SiteSession"/>): a game account, never a Trion user.
/// <para>
/// These routes are AllowAnonymous on purpose, the one exception to "every endpoint needs a signed-in Trion
/// user": the visitors are players, who have no Trion account. In its place the host must accept every request
/// (<see cref="IPublicSite.Accepts"/>: it came through nginx, with the key only nginx has, for this prefix), so the
/// site is reached through the web server only, never on Trion's own port, and only while it is switched on.
/// </para>
/// </summary>
public static class GameSiteEndpoints
{
    private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);

    /// <summary>The visitor's answer to "may this site show ads from an advertising network?": "yes" or "no".</summary>
    private const string AdsCookie = "trion_site_ads";

    private static readonly Lazy<byte[]?> Stylesheet = new(ReadStylesheet);

    public static void Map(IEndpointRouteBuilder app)
    {
        var site = app.MapGroup(GameWebsite.Prefix)
            .AllowAnonymous()          // see the class comment: the host's check of nginx's key stands in
            .DisableAntiforgery()      // the site's forms carry their own token (SiteSession.Csrf): its cookies are not Trion's
            .ExcludeFromDescription()
            .AddEndpointFilter(GateAsync);

        // (Delegate): a method that takes an HttpContext and returns Task<IResult> would otherwise be taken as a
        // plain RequestDelegate, and the page it returns would be thrown away
        site.MapGet("/", (Delegate)HomeAsync);
        site.MapGet("/players", (Delegate)PlayersAsync);
        site.MapGet("/register", (Delegate)RegisterFormAsync);
        site.MapPost("/register", (Delegate)RegisterAsync);
        site.MapGet("/login", (Delegate)LoginFormAsync);
        site.MapPost("/login", (Delegate)LoginAsync);
        site.MapPost("/logout", (Delegate)LogoutAsync);
        site.MapGet("/account", (Delegate)AccountAsync);
        site.MapPost("/account/password", (Delegate)PasswordAsync);
        site.MapGet("/ad/{id:int}", (Delegate)AdImageAsync);
        site.MapGet("/ad/{id:int}/frame", (Delegate)AdFrameAsync);
        site.MapPost("/ads/choice", (Delegate)AdsChoiceAsync);
        site.MapGet("/site.css", (Delegate)StylesheetResult);
        site.MapGet("/fonts/{name}", (Delegate)FontResult);
        // Everything else under the prefix ends here, so no path of the site ever falls through to Trion's own pages
        site.Map("/{**path}", (Delegate)NotFoundAsync);
    }

    // -- The gate: the host's check, the switch, and what the pages may load ------------------

    private static async ValueTask<object?> GateAsync(EndpointFilterInvocationContext inv, EndpointFilterDelegate next)
    {
        var ctx = inv.HttpContext;
        var sp  = ctx.RequestServices;
        if (sp.GetService<IPublicSite>() is not { } web || !web.Accepts(ctx)
            || !(await GameWebsite.Shared.OptionsAsync(sp, ctx.RequestAborted)).Enabled)
            return Results.NotFound();

        var h = ctx.Response.Headers;
        // frame-src 'self': an ad network's code runs in a frame of this site (AdFrameAsync), nowhere else
        h.ContentSecurityPolicy = "default-src 'none'; style-src 'self'; font-src 'self'; img-src 'self' data:; frame-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        h.XContentTypeOptions   = "nosniff";
        h["Referrer-Policy"]    = "same-origin";
        h.CacheControl          = "no-store";
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = 16 * 1024;

        try
        {
            return await next(inv);
        }
        catch (GameDataUnavailableException e)
        {
            // Why goes to Trion's log and the Game website settings page; a visitor only learns that it is away
            sp.GetService<ILoggerFactory>()?.CreateLogger("Trion.GameSite").LogWarning("Game website: {Message}", e.Message);
            var options = await GameWebsite.Shared.OptionsAsync(sp, ctx.RequestAborted);
            var lang    = GameWebsite.Language(ctx);
            var frame   = new SiteFrame("", "", "", null, false, false, false, "", "", SiteFrame.NoAds, false, false, "/", lang);
            frame = frame with { Title = options.Title.Length > 0 ? options.Title : frame.T("Game server") };
            return Page<NoticePage>(new()
            {
                ["Frame"] = frame, ["Heading"] = frame.T("Back soon"),
                ["Text"]  = frame.T("The realm's databases do not answer at the moment. Please try again in a few minutes."),
            }, StatusCodes.Status503ServiceUnavailable);
        }
    }

    // -- One request ------------------------------------------------------------------------

    private sealed class Req
    {
        public required HttpContext        Ctx      { get; init; }
        public required GameWebsiteOptions Settings { get; init; }
        public required SiteSession        Session  { get; init; }
        public required SiteThrottle       Throttle { get; init; }
        public IGameAccounts? Accounts { get; init; }
        public GameRealm?     Realm    { get; init; }
        public SiteUser?      User     { get; init; }
        public required SiteFrame Frame { get; init; }

        /// <summary>The game's accounts; only asked for after <see cref="Realm"/> was found, so they are there.</summary>
        public IGameAccounts Site => Accounts!;

        /// <summary>The server's slug, for every call to <see cref="Site"/>.</summary>
        public string Slug => Realm!.Slug;

        /// <summary>The visitor's address, as the web server saw it.</summary>
        public string Address =>
            Ctx.RequestServices.GetService<IPublicSite>()?.VisitorAddress(Ctx) is { Length: > 0 and <= 64 } a ? a : "unknown";

        public string T(string english, params object?[] args) => Frame.T(english, args);

        public static async Task<Req> CreateAsync(HttpContext ctx)
        {
            var sp       = ctx.RequestServices;
            var ct       = ctx.RequestAborted;
            var site     = GameWebsite.Shared;
            var settings = await site.OptionsAsync(sp, ct);
            var session  = site.Session(sp);
            var lang     = GameWebsite.Language(ctx);

            // The game server the site belongs to is the one that runs; its accounts are the Database Access module's
            var accounts = sp.GetService<IGameAccounts>();
            GameRealm? realm = null;
            if (await GameWebsite.ServerSlugAsync(sp, ct) is { } slug)
            {
                if (accounts is null) throw new GameDataUnavailableException("The Database Access module is not loaded, so the game website cannot read the game's accounts.");
                realm = await accounts.OpenAsync(slug, ct);
            }
            var user = realm is null ? null : session.Read(ctx, realm.Slug);

            // Phoenix decides whether there are ads; an ad network's code waits for the visitor's own yes
            var ads      = sp.GetService<IPhoenixContent>() is { } phoenix ? await phoenix.GetSiteAdsAsync(ct) : SiteFrame.NoAds;
            var choice   = ctx.Request.Cookies[AdsCookie];
            var hasCode  = ads.Any(a => a.Kind == "code");
            var frame    = new SiteFrame(
                "", realm?.Core ?? "", realm?.Expansion ?? "", user?.Name,
                settings.RegistrationOpen && realm is not null, settings.ShowPlayers && realm is not null,
                realm?.SignsInByEmail ?? false, settings.CommunityUrl, session.Csrf(ctx),
                ads, hasCode && choice == "yes", hasCode && choice is not ("yes" or "no"),
                // The page's address as the visitor sees it (without Trion's own prefix), to come back to after a form
                sp.GetService<IPublicSite>()?.VisitorPath(ctx) is { Length: > 0 } path && path.StartsWith('/') ? path : "/",
                lang);
            frame = frame with { Title = settings.Title.Length > 0 ? settings.Title : realm?.Name ?? frame.T("Game server") };
            return new Req
            {
                Ctx = ctx, Settings = settings, Session = session, Throttle = site.Throttle,
                Accounts = accounts, Realm = realm, User = user, Frame = frame,
            };
        }

        public IResult Notice(string heading, string text, int status = StatusCodes.Status200OK) =>
            Page<NoticePage>(new() { ["Frame"] = Frame, ["Heading"] = heading, ["Text"] = text }, status);

        public IResult PageNotFound() =>
            Notice(T("Page not found"), T("There is nothing at this address."), StatusCodes.Status404NotFound);

        public IResult NoServer() =>
            Notice(T("Not set up yet"), T("This realm's owner has not installed a game server yet. Come back soon."), StatusCodes.Status503ServiceUnavailable);

        /// <summary>The form's fields when its token is the browser's own, else null.</summary>
        public async Task<IFormCollection?> FormAsync()
        {
            if (!Ctx.Request.HasFormContentType) return null;
            var form = await Ctx.Request.ReadFormAsync(Ctx.RequestAborted);
            return SiteSession.CsrfMatches(Ctx, form["_csrf"]) ? form : null;
        }

        public IResult Expired() =>
            Notice(T("Please try again"), T("The form was open for too long, or cookies are switched off in your browser. Go back, reload the page and send it again."),
                StatusCodes.Status400BadRequest);
    }

    private static RazorComponentResult<T> Page<T>(Dictionary<string, object?> parameters, int status = StatusCodes.Status200OK)
        where T : Microsoft.AspNetCore.Components.IComponent =>
        new(parameters) { StatusCode = status };

    private static string Field(IFormCollection form, string name, int max)
    {
        var v = form[name].ToString();
        return v.Length <= max ? v : v[..max];
    }

    private static async Task<IResult> NotFoundAsync(HttpContext ctx) => (await Req.CreateAsync(ctx)).PageNotFound();

    // -- The stylesheet (PublicSite/site.css, carried inside the module) -----------------------

    private static byte[]? ReadStylesheet() => ReadAsset("PublicSite/site.css");

    /// <summary>A file the module carries inside itself (its name as the project file gives it).</summary>
    private static byte[]? ReadAsset(string logicalName)
    {
        var assembly = typeof(GameSiteEndpoints).Assembly;
        var name     = assembly.GetManifestResourceNames().FirstOrDefault(n => n.Equals(logicalName, StringComparison.OrdinalIgnoreCase));
        if (name is null) return null;
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>The site's one stylesheet. Its address carries the module's version, so a day in the browser's cache is safe.</summary>
    private static Task<IResult> StylesheetResult(HttpContext ctx)
    {
        if (Stylesheet.Value is not { } css) return Task.FromResult(Results.NotFound());
        ctx.Response.Headers.CacheControl = "public, max-age=86400";
        return Task.FromResult(Results.Bytes(css, "text/css; charset=utf-8"));
    }

    // The headings' typeface (Cinzel, SIL Open Font License: PublicSite/fonts/OFL.txt), served by the site itself
    // so a visitor's browser asks no font service. Only these two files, whatever name is asked for.
    private static readonly Dictionary<string, Lazy<byte[]?>> Fonts = new(StringComparer.Ordinal)
    {
        ["cinzel-latin.woff2"]     = new(() => ReadAsset("PublicSite/fonts/cinzel-latin.woff2")),
        ["cinzel-latin-ext.woff2"] = new(() => ReadAsset("PublicSite/fonts/cinzel-latin-ext.woff2")),
    };

    private static Task<IResult> FontResult(string name, HttpContext ctx)
    {
        if (!Fonts.TryGetValue(name, out var font) || font.Value is not { } bytes) return Task.FromResult(Results.NotFound());
        ctx.Response.Headers.CacheControl = "public, max-age=2592000";
        return Task.FromResult(Results.Bytes(bytes, "font/woff2"));
    }

    // -- Ads (Phoenix decides whether there are any: IPhoenixContent) -------------------------

    /// <summary>A banner's picture, from this site itself: the visitor's browser never asks Phoenix for it.</summary>
    private static async Task<IResult> AdImageAsync(int id, HttpContext ctx)
    {
        if (ctx.RequestServices.GetService<IPhoenixContent>() is not { } phoenix
            || await phoenix.GetSiteAdImageAsync(id, ctx.RequestAborted) is not { } image)
            return Results.NotFound();
        ctx.Response.Headers.CacheControl = "public, max-age=3600";
        return Results.Bytes(image.Bytes, image.ContentType);
    }

    /// <summary>
    /// An ad network's code, as a page of its own for a frame. Only for a visitor who agreed to such ads. The
    /// page is sandboxed by its own header as well as by the frame: it runs scripts, but as a stranger to this
    /// site, so it can read neither the page around it nor the visitor's sign-in.
    /// </summary>
    private static async Task<IResult> AdFrameAsync(int id, HttpContext ctx)
    {
        var ads = ctx.RequestServices.GetService<IPhoenixContent>() is { } phoenix
            ? await phoenix.GetSiteAdsAsync(ctx.RequestAborted) : SiteFrame.NoAds;
        if (ctx.Request.Cookies[AdsCookie] != "yes" || ads.FirstOrDefault(a => a.Id == id && a.Kind == "code") is not { Code: { } code })
            return Results.NotFound();
        var lang  = GameWebsite.Language(ctx);
        var title = WebUtility.HtmlEncode(new SiteFrame("", "", "", null, false, false, false, "", "", SiteFrame.NoAds, false, false, "/", lang).T("Advertisement"));
        ctx.Response.Headers.ContentSecurityPolicy = "sandbox allow-scripts allow-popups allow-popups-to-escape-sandbox; frame-ancestors 'self'";
        return Results.Content(
            $"<!DOCTYPE html><html lang=\"{lang}\"><head><meta charset=\"utf-8\"><meta name=\"robots\" content=\"noindex\"><title>{title}</title>" +
            "<style>html,body{margin:0;padding:0;background:transparent;overflow:hidden}body{display:flex;justify-content:center}</style></head><body>" +
            code + "</body></html>", "text/html; charset=utf-8");
    }

    private static async Task<IResult> AdsChoiceAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (await r.FormAsync() is not { } form) return r.Expired();
        var options = SiteSession.Options(ctx, TimeSpan.FromDays(180));
        switch (form["choice"].ToString())
        {
            case "yes": ctx.Response.Cookies.Append(AdsCookie, "yes", options); break;
            case "no":  ctx.Response.Cookies.Append(AdsCookie, "no", options); break;
            default:    ctx.Response.Cookies.Delete(AdsCookie, options); break;   // asked again on the next page
        }
        // Back to the page the visitor was on, when it is a page of this site
        var back = form["back"].ToString();
        return Results.Redirect(back.StartsWith('/') && !back.StartsWith("//") && !back.Contains('\\') && back.Length <= 200 ? back : "/");
    }

    // -- Pages ------------------------------------------------------------------------------

    private static async Task<IResult> HomeAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (r.Realm is null) return r.NoServer();
        var realm = await r.Site.GetSummaryAsync(r.Slug, ctx.RequestAborted);
        // What players put into their client: the owner's choice, else the realm's own address, else this site's name
        var address = r.Settings.ServerAddress.Length > 0 ? r.Settings.ServerAddress
                    : realm.Address is not ("127.0.0.1" or "localhost" or "") ? realm.Address
                    : ctx.Request.Host.Host;
        return Page<HomePage>(new()
        {
            ["Frame"] = r.Frame,
            ["Model"] = new HomeModel(realm, address, r.Settings.Welcome, r.Realm.SignsInByEmail, WowNames.ClientVersion(r.Realm.Expansion)),
        });
    }

    private static async Task<IResult> PlayersAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (r.Realm is null) return r.NoServer();
        if (!r.Settings.ShowPlayers) return r.PageNotFound();
        var realm  = await r.Site.GetSummaryAsync(r.Slug, ctx.RequestAborted);
        var online = realm.Online ? await r.Site.GetOnlineAsync(r.Slug, ctx.RequestAborted) : [];
        return Page<PlayersPage>(new()
        {
            ["Frame"] = r.Frame,
            ["Model"] = new PlayersModel(realm.Online, online, await r.Site.GetTopAsync(r.Slug, ctx.RequestAborted)),
        });
    }

    private static IResult RegisterPage(Req r, string? error = null, string username = "", string email = "", int status = StatusCodes.Status200OK) =>
        Page<RegisterPage>(new()
        {
            ["Frame"] = r.Frame,
            ["Model"] = new RegisterModel(error, username, email, r.Settings.RequireEmail, r.Realm?.MaxPassword ?? 16),
        }, status);

    private static async Task<IResult> RegisterFormAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (r.Realm is null) return r.NoServer();
        return r.User is not null ? Results.Redirect("/account") : RegisterPage(r);
    }

    private static async Task<IResult> RegisterAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (r.Realm is null) return r.NoServer();
        if (await r.FormAsync() is not { } form) return r.Expired();
        if (!r.Settings.RegistrationOpen) return RegisterPage(r, status: StatusCodes.Status403Forbidden);

        string username = Field(form, "username", 32).Trim(), email = Field(form, "email", 80).Trim();
        string password = Field(form, "password", 200), again = Field(form, "password2", 200);
        IResult Again(string error) => RegisterPage(r, error, username, email, StatusCodes.Status400BadRequest);

        // The hidden field people never see: whoever fills it gets the page back as if it had worked
        if (form["website"].ToString().Length > 0) return Results.Redirect("/login");

        var bucket = $"new:{r.Address}";
        if (r.Throttle.Count(bucket, TimeSpan.FromDays(1)) >= r.Settings.AccountsPerAddress)
            return Again(r.T("Too many accounts were created from your address today. Please try again tomorrow."));
        if (password != again) return Again(r.T("The two passwords are not the same."));

        var result = await r.Site.RegisterAsync(r.Slug, username, password, email, r.Settings.RequireEmail, ctx.RequestAborted);
        if (!result.Ok) return Again(r.Frame.Message(result.Message));
        r.Throttle.Add(bucket);

        // Signed in at once, with the account that was just made
        var login = r.Realm.SignsInByEmail ? email : username;
        if (await r.Site.SignInAsync(r.Slug, login, password, ctx.RequestAborted) is { } account)
        {
            r.Session.SignIn(ctx, new SiteUser(r.Slug, account.Id, account.Name));
            return Results.Redirect("/account?new=1");
        }
        return Results.Redirect("/login");
    }

    private static IResult LoginPage(Req r, string? error = null, string login = "", int status = StatusCodes.Status200OK) =>
        Page<LoginPage>(new() { ["Frame"] = r.Frame, ["Model"] = new LoginModel(error, login) }, status);

    private static async Task<IResult> LoginFormAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (r.Realm is null) return r.NoServer();
        return r.User is not null ? Results.Redirect("/account") : LoginPage(r);
    }

    private static async Task<IResult> LoginAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (r.Realm is null) return r.NoServer();
        if (await r.FormAsync() is not { } form) return r.Expired();

        string login = Field(form, "login", 64).Trim(), password = Field(form, "password", 200);
        // Ten wrong passwords from one address, or five for one account, in a quarter of an hour: wait
        string byAddress = $"fail:{r.Address}", byAccount = $"fail:{r.Slug}:{login.ToUpperInvariant()}";
        if (r.Throttle.Count(byAddress, Quarter) >= 10 || r.Throttle.Count(byAccount, Quarter) >= 5)
            return LoginPage(r, r.T("Too many wrong passwords. Please wait a quarter of an hour and try again."), login, StatusCodes.Status429TooManyRequests);

        if (await r.Site.SignInAsync(r.Slug, login, password, ctx.RequestAborted) is not { } account)
        {
            r.Throttle.Add(byAddress);
            r.Throttle.Add(byAccount);
            return LoginPage(r, r.Realm.SignsInByEmail ? r.T("The e-mail address or the password is not right.") : r.T("The account name or the password is not right."),
                login, StatusCodes.Status401Unauthorized);
        }
        r.Throttle.Clear(byAccount);
        r.Session.SignIn(ctx, new SiteUser(r.Slug, account.Id, account.Name));
        return Results.Redirect("/account");
    }

    private static async Task<IResult> LogoutAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (await r.FormAsync() is null) return r.Expired();
        r.Session.SignOut(ctx);
        return Results.Redirect("/");
    }

    private static async Task<IResult> AccountPageAsync(Req r, string? message = null, bool error = false, int status = StatusCodes.Status200OK)
    {
        var ct = r.Ctx.RequestAborted;
        if (await r.Site.GetAccountAsync(r.Slug, r.User!.AccountId, ct) is not { } account)
        {
            // The account is gone from the game's database: the sign-in goes with it
            r.Session.SignOut(r.Ctx);
            return Results.Redirect("/login");
        }
        return Page<AccountPage>(new()
        {
            ["Frame"] = r.Frame,
            ["Model"] = new AccountModel(account, await r.Site.GetCharactersAsync(r.Slug, account.Id, ct), message, error, r.Realm!.MaxPassword),
        }, status);
    }

    private static async Task<IResult> AccountAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (r.Realm is null) return r.NoServer();
        if (r.User is null) return Results.Redirect("/login");
        return await AccountPageAsync(r, ctx.Request.Query["new"] == "1"
            ? r.T("Your account is ready. Set up your game client as the start page describes, then sign in to the game.") : null);
    }

    private static async Task<IResult> PasswordAsync(HttpContext ctx)
    {
        var r = await Req.CreateAsync(ctx);
        if (r.Realm is null) return r.NoServer();
        if (r.User is null) return Results.Redirect("/login");
        if (await r.FormAsync() is not { } form) return r.Expired();

        string current = Field(form, "current", 200), password = Field(form, "password", 200), again = Field(form, "password2", 200);
        var bucket = $"pw:{r.Slug}:{r.User.AccountId}";
        if (r.Throttle.Count(bucket, Quarter) >= 5)
            return await AccountPageAsync(r, r.T("Too many tries. Please wait a quarter of an hour."), true, StatusCodes.Status429TooManyRequests);
        if (password != again)
            return await AccountPageAsync(r, r.T("The two new passwords are not the same."), true, StatusCodes.Status400BadRequest);

        var result = await r.Site.ChangePasswordAsync(r.Slug, r.User.AccountId, current, password, ctx.RequestAborted);
        if (!result.Ok)
        {
            r.Throttle.Add(bucket);
            return await AccountPageAsync(r, r.Frame.Message(result.Message), true, StatusCodes.Status400BadRequest);
        }
        return await AccountPageAsync(r, r.T("Your password is changed. Use the new one in the game from now on."));
    }
}
