using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using Trion.Core.Logging;
using Trion.Core.Plugins;
using Trion.Plugins.Sdk;

namespace Trion.Web.Services;

/// <summary>
/// Turns modules on and off while Trion Control Panel runs (no restart): loads the DLL, records its
/// side-panel items, maps its endpoints and starts the background work its capabilities
/// need. Pages appear because <c>Routes.razor</c> re-reads <see cref="PluginLoader.Assemblies"/>
/// whenever the loader changes.
///
/// A module that registers its own services in <c>ConfigureServices</c> cannot be added to
/// the running container; it is unloaded again and loads at the next restart.
/// </summary>
public sealed class ModuleRuntime : IPluginActivator
{
    private readonly PluginLoader             _loader;
    private readonly PluginNavRegistry        _nav;
    private readonly PluginEndpointSource     _endpoints;
    private readonly IConfiguration           _configuration;
    private readonly ModuleCapabilityHost     _capabilities;
    private readonly ILogger                  _log;

    // Modules that could not be added while Trion runs (they register services): they load at the next start
    private readonly HashSet<string>          _atNextStart = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock                     _gate = new();

    public ModuleRuntime(
        PluginLoader         loader,
        PluginNavRegistry    nav,
        PluginEndpointSource endpoints,
        IConfiguration       configuration,
        ModuleCapabilityHost capabilities,
        TrionLogger          trionLogger)
    {
        _loader        = loader;
        _nav           = nav;
        _endpoints     = endpoints;
        _configuration = configuration;
        _capabilities  = capabilities;
        _log           = trionLogger.CreateLogger(nameof(ModuleRuntime));
    }

    public string? Activate(string dllPath)
    {
        var plugins = _loader.Load(dllPath);
        if (plugins.Count == 0)
        {
            var manifest = _loader.Manifests.FirstOrDefault(m => SamePath(m.AssemblyPath, dllPath));
            // It needs a module that is installed but only loads at the next start: then so does this one
            bool waits;
            lock (_gate) waits = manifest is { WaitingFor.Count: > 0 } && manifest.WaitingFor.All(_atNextStart.Contains);
            if (waits)
            {
                Deactivate(dllPath);
                return "It needs a module that loads at the next start.";
            }
            return manifest?.LoadError ?? "The file contains no Trion module.";
        }

        foreach (var plugin in plugins)
        {
            var services = new ServiceCollection();
            try
            {
                plugin.ConfigureServices(services, _configuration, _nav.For(dllPath, plugin.GetType().Assembly));
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Module {Name} failed in ConfigureServices.", plugin.Name);
                Deactivate(dllPath);
                return $"The module failed to start: {ex.Message}";
            }

            if (services.Count > 0)
            {
                // Its services can only be added to the container at startup
                if (!string.IsNullOrWhiteSpace(plugin.Slug))
                    lock (_gate) _atNextStart.Add(plugin.Slug.Trim());
                Deactivate(dllPath);
                return "It registers its own services, which only load at startup.";
            }

            _capabilities.Ensure(plugin.RequiredCapabilities);
            _endpoints.Map(dllPath, plugin);
        }

        _log.LogInformation("Module activated without restart: {Path}", dllPath);

        // Modules that were waiting for this one (ITrionPlugin.Requires) can load now
        var slugs = plugins.Select(p => p.Slug).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        foreach (var waiting in _loader.Manifests
                     .Where(m => m.WaitingFor.Any(w => slugs.Contains(w, StringComparer.OrdinalIgnoreCase)) && !SamePath(m.AssemblyPath, dllPath))
                     .Select(m => m.AssemblyPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            Activate(waiting);
        return null;
    }

    public void Deactivate(string dllPath)
    {
        _nav.RemoveOwner(dllPath);
        _endpoints.Remove(dllPath);
        _loader.Unload(dllPath);
    }

    /// <summary>Loads it again, e.g. after its approval changed.</summary>
    public string? Reload(string dllPath)
    {
        Deactivate(dllPath);
        return Activate(dllPath);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The endpoints modules map in <see cref="ITrionPlugin.MapEndpoints"/>, kept per module so
/// they can be added and removed while the app runs (routing watches the change token).
/// </summary>
public sealed class PluginEndpointSource : EndpointDataSource
{
    private readonly Dictionary<string, List<EndpointDataSource>> _byOwner = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private CancellationTokenSource _changed = new();
    private IServiceProvider? _services;

    /// <summary>Called once the app is built (endpoint builders need its services).</summary>
    public void Attach(IServiceProvider services) => _services = services;

    public void Map(string owner, ITrionPlugin plugin)
    {
        if (_services is null) throw new InvalidOperationException("PluginEndpointSource is not attached yet.");
        var builder = new Builder(_services);
        plugin.MapEndpoints(builder);
        if (builder.DataSources.Count == 0) return;

        lock (_gate)
        {
            if (!_byOwner.TryGetValue(owner, out var list)) _byOwner[owner] = list = [];
            list.AddRange(builder.DataSources);
        }
        SignalChanged();
    }

    public void Remove(string owner)
    {
        bool removed;
        lock (_gate) removed = _byOwner.Remove(owner);
        if (removed) SignalChanged();
    }

    public override IReadOnlyList<Endpoint> Endpoints
    {
        get { lock (_gate) return [.. _byOwner.Values.SelectMany(l => l).SelectMany(d => d.Endpoints)]; }
    }

    public override IChangeToken GetChangeToken() => new CancellationChangeToken(_changed.Token);

    private void SignalChanged()
    {
        var old = Interlocked.Exchange(ref _changed, new CancellationTokenSource());
        old.Cancel();
        old.Dispose();
    }

    private sealed class Builder(IServiceProvider services) : IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider { get; } = services;
        public ICollection<EndpointDataSource> DataSources { get; } = new List<EndpointDataSource>();
        public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(ServiceProvider);
    }
}

/// <summary>
/// Background work behind <see cref="PluginCapabilities"/>: started at startup when a loaded
/// module declares it, or later by <see cref="Ensure"/> when a module that needs it is
/// installed. Once started it runs until Trion Control Panel stops.
/// </summary>
public sealed class ModuleCapabilityHost : IHostedService
{
    private readonly IServiceProvider                         _services;
    private readonly IReadOnlyDictionary<string, Type>        _workers;
    private readonly HashSet<string>                          _started = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IHostedService>                     _startedHere = [];
    private readonly Lock                                     _gate = new();

    /// <param name="workers">Capability → singleton hosted service that provides it.</param>
    public ModuleCapabilityHost(IServiceProvider services, IReadOnlyDictionary<string, Type> workers)
    {
        _services = services;
        _workers  = workers;
    }

    public Task StartAsync(CancellationToken ct)
    {
        var declared = _services.GetRequiredService<PluginLoader>().Plugins.SelectMany(p => p.RequiredCapabilities);
        Ensure(declared);
        return Task.CompletedTask;
    }

    public void Ensure(IEnumerable<string> capabilities)
    {
        foreach (var cap in capabilities)
        {
            IHostedService worker;
            lock (_gate)
            {
                if (!_workers.TryGetValue(cap, out var type) || !_started.Add(cap)) continue;
                worker = (IHostedService)_services.GetRequiredService(type);
                _startedHere.Add(worker);
            }
            _ = worker.StartAsync(CancellationToken.None);
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        List<IHostedService> workers;
        lock (_gate) workers = [.. _startedHere];
        foreach (var w in workers)
        {
            try { await w.StopAsync(ct); }
            catch (OperationCanceledException) { }
        }
    }
}
