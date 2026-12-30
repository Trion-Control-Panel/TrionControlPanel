using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugin.ServerControl.Components;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.ServerControl;

/// <summary>
/// "Server Control" module -- start, stop and restart emulator profiles and watch their
/// live state. Like Trion Desktop it lives in a bar along the bottom of the window
/// (<see cref="ServerBar"/>), not in the side panel; the details (PIDs, restarts, Start all) are
/// Settings pages under "Server Control": Game servers, Database and web, and Server configuration (the servers'
/// .conf files, through IServerConfigs). Declares PluginCapabilities.ServerOrchestration so the host
/// only runs the orchestrator's background health-check / auto-restart loop
/// when this plugin (or another one needing it) is actually installed.
/// </summary>
public sealed class ServerControlPlugin : ITrionPlugin
{
    public string Slug        => "server-control";
    public string Name        => "Server Control";
    public string Version     => typeof(ServerControlPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Start, stop, restart and monitor the world and auth servers of installed repacks.";
    public string Author      => "Trion";

    public IReadOnlyList<string> RequiredCapabilities => [PluginCapabilities.ServerOrchestration];

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        navRegistry.RegisterFooterPanel(new PluginFooterPanel(typeof(ServerBar)));

        // Settings pages under one "Server Control" heading; ?tab=server-control opens the first
        const string Group = "Server Control";
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "server-control", "Game servers", Icons.Material.Filled.Dns, typeof(GameServersTab), 15, Group));
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "server-control-services", "Database and web", Icons.Material.Filled.Storage, typeof(ServicesTab), 16, Group));
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "server-control-configs", "Configuration", Icons.Material.Filled.Tune, typeof(ConfigsTab), 17, Group));

        // How many world and auth servers run, as a card on the Dashboard (read only: start and stop are here)
        navRegistry.RegisterPanel(new PluginPanel(typeof(GameServersCard), PanelPlacement.Dashboard,
            "Game servers", Icons.Material.Filled.Dns, Order: 5, Href: "settings?tab=server-control"));
    }

    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        // No extra HTTP endpoints -- this module talks to the host purely
        // through IServerOrchestrator.
    }
}
