using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.EventLog;

/// <summary>
/// "Event Log" module -- live view of the host's recent log entries with level
/// filtering and search. Ports Trion.Desktop's Event Log view.
/// </summary>
public sealed class EventLogPlugin : ITrionPlugin
{
    public string Name        => "Event Log";
    public string Version     => typeof(EventLogPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Live view of Trion's recent log entries, with level filter and search, and the latest warnings and errors on the Dashboard.";
    public string Author      => "Trion";
    public string Slug        => "event-log";

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        navRegistry.Register(new PluginNavItem("Event Log", "event-log", Icons.Material.Filled.ReceiptLong, Order: 70));

        // The latest warnings and errors as a card on the Dashboard, while this module is installed
        navRegistry.RegisterPanel(new PluginPanel(typeof(Components.RecentEvents), PanelPlacement.Dashboard,
            "Recent events", Icons.Material.Filled.ReportProblem, Order: 10, Href: "event-log"));
    }
}
