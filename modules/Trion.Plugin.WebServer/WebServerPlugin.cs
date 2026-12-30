using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugin.WebServer.PublicSite;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.WebServer;

/// <summary>
/// "Web Server" module -- Settings pages for nginx and PHP: install or switch versions,
/// configure them, and manage the web server's TLS certificate (self-signed, uploaded or
/// Let's Encrypt). Split off the Infrastructure module (now MySQL only), so only those who
/// host a website add it. Windows: portable copies from the official sites; Linux: the
/// system packages through Trion Agent.
/// <para>
/// It also carries the players' website (<c>PublicSite/</c>): start page, Players, Create account, Sign in and
/// the account, shown through nginx (<c>IPublicSite</c>). The accounts come from the Database Access module
/// (<c>IGameAccounts</c>), which is why this module requires it.
/// </para>
/// </summary>
public sealed class WebServerPlugin : ITrionPlugin
{
    // Name, Description and the titles below stay English here: the host looks them up in Localization/*.json
    public string Name        => "Web Server";
    public string Slug        => "web-server";
    public string Version     => typeof(WebServerPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "nginx and PHP in Settings: install or switch versions, configure them, set up the HTTPS certificate, and show a website where your players create their game accounts.";
    public string Author      => "Trion";

    /// <summary>The players' website creates and reads game accounts through the Database Access module.</summary>
    public IReadOnlyList<string> Requires => ["database-access"];

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        // The players' website's options, sign-in and counters; the same object the endpoints use
        services.AddSingleton(GameWebsite.Shared);

        // Five Settings pages under one "Web Server" heading; ?tab=web-server opens the first
        const string Group = "Web Server";
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "web-server-installation", "Installation", Icons.Material.Filled.Download, typeof(Components.InstallationTab), 25, Group));
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "web-server-nginx", "nginx", Icons.Material.Filled.Tune, typeof(Components.NginxTab), 26, Group));
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "web-server-php", "PHP", Icons.Material.Filled.Code, typeof(Components.PhpTab), 27, Group));
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "web-server-certificates", "Certificates", Icons.Material.Filled.VerifiedUser, typeof(Components.CertificatesTab), 28, Group));
        // The site for the players of the game server that runs here, served by this module through nginx
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "web-server-game-website", "Game website", Icons.Material.Filled.Public, typeof(Components.GameWebsiteTab), 29, Group));
    }

    /// <summary>The players' website, under <see cref="GameWebsite.Prefix"/>.</summary>
    public void MapEndpoints(IEndpointRouteBuilder app) => GameSiteEndpoints.Map(app);
}
