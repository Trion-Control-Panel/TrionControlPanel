using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using Trion.Plugins.Sdk;

namespace Trion.Plugin.DatabaseEditor;

/// <summary>
/// "Database Editor" module -- emulator realmlist editing and account management
/// (create, GM level, password) on the auth database. Ports Trion.Desktop's
/// Database Editor view; all SQL and SRP6 hashing run in the host via IEmulatorDatabase.
/// </summary>
public sealed class DatabaseEditorPlugin : ITrionPlugin
{
    public string Name        => "Database Editor";
    public string Version     => typeof(DatabaseEditorPlugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
    public string Description => "Realms, game accounts, GM levels and passwords, bans, tickets and the players online of your game servers.";
    public string Author      => "Trion";
    public string Slug        => "database-editor";

    // The game servers' auth databases and their emulators come from Database Access (IGameAccounts)
    public IReadOnlyList<string> Requires => ["database-access"];

    public void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry)
    {
        navRegistry.Register(new PluginNavItem("Database Editor", "database-editor", Trion.Plugins.Sdk.Components.TrionIcons.DatabaseEditor, Order: 30));
    }
}
