using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.Dashboard;

/// <summary>
/// "Dashboard" module -- Trion Control Panel's start page: host CPU/RAM, the bundled database
/// and web server, and the game servers of installed repacks, at a glance.
/// Trion Control Panel opens /dashboard on "/" whenever this module is installed.
/// </summary>
public sealed class DashboardPlugin : ITrionPlugin
{
    public string Name        => "Dashboard";
    public string Version     => typeof(DashboardPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Start page: machine info, live CPU, RAM, disk and network charts, disk space, services, and game servers with their CPU and RAM and start/stop buttons.";
    public string Author      => "Trion";
    public string Slug        => "dashboard";

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        navRegistry.Register(new PluginNavItem("Dashboard", "dashboard", Icons.Material.Filled.Dashboard, Order: 0));
    }
}
