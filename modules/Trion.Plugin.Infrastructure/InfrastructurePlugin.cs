using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.Infrastructure;

/// <summary>
/// "Infrastructure" module -- Settings pages (under a "MySQL" heading) for MySQL: install or
/// switch versions and configure it. nginx, PHP and the certificate moved to the Web Server
/// module (Infrastructure 1.3), so only those who host a website need that one. Windows: a
/// portable copy from cdn.mysql.com; Linux: Oracle's packages through Trion Agent.
/// </summary>
public sealed class InfrastructurePlugin : ITrionPlugin
{
    public string Slug        => "infrastructure";
    public string Name        => "Infrastructure";
    public string Version     => typeof(InfrastructurePlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "MySQL in Settings: install or switch versions and configure it. nginx and PHP are in the Web Server module.";
    public string Author      => "Trion";

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        // Two Settings pages under one "MySQL" heading (SDK 2.5); ?tab=mysql opens the first
        const string Group = "MySQL";
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "mysql-installation", "Installation", Icons.Material.Filled.Download, typeof(Components.InstallationTab), 20, Group));
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "mysql-configuration", "Configuration", Icons.Material.Filled.Tune, typeof(Components.ConfigurationTab), 21, Group));
    }
}
