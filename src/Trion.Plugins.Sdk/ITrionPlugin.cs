using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Trion.Plugins.Sdk;

/// <summary>
/// Entry point for a Trion plugin. Compile your plugin as a .NET class library
/// referencing only the <c>Trion.Plugins.Sdk</c> package, drop the built DLL
/// into the <c>plugins/</c> folder next to the Trion.Web binary (or install it
/// through the in-app Plugin Store) and restart -- Trion discovers all types
/// implementing this interface automatically.
/// </summary>
public interface ITrionPlugin
{
    /// <summary>Unique human-readable name shown in the Plugins page (e.g. "WoW Stats Dashboard").</summary>
    string Name { get; }

    /// <summary>Semantic version string (e.g. "1.0.0").</summary>
    string Version { get; }

    /// <summary>Short description shown on the Plugins management page.</summary>
    string Description { get; }

    /// <summary>Author name or organisation.</summary>
    string Author { get; }

    /// <summary>
    /// Called during application startup before the DI container is built.
    /// Register scoped/singleton/transient services here and add sidebar nav items
    /// via <paramref name="navRegistry"/>.
    /// </summary>
    void ConfigureServices(
        IServiceCollection services,
        IConfiguration     configuration,
        IPluginNavRegistry navRegistry);

    /// <summary>
    /// Called after <see cref="Microsoft.AspNetCore.Builder.WebApplication"/> is built
    /// to map Minimal API endpoints. Override only when your plugin exposes HTTP
    /// routes; default is a no-op.
    /// </summary>
    void MapEndpoints(IEndpointRouteBuilder app) { }

    /// <summary>
    /// Host capabilities (see <see cref="PluginCapabilities"/>) this plugin needs.
    /// The host only starts background work gated behind a capability when at
    /// least one loaded plugin declares it -- e.g. the DDNS polling worker never
    /// starts unless a loaded plugin declares <see cref="PluginCapabilities.Ddns"/>.
    /// Default is empty; declare only what your plugin actually uses.
    /// </summary>
    IReadOnlyList<string> RequiredCapabilities => [];

    /// <summary>
    /// The systems this module runs on (<see cref="PluginPlatforms.Linux"/>,
    /// <see cref="PluginPlatforms.Windows"/>); empty, the default, means every system. Trion does
    /// not load it anywhere else and the store shows it as e.g. "Linux only". Keep it the same as
    /// "platforms" in module.json, which the store reads. SDK 2.6.
    /// </summary>
    IReadOnlyList<string> Platforms => [];

    /// <summary>
    /// The modules this one needs, by their store slug (<c>["database-access"]</c>). Trion installs them with it,
    /// loads them first, and does not load this module while one is missing or blocked. What a module offers to
    /// others is an interface of the SDK that it registers in <see cref="ConfigureServices"/>; the others ask for
    /// that interface and never reference the module itself. Keep it the same as "requires" in module.json,
    /// which the store reads. SDK 2.8.
    /// </summary>
    IReadOnlyList<string> Requires => [];

    /// <summary>The module's store slug (module.json "slug"), so other modules can name it in <see cref="Requires"/>. SDK 2.8.</summary>
    string Slug => "";
}
