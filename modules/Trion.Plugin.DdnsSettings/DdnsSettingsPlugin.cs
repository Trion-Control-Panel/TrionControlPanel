using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.DdnsSettings;

/// <summary>
/// "DDNS Settings" module -- trigger and view Dynamic DNS updates. Declares
/// PluginCapabilities.Ddns so the host only runs the DDNS polling worker
/// when this plugin is actually installed.
/// </summary>
public sealed class DdnsSettingsPlugin : ITrionPlugin
{
    public string Name        => "DDNS Settings";
    public string Version     => typeof(DdnsSettingsPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Keeps a host name on this machine's public address: 28 Dynamic DNS services (DuckDNS, No-IP, Cloudflare, Dynu, FreeDNS, Namecheap, Porkbun, Hetzner, deSEC, ...) and any dyndns2 service.";
    public string Author      => "Trion";
    public string Slug        => "ddns-settings";

    public IReadOnlyList<string> RequiredCapabilities => [PluginCapabilities.Ddns];

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        navRegistry.Register(new PluginNavItem(
            Label: "DDNS Settings",
            Href:  "ddns-settings",
            Icon:  Icons.Material.Filled.Language,
            Order: 30));
    }

    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        // No extra HTTP endpoints -- this module talks to the host purely
        // through IDdnsUpdater.
    }
}
