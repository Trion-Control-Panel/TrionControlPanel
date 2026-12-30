using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Trion.Plugins.Sdk;

namespace Trion.Core.Plugins;

/// <summary>
/// Scans the <c>plugins/</c> folder, loads each DLL, and instantiates every
/// type that implements <see cref="ITrionPlugin"/>.
///
/// Each DLL is read into memory and loaded into its own collectible
/// <see cref="AssemblyLoadContext"/>, so the file is never locked: a module can be
/// installed, updated or removed while Trion runs (<see cref="Load"/> / <see cref="Unload"/>).
/// The SDK, MudBlazor and every other host assembly come from the default context,
/// so module and host share those types.
///
/// A module that needs others (<c>ITrionPlugin.Requires</c>, SDK 2.8) is not loaded while one of them is
/// missing, blocked or failed; it is listed with the reason. <see cref="Ordered"/> has a required module
/// before the ones that need it.
///
/// When <paramref name="strictMode"/> is <c>true</c> a plugin DLL is only loaded
/// if its SHA-256 hash has been approved via <see cref="IPluginApprovalStore"/>.
/// Unapproved DLLs are skipped -- their manifests are still recorded so the
/// Plugins management page can show an Approve button.
/// </summary>
public sealed class PluginLoader
{
    private readonly string                  _folder;
    private readonly ILogger?                _logger;
    private readonly IPluginApprovalStore?   _approvalStore;
    private readonly bool                    _strictMode;
    private readonly Lock                    _gate = new();

    // Everything loaded from one DLL, by full path
    private readonly Dictionary<string, LoadedFile> _files = new(StringComparer.OrdinalIgnoreCase);

    private sealed record LoadedFile(
        PluginLoadContext?            Context,
        Assembly?                     Assembly,
        IReadOnlyList<ITrionPlugin>   Plugins,
        IReadOnlyList<PluginManifest> Manifests);

    /// <summary>Raised after a module is loaded or unloaded at runtime.</summary>
    public event Action? Changed;

    public IReadOnlyList<ITrionPlugin> Plugins => [.. Ordered.Select(o => o.Plugin)];

    /// <summary>
    /// Every loaded plugin with its DLL's path, a module before the ones that require it: the order in which the
    /// host configures them and maps their endpoints.
    /// </summary>
    public IReadOnlyList<(string Path, ITrionPlugin Plugin)> Ordered
    {
        get
        {
            lock (_gate)
            {
                var all   = Loaded();
                var order = PluginDependencies.Resolve([.. all.Select(a => a.Module)]).Order;
                // Whatever is loaded stays in the list, also a module whose required one was taken away since
                var rest  = all.Where(a => !order.Contains(a.Module.Key));
                return [.. order.Select(k => all.First(a => a.Module.Key == k)).Concat(rest).Select(a => (a.Path, a.Plugin))];
            }
        }
    }

    public IReadOnlyList<Assembly> Assemblies
    {
        get { lock (_gate) return [.. _files.Values.Where(f => f.Plugins.Count > 0 && f.Assembly is not null).Select(f => f.Assembly!)]; }
    }

    public IReadOnlyList<PluginManifest> Manifests
    {
        get { lock (_gate) return [.. _files.Values.SelectMany(f => f.Manifests)]; }
    }

    public PluginLoader(
        string                 folder,
        IPluginApprovalStore?  approvalStore = null,
        bool                   strictMode    = true,
        ILogger?               logger        = null)
    {
        _folder        = folder;
        _approvalStore = approvalStore;
        _strictMode    = strictMode;
        _logger        = logger;
    }

    /// <summary>
    /// Scans the plugins folder and loads all valid plugin assemblies.
    /// Safe to call multiple times -- existing entries are not duplicated.
    /// </summary>
    public void LoadAll()
    {
        if (!Directory.Exists(_folder))
        {
            Directory.CreateDirectory(_folder);
            _logger?.LogInformation("Created plugins folder: {Folder}", _folder);
            return;
        }

        foreach (var dll in Directory.GetFiles(_folder, "*.dll", SearchOption.TopDirectoryOnly))
        {
            var path = Path.GetFullPath(dll);
            lock (_gate)
            {
                if (_files.ContainsKey(path)) continue;
                _files[path] = LoadFile(path);
            }
        }
        lock (_gate) RefuseUnmetLocked(onlyPath: null);

        _logger?.LogInformation(
            "Plugin loading complete – {Count} plugin(s) loaded.", Plugins.Count);
    }

    /// <summary>
    /// Loads (or reloads) one DLL while Trion runs. Returns its plugins; none when it
    /// was blocked or failed, in which case its manifest carries the <c>LoadError</c>.
    /// </summary>
    public IReadOnlyList<ITrionPlugin> Load(string dllPath)
    {
        var path = Path.GetFullPath(dllPath);
        IReadOnlyList<ITrionPlugin> plugins;
        lock (_gate)
        {
            UnloadLocked(path);
            _files[path] = LoadFile(path);
            RefuseUnmetLocked(onlyPath: path);
            plugins = _files[path].Plugins;
        }
        Changed?.Invoke();
        return plugins;
    }

