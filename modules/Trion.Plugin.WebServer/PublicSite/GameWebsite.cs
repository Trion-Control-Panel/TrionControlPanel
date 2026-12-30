using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Trion.Plugins.Sdk.Game;
using Trion.Plugins.Sdk.Localization;
using Trion.Plugins.Sdk.Orchestration;
using Trion.Plugins.Sdk.Settings;
using Trion.Plugins.Sdk.Web;

namespace Trion.Plugin.WebServer.PublicSite;

/// <summary>
/// What the owner chose for the players' website (Settings, Web Server, Game website). Kept by this module
/// through <see cref="IPluginSettings"/>.
/// </summary>
public sealed record GameWebsiteOptions
{
    public bool   Enabled          { get; init; }
    /// <summary>Empty: the realm's name.</summary>
    public string Title            { get; init; } = "";
    /// <summary>A few lines on the start page. Plain text.</summary>
    public string Welcome          { get; init; } = "";
    /// <summary>What players write into realmlist.wtf. Empty: the realm's own address, else the site's host name.</summary>
    public string ServerAddress    { get; init; } = "";
    public bool   RegistrationOpen { get; init; } = true;
    public bool   RequireEmail     { get; init; }
    /// <summary>The Players page: who is online and the highest characters.</summary>
    public bool   ShowPlayers      { get; init; } = true;
    /// <summary>New accounts one address may create in 24 hours.</summary>
    public int    AccountsPerAddress { get; init; } = 3;
    /// <summary>An https link shown in the menu (Discord, a forum). Empty: none.</summary>
    public string CommunityUrl     { get; init; } = "";

    public GameWebsiteOptions Clean() => this with
    {
        Title              = Cut(Title, 60),
        Welcome            = Cut(Welcome, 2000),
        ServerAddress      = Regex.IsMatch((ServerAddress ?? "").Trim(), @"\A[A-Za-z0-9]([A-Za-z0-9\-\.]{0,251}[A-Za-z0-9])?\z")
                                 ? ServerAddress!.Trim() : "",
        AccountsPerAddress = Math.Clamp(AccountsPerAddress, 1, 100),
        CommunityUrl       = Uri.TryCreate((CommunityUrl ?? "").Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
                                 ? u.AbsoluteUri : "",
    };

    private static string Cut(string? s, int max)
    {
        s = (s ?? "").Trim();
        return s.Length <= max ? s : s[..max];
    }
}

/// <summary>
/// The players' website as this module keeps it: its options, its own sign-in and its counters. One object for
/// the endpoints and the Game website settings page (<see cref="Shared"/>, also registered as a service).
/// Everything of the host (settings storage, accounts, the web server) is asked of the request's services each
/// time, through the SDK, so nothing here depends on when the module was loaded.
/// </summary>
public sealed class GameWebsite
{
    /// <summary>Where the site's pages are mapped in Trion; nginx hands the visitors' requests to it.</summary>
    public const string Prefix = "/gamesite";

    private const string SettingsKey = "web-server.game-website";

    public static GameWebsite Shared { get; } = new();

    private GameWebsiteOptions? _options;
    private SiteSession?        _session;

    public SiteThrottle Throttle { get; } = new();

    public async Task<GameWebsiteOptions> OptionsAsync(IServiceProvider services, CancellationToken ct = default)
    {
        if (_options is { } have) return have;
        if (services.GetService<IPluginSettings>() is not { } settings) return new GameWebsiteOptions();
        return _options = (await settings.GetAsync<GameWebsiteOptions>(SettingsKey, ct) ?? new GameWebsiteOptions()).Clean();
    }

    /// <summary>
    /// Keeps the options and tells the web server: the site on under <see cref="Prefix"/>, or off (only when it
    /// is this site that is on).
    /// </summary>
    public async Task SaveAsync(IServiceProvider services, GameWebsiteOptions options, CancellationToken ct = default)
    {
        options = options.Clean();
        await services.GetRequiredService<IPluginSettings>().SetAsync(SettingsKey, options, ct);
        _options = options;
        services.GetService<IGameAccounts>()?.Reset();

        if (services.GetService<IPublicSite>() is not { } web) return;
        if (options.Enabled) await web.EnableAsync(Prefix, ct);
        else if (web.GetState().Prefix == Prefix) await web.DisableAsync(ct);
    }

    /// <summary>The site's own sign-in; its cookie is sealed with the host's data protection keys.</summary>
    public SiteSession Session(IServiceProvider services) =>
        _session ??= new SiteSession(services.GetRequiredService<IDataProtectionProvider>());

    /// <summary>The game server the site belongs to: the one that runs. Null when none is installed.</summary>
    public static async Task<string?> ServerSlugAsync(IServiceProvider services, CancellationToken ct = default) =>
        services.GetService<IServerOrchestrator>() is { } servers ? await servers.GetActiveRepackAsync(ct) : null;

    /// <summary>
    /// The visitor's language: the first one their browser asks for (Accept-Language) that Trion offers, else
    /// English. The site is for players, so Trion's own language (the admin's) does not count here.
    /// </summary>
    public static string Language(HttpContext ctx)
    {
        var supported = ctx.RequestServices.GetService<ITrionLanguage>()?.Supported ?? ["en"];
        var header    = ctx.Request.Headers.AcceptLanguage.ToString();
        if (header.Length > 400) header = header[..400];
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // "de-AT;q=0.8": the language is what stands before the region and the weight
            var tag = part.Split(';')[0].Split('-')[0].Trim();
            if (supported.FirstOrDefault(s => string.Equals(s, tag, StringComparison.OrdinalIgnoreCase)) is { } match) return match;
        }
        return "en";
    }
}
