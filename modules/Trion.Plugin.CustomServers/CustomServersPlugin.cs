using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugin.CustomServers.Components;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.CustomServers;

/// <summary>
/// "Custom Servers" module: WoW servers the user set up or built themselves (Windows and Linux),
/// added by folder through <see cref="Trion.Plugins.Sdk.Orchestration.ICustomServers"/>. The host
/// finds their programs and keeps them with the installed repacks, so Server Control starts them
/// like a repack's. A Settings page under the "Server Control" heading.
/// </summary>
public sealed class CustomServersPlugin : ITrionPlugin
{
    public string Name        => "Custom Servers";
    public string Version     => typeof(CustomServersPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Add your own WoW servers (an AzerothCore, TrinityCore or CMaNGOS you built or set up yourself) on Windows and Linux, and start them in Server Control like a repack.";
    public string Author      => "Trion";
    public string Slug        => "custom-servers";

    public IReadOnlyList<string> RequiredCapabilities => [PluginCapabilities.ServerOrchestration];

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        // Next to Server Control's pages (Game servers 15, Database and web 16)
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "custom-servers", "Custom servers", Trion.Plugins.Sdk.Components.TrionIcons.CustomServers, typeof(CustomServersTab), 17, "Server Control"));
    }

    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        // No endpoints: everything goes through ICustomServers
    }
}