    /// <summary>Forgets one DLL and lets its load context be collected. False if it was not loaded.</summary>
    public bool Unload(string dllPath)
    {
        bool removed;
        lock (_gate) removed = UnloadLocked(Path.GetFullPath(dllPath));
        if (removed) Changed?.Invoke();
        return removed;
    }

    /// <summary>The plugins loaded from one DLL (empty when it is not loaded).</summary>
    public IReadOnlyList<ITrionPlugin> PluginsFrom(string dllPath)
    {
        lock (_gate)
            return _files.TryGetValue(Path.GetFullPath(dllPath), out var f) ? f.Plugins : [];
    }

    // Every loaded plugin, with what the dependency check needs of it. The key is unique per plugin.
    private List<(string Path, ITrionPlugin Plugin, PluginDependencies.Module Module)> Loaded()
    {
        var all = new List<(string, ITrionPlugin, PluginDependencies.Module)>();
        foreach (var (path, file) in _files)
            for (var i = 0; i < file.Plugins.Count; i++)
                all.Add((path, file.Plugins[i], new PluginDependencies.Module($"{path}|{i}", SlugOf(file.Plugins[i]), RequiresOf(file.Plugins[i]))));
        return all;
    }

    // A module's own code answers these, so a module that throws there counts as naming nothing
    private static string SlugOf(ITrionPlugin plugin)
    {
        try { return (plugin.Slug ?? "").Trim().ToLowerInvariant(); }
        catch { return ""; }
    }

    private static IReadOnlyList<string> RequiresOf(ITrionPlugin plugin)
    {
        try { return [.. (plugin.Requires ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim().ToLowerInvariant())]; }
        catch { return []; }
    }

    /// <summary>
    /// Takes back every plugin that needs a module which is not loaded: it stays listed, with the reason, like a
    /// module for another system. <paramref name="onlyPath"/>: only the plugins of that DLL (a module loaded while
    /// Trion runs never takes a running one down).
    /// </summary>
    private void RefuseUnmetLocked(string? onlyPath)
    {
        var all     = Loaded();
        var missing = PluginDependencies.Resolve([.. all.Select(a => a.Module)]).Missing;
        foreach (var group in all.Where(a => missing.ContainsKey(a.Module.Key)
                                          && (onlyPath is null || string.Equals(a.Path, onlyPath, StringComparison.OrdinalIgnoreCase)))
                                 .GroupBy(a => a.Path, StringComparer.OrdinalIgnoreCase).ToList())
        {
            var file      = _files[group.Key];
            var refused   = group.ToDictionary(a => a.Plugin, a => missing[a.Module.Key]);
            var manifests = file.Manifests.ToList();
            foreach (var (plugin, lacks) in refused)
            {
                // The manifest of a loaded plugin is the one without an error that carries its name
                var at = manifests.FindIndex(m => m.LoadError is null && m.Name == plugin.Name);
                if (at < 0) continue;
                var error = string.Join(" ", lacks.Select(NeedsText));
                manifests[at] = manifests[at] with { Assembly = typeof(PluginLoader).Assembly, LoadError = error, WaitingFor = lacks };
                _logger?.LogWarning("Not loading {Name}: {Reason}", plugin.Name, error);
            }

            var plugins = file.Plugins.Where(p => !refused.ContainsKey(p)).ToList();
            if (plugins.Count == 0)
            {
                if (file.Assembly is not null) Trion.Plugins.Sdk.Localization.PluginTexts.Forget(file.Assembly);
                file.Context?.Unload();   // nothing of it runs here
                _files[group.Key] = new LoadedFile(null, null, [], manifests);
            }
            else
            {
                _files[group.Key] = file with { Plugins = plugins, Manifests = manifests };
            }
        }
    }

    // "Needs the module Database Access, which is not installed." With the slug while Trion has never seen the module.
    private string NeedsText(string slug)
    {
        var known = _files.Values.SelectMany(f => f.Manifests)
                          .FirstOrDefault(m => m.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
        return known is null
            ? $"Needs the module {slug}, which is not installed."
            : $"Needs the module {known.Name}, which is not loaded.";
    }

    private bool UnloadLocked(string path)
    {
        if (!_files.Remove(path, out var file)) return false;
        // Its translations go with it, so a new version's texts are read from the new file
        if (file.Assembly is not null) Trion.Plugins.Sdk.Localization.PluginTexts.Forget(file.Assembly);
        // Memory is reclaimed once nothing (e.g. an open page) references the module any more
        file.Context?.Unload();
        _logger?.LogInformation("Plugin unloaded: {Path}", path);
        return true;
    }

    private LoadedFile LoadFile(string dllPath)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(dllPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogError(ex, "Could not read plugin: {Path}", dllPath);
            return Failed(dllPath, "", false, "Could not read the file: " + ex.Message);
        }

        var hash       = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var isApproved = _approvalStore?.IsApproved(hash) ?? true; // no store = no restriction

        // RSA-signed plugins (installed from the store) bypass the hash allowlist.
        // The signature is checked against the very bytes that get loaded.
        var rsaVerified = VerifySignature(bytes, dllPath + ".sig");

        if (_strictMode && !isApproved && !rsaVerified)
        {
            _logger?.LogWarning(
                "Plugin blocked (not approved, no valid .sig): {Path} [{Hash}]", dllPath, hash);
            return Failed(dllPath, hash, false, $"Blocked by strict mode – SHA-256: {hash}",
                "Plugin is not approved. Use the Plugins page to approve it, or install it from Modules.");
        }

        var context = new PluginLoadContext(Path.GetFileNameWithoutExtension(dllPath));
        Assembly assembly;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            assembly = context.LoadFromStream(stream);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Could not load assembly: {Path}", dllPath);
            context.Unload();
            return Failed(dllPath, hash, isApproved, ex.Message);
        }

