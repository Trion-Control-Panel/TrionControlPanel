using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.Fail2ban;

/// <summary>
/// "Fail2ban" module: bans addresses that keep failing to log in, through fail2ban on the server.
/// One click switches on jails for SSH, Trion's own sign-in (the signin.log Trion writes), the
/// website (nginx) and repeat offenders; addresses can be banned and unbanned by hand. The changes
/// run as root through Trion Agent, in a jail file of Trion's own, so jails set up by hand stay.
/// Linux only.
/// </summary>
public sealed class Fail2banPlugin : ITrionPlugin
{
    public string Name        => "Fail2ban";
    public string Version     => typeof(Fail2banPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Bans addresses that keep failing to log in: SSH, Trion's own sign-in, the website, and repeat offenders. Ban and unban by hand. Linux only.";
    public string Author      => "Trion";
    public string Slug        => "fail2ban";

    public IReadOnlyList<string> Platforms => [PluginPlatforms.Linux];

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        navRegistry.Register(new PluginNavItem("Fail2ban", "fail2ban", Icons.Material.Filled.GppGood, Order: 66));
        // Right after the module is installed: install fail2ban and switch the recommended jails on
        navRegistry.RegisterSetup(new PluginSetup("Fail2ban", typeof(Components.Fail2banSetup)));
    }
}
