using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Trion.Plugin.DatabaseAccess.Components;
using Trion.Plugin.DatabaseAccess.Services;
using Trion.Plugins.Sdk;
using Trion.Plugins.Sdk.Components;
using Trion.Plugins.Sdk.Game;

namespace Trion.Plugin.DatabaseAccess;

/// <summary>
/// "Database Access" module: everything about the game servers' databases. It finds a server's databases and
/// login, knows the password formats of the cores, creates accounts, checks and changes passwords and reads
/// characters, and offers that to other modules as <see cref="IGameAccounts"/>. They name "database-access" in
/// <see cref="ITrionPlugin.Requires"/> and ask for the interface; none of them references this module.
/// </summary>
public sealed class DatabaseAccessPlugin : ITrionPlugin
{
    public string Name        => "Database Access";
    public string Version     => typeof(DatabaseAccessPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Finds the databases of your game servers and lets other modules create accounts, check and change passwords and read characters, in the format each core uses.";
    public string Author      => "Trion";

    public string                Slug     => "database-access";
    public IReadOnlyList<string> Requires => [];

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        // One for the whole host: it keeps what it found about each server for a short while.
        // IGameServers (which servers there are, Trion's MySQL login) is the host's.
        // The same object answers for accounts and for bans, tickets and who is online (SDK 2.14)
        services.AddSingleton<GameAccountsService>();
        services.AddSingleton<IGameAccounts>(sp => sp.GetRequiredService<GameAccountsService>());
        services.AddSingleton<IGameModeration>(sp => sp.GetRequiredService<GameAccountsService>());

        // Next to Server Control's pages (Game servers 15, Database and web 16, Custom servers 17)
        navRegistry.RegisterSettingsTab(new PluginSettingsTab(
            "database-access", "Database access", TrionIcons.Database, typeof(DatabaseAccessTab), 18, "Server Control"));
    }
}