        List<Type> pluginTypes;
        try
        {
            pluginTypes = assembly.GetTypes()
                .Where(t => t is { IsClass: true, IsAbstract: false }
                         && typeof(ITrionPlugin).IsAssignableFrom(t))
                .ToList();
        }
        catch (ReflectionTypeLoadException ex)
        {
            _logger?.LogError(ex, "Type-load error in assembly: {Path}", dllPath);
            context.Unload();
            return Failed(dllPath, hash, isApproved, "Type-load error: " + ex.LoaderExceptions.FirstOrDefault()?.Message);
        }

        var plugins   = new List<ITrionPlugin>();
        var manifests = new List<PluginManifest>();
        foreach (var type in pluginTypes)
        {
            ITrionPlugin plugin;
            try
            {
                plugin = (ITrionPlugin)Activator.CreateInstance(type)!;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Could not instantiate plugin type {Type}", type.FullName);
                continue;
            }

            // A module for other systems (ITrionPlugin.Platforms, SDK 2.6) is listed but not loaded
            if (!PluginPlatforms.Supports(plugin.Platforms))
            {
                manifests.Add(new PluginManifest
                {
                    Name         = plugin.Name,
                    Version      = plugin.Version,
                    Description  = plugin.Description,
                    Author       = plugin.Author,
                    AssemblyPath = dllPath,
                    Assembly     = typeof(PluginLoader).Assembly,
                    Hash         = hash,
                    IsApproved   = isApproved,
                    IsSigned     = rsaVerified,
                    Slug         = SlugOf(plugin),
                    Requires     = RequiresOf(plugin),
                    LoadError    = $"{PluginPlatforms.Label(plugin.Platforms)}: this module does not run on {PluginPlatforms.CurrentName}.",
                });
                _logger?.LogWarning("Not loading {Name}: it runs on {Platforms} only.", plugin.Name, string.Join(", ", plugin.Platforms));
                continue;
            }

            plugins.Add(plugin);
            manifests.Add(new PluginManifest
            {
                Name         = plugin.Name,
                Version      = plugin.Version,
                Description  = plugin.Description,
                Author       = plugin.Author,
                AssemblyPath = dllPath,
                Assembly     = assembly,
                Hash         = hash,
                IsApproved   = isApproved,
                IsSigned     = rsaVerified,
                Slug         = SlugOf(plugin),
                Requires     = RequiresOf(plugin),
            });

            _logger?.LogInformation(
                "Plugin loaded: {Name} v{Version} by {Author} [{Hash}]",
                plugin.Name, plugin.Version, plugin.Author, hash[..12] + "...");
        }

        if (plugins.Count == 0 && manifests.Count > 0)
        {
            context.Unload();   // nothing of it runs here
            return new LoadedFile(null, null, [], manifests);
        }
        return new LoadedFile(context, assembly, plugins, manifests);
    }

    private static LoadedFile Failed(string dllPath, string hash, bool isApproved, string error,
                                     string description = "Failed to load assembly.") =>
        new(null, null, [], [new PluginManifest
        {
            Name         = Path.GetFileNameWithoutExtension(dllPath),
            Version      = "unknown",
            Description  = description,
            Author       = "unknown",
            AssemblyPath = dllPath,
            Assembly     = typeof(PluginLoader).Assembly,
            Hash         = hash,
            IsApproved   = isApproved,
            LoadError    = error,
        }]);

    private static bool VerifySignature(byte[] dllBytes, string sigPath)
    {
        try
        {
            if (!File.Exists(sigPath)) return false;
            var sig = Convert.FromBase64String(File.ReadAllText(sigPath).Trim());
            return PluginVerifier.Verify(dllBytes, sig);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// One module's assemblies. Everything it references that the host already has
    /// (SDK, MudBlazor, ASP.NET Core) resolves to the host's copy, so types are shared.
    /// </summary>
    private sealed class PluginLoadContext(string name) : AssemblyLoadContext($"TrionPlugin:{name}", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) => null;   // defer to the default context
    }
}
