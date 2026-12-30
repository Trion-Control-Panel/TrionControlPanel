using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.Firewall;

/// <summary>
/// "Firewall" module -- the server's firewall in one page: firewalld or ufw, whichever the
/// system uses; with neither, the page offers both (firewalld recommended). See what is open and what listens, open and close
/// ports (from anywhere or one address or network), and switch the firewall on or off. The
/// changes run as root through Trion Agent; SSH and Trion's own port are opened before the
/// firewall goes on, and closing them asks twice. Linux only.
/// </summary>
public sealed class FirewallPlugin : ITrionPlugin
{
    public string Name        => "Firewall";
    public string Version     => typeof(FirewallPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "The server's firewall (firewalld or ufw): see what is open, open and close ports, and switch it on or off. Linux only.";
    public string Author      => "Trion";
    public string Slug        => "firewall";

    public IReadOnlyList<string> Platforms => [PluginPlatforms.Linux];

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        navRegistry.Register(new PluginNavItem("Firewall", "firewall", Icons.Material.Filled.Shield, Order: 65));
        // Right after the module is installed: which firewall the server has, or the pick
        navRegistry.RegisterSetup(new PluginSetup("Firewall", typeof(Components.FirewallSetup)));
    }
}
