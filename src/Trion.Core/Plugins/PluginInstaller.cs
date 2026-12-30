using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Plugins.Sdk;

namespace Trion.Core.Plugins;

/// <summary>Where a store module stands on this machine.</summary>
public enum ModuleInstallState
{
    NotInstalled,
    Installed,
    /// <summary>Downloaded, waiting for a restart to replace or add the DLL.</summary>
    PendingInstall,
    /// <summary>Removed, waiting for a restart to delete the loaded DLL.</summary>
    PendingRemoval,
}

/// <summary>What the store installed for one slug. Persisted in <c>plugins/installed-modules.json</c>.</summary>
/// <param name="Channel">"stable" or "beta": which release of the module this is (null before channels existed = stable).</param>
/// <param name="Requires">The slugs of the modules it needs (SDK 2.8); null = none. They cannot be removed while it is installed.</param>
public sealed record InstalledModule(
    string         Slug,
    string         Version,
    string         FileName,
    string         Sha256,
    DateTimeOffset InstalledAt,
    string?        Channel = null,
    List<string>?  Requires = null);

public sealed record ModuleStatus(ModuleInstallState State, string? InstalledVersion, string? InstalledChannel = null);

/// <summary>
/// Installs Modules (store plugins) into the plugins folder.
///
/// With an <see cref="Activator"/> (Trion.Web) modules are installed, updated and removed
/// while Trion runs: the loader keeps DLLs in memory, so files are swapped directly and
/// the module is reloaded. Without one, or when a file cannot be written, the change is
/// staged in <c>plugins/.pending/</c> and applied by <see cref="ApplyPendingChanges"/> at
/// the next start, before <see cref="PluginLoader.LoadAll"/>.
/// </summary>
public sealed class PluginInstaller
{
    private const string ReceiptsFile = "installed-modules.json";
    private const string PendingDir   = ".pending";
    private const string RemoveSuffix = ".remove";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly string                 _pluginsFolder;
    private readonly PhoenixIdentityService  _phoenixIdentity;
    private readonly Func<string, bool>      _isLoaded;
    private readonly Func<string, bool>      _wasScanned;
    private readonly ILogger?                _logger;
    private readonly HttpClient              _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly Lock                    _gate = new();

    /// <summary>"stable" or "beta" (Trion.Web: Settings -> Updates). Null = stable.</summary>
    public Func<CancellationToken, Task<string>>? ChannelProvider { get; init; }

    /// <param name="isLoaded">True when the DLL at the given full path is loaded in this process.</param>
    /// <param name="wasScanned">
    /// True when the loader currently knows the DLL at the given full path (loaded or failed).
    /// A DLL it does not know is installed but waits for a restart.
    /// </param>
    public PluginInstaller(
        string                 pluginsFolder,
        PhoenixIdentityService phoenixIdentity,
        Func<string, bool>?    isLoaded   = null,
        ILogger?               logger     = null,
        Func<string, bool>?    wasScanned = null)
    {
        _pluginsFolder   = pluginsFolder;
        _phoenixIdentity = phoenixIdentity;
        _isLoaded        = isLoaded   ?? (_ => false);
        _wasScanned      = wasScanned ?? (_ => true);
        _logger          = logger;
    }

    /// <param name="Live">True when the module was loaded right away (no restart needed).</param>
    public sealed record InstallResult(bool Success, string? Error = null, string? InstalledPath = null, bool Live = false);

    /// <summary>
    /// Set by the host to install and remove modules while Trion runs. Without it,
    /// changes to a loaded DLL are staged until the next start.
    /// </summary>
    public IPluginActivator? Activator { get; set; }

    /// <summary>
    /// Set by the host: the modules the loader knows that require the given slug (their
    /// <c>ITrionPlugin.Requires</c>), with their own slug and name. Covers modules whose receipt was written
    /// before receipts named what they need, and gives the names.
    /// </summary>
    public Func<string, IReadOnlyList<(string Slug, string Name)>>? RequiredBy { get; init; }

    /// <summary>The Trion.Plugins.Sdk version this host was built against.</summary>
    public static Version HostSdkVersion { get; } =
        typeof(ITrionPlugin).Assembly.GetName().Version ?? new Version(0, 0);

    /// <summary>True when a module needing <paramref name="minSdk"/> can be loaded by this host.</summary>
    public static bool IsSdkCompatible(string? minSdk) =>
        string.IsNullOrWhiteSpace(minSdk)
        || !Version.TryParse(minSdk, out var required)
        || Normalize(required) <= Normalize(HostSdkVersion);

    /// <summary>True when <paramref name="catalogVersion"/> is newer than <paramref name="installedVersion"/>.</summary>
    public static bool IsNewer(string catalogVersion, string? installedVersion)
    {
        if (string.IsNullOrWhiteSpace(installedVersion)) return false;
        if (Version.TryParse(catalogVersion, out var c) && Version.TryParse(installedVersion, out var i))
            return Normalize(c) > Normalize(i);
        return !string.Equals(catalogVersion, installedVersion, StringComparison.OrdinalIgnoreCase);
    }

    // 2.1 and 2.1.0.0 must compare equal; Version treats missing parts as -1.
    private static Version Normalize(Version v) =>
        new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>
    /// Asks Phoenix for the module (GET /api/v1/modules/{slug}/download: its release, SHA-256, signature and a
    /// short-lived link to storage), downloads it from there, verifies both, and writes (or stages) the DLL.
    /// The modules it needs ("requires" in Phoenix's answer) that are not installed yet are installed first, the
    /// same way.
    /// </summary>
    public Task<InstallResult> InstallAsync(string slug, CancellationToken ct = default) =>
        InstallAsync(slug, new HashSet<string>(StringComparer.OrdinalIgnoreCase), ct);

    /// <summary>A slug as Phoenix writes them: nothing else is asked of the store.</summary>
    public static bool IsSlug(string? slug) =>
        slug is { Length: > 0 and <= 64 } && slug.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    /// <summary>
    /// The modules that keep <paramref name="slug"/> from being removed: installed ones that need it (by slug),
    /// and loaded ones that say so themselves (by name). Empty when it can go.
    /// </summary>
    public IReadOnlyList<string> Dependents(string slug)
    {
        var installed = InstalledSlugs();
        var loaded    = RequiredBy?.Invoke(slug) ?? [];
        var fromReceipts = ReadReceipts()
            .Where(r => !r.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase)
                     && installed.Contains(r.Slug.ToLowerInvariant())
                     && (r.Requires?.Any(q => q.Equals(slug, StringComparison.OrdinalIgnoreCase)) ?? false)
                     && !loaded.Any(l => l.Slug.Equals(r.Slug, StringComparison.OrdinalIgnoreCase)))
            .Select(r => r.Slug);
        return [.. loaded.Select(l => l.Name).Concat(fromReceipts).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    // chain: the modules being installed because of one another, so two that name each other end
    private async Task<InstallResult> InstallAsync(string slug, HashSet<string> chain, CancellationToken ct)
    {
        chain.Add(slug);
        // On the beta channel Phoenix hands out a module's beta release while it is newer than stable
        var channel = ChannelProvider is null ? "stable" : await ChannelProvider(ct);
        var url = ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.ModuleDownload(slug)) +
                  (channel == "beta" ? "?channel=beta" : "");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        await _phoenixIdentity.AddKeyAsync(req, ct);
        if (!req.Headers.Contains("X-API-Key"))
            return new InstallResult(false,
                "No Phoenix API key found. Log in to your Phoenix account in Settings.");

        ModuleDownload? release;
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
                return new InstallResult(false, "Your account tier does not have access to this plugin.");
            if (resp.StatusCode == System.Net.HttpStatusCode.PaymentRequired)
                return new InstallResult(false, "Not enough Phoenix points left today. They refill tomorrow.");
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new InstallResult(false, $"The module store has no module \"{slug}\".");
            if (!resp.IsSuccessStatusCode)
                return new InstallResult(false, $"Download failed ({(int)resp.StatusCode}).");
            release = await resp.Content.ReadFromJsonAsync<ModuleDownload>(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new InstallResult(false, $"Network error: {ex.Message}");
        }

        if (release is null || string.IsNullOrEmpty(release.Url))
            return new InstallResult(false, "Invalid response from the module store.");
        var sigBase64 = release.Signature;
        if (string.IsNullOrEmpty(sigBase64))
            return new InstallResult(false, "Server did not return a plugin signature. Refusing to install.");

        var version        = release.Version ?? "";
        var releaseChannel = release.Channel == "beta" ? "beta" : "stable";

        // A module for other systems (module.json "platforms", SDK 2.6) is not installed here
        var platforms = release.Platforms?.ToArray() ?? [];
        if (!PluginPlatforms.Supports(platforms))
            return new InstallResult(false,
                $"{PluginPlatforms.Label(platforms)}: this module does not run on {PluginPlatforms.CurrentName}.");

        // The modules it needs come first (each on the channel rules of any install). One that is installed
        // already stays as it is; one that is being installed further up (two that need each other) is skipped.
        var requires = (release.Requires ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim().ToLowerInvariant())
            .Where(r => !r.Equals(slug, StringComparison.OrdinalIgnoreCase))
            .Distinct().ToList();
        foreach (var required in requires)
        {
            if (!IsSlug(required))
                return new InstallResult(false, "The module store named a module this one needs in a form Trion does not accept.");
            if (chain.Contains(required) || InstalledSlugs().Contains(required)) continue;
            var needed = await InstallAsync(required, chain, ct);
            if (!needed.Success)
                return new InstallResult(false, $"It needs the module {required}, which could not be installed: {needed.Error}");
        }

        // The link is signed and goes straight to storage: no Phoenix key on it
        byte[] dllBytes;
        try
        {
            dllBytes = await _http.GetByteArrayAsync(release.Url, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new InstallResult(false, $"Download failed: {ex.Message}");
        }

        if (!string.IsNullOrEmpty(release.Sha256) &&
            !Convert.ToHexString(SHA256.HashData(dllBytes)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            return new InstallResult(false, "The downloaded module is damaged (its SHA-256 does not match). Try again.");

        byte[] sigBytes;
        try   { sigBytes = Convert.FromBase64String(sigBase64); }
        catch { return new InstallResult(false, "Invalid signature format in server response."); }

        if (!PluginVerifier.Verify(dllBytes, sigBytes))
        {
            _logger?.LogWarning("RSA signature verification FAILED for plugin {Slug}", slug);
            return new InstallResult(false,
                "Plugin signature verification failed. The file may have been tampered with.");
        }

        // Sanitise -- only allow basename
        var filename = Path.GetFileName(release.Filename ?? "");
        if (!filename.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            filename = slug + ".dll";

        lock (_gate)
        {
            Directory.CreateDirectory(_pluginsFolder);

            var dllPath  = Path.Combine(_pluginsFolder, filename);
            var fullPath = Path.GetFullPath(dllPath);
            bool staged;
            if (Activator is { } activator)
            {
                // Modules are loaded from memory, so nothing locks the file: swap it now
                activator.Deactivate(fullPath);
                staged = !TryWrite(dllPath, dllBytes, sigBase64);
                if (staged) activator.Activate(fullPath);   // keep the old version running until restart
            }
            else
            {
                staged = _isLoaded(fullPath) || !TryWrite(dllPath, dllBytes, sigBase64);
            }
            var pending = Path.Combine(_pluginsFolder, PendingDir);

            // A cancelled removal, or an older staged copy, must not win at the next start
            DeleteIfExists(Path.Combine(pending, filename + RemoveSuffix));
            if (!staged)
            {
                DeleteIfExists(Path.Combine(pending, filename));
                DeleteIfExists(Path.Combine(pending, filename + ".sig"));
            }
            else
            {
                Directory.CreateDirectory(pending);
                File.WriteAllBytes(Path.Combine(pending, filename), dllBytes);
                File.WriteAllText(Path.Combine(pending, filename + ".sig"), sigBase64);
                _logger?.LogInformation("Plugin {Slug} is loaded; update staged until restart.", slug);
            }

            UpdateReceipts(list =>
            {
                list.RemoveAll(r => r.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
                list.Add(new InstalledModule(slug, version, filename,
                    Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant(),
                    DateTimeOffset.UtcNow, releaseChannel, requires.Count > 0 ? requires : null));
            });

            _logger?.LogInformation("Plugin {Slug} v{Version} installed to {Path}", slug, version, dllPath);

            string? restartReason = "staged";
            if (!staged && Activator is not null)
            {
                restartReason = Activator.Activate(fullPath);
                if (restartReason is not null)
                    _logger?.LogInformation("Plugin {Slug} needs a restart: {Reason}", slug, restartReason);
            }
            return new InstallResult(true, InstalledPath: dllPath, Live: restartReason is null);
        }
    }

    /// <summary>Removes the DLL and .sig file for a plugin slug, or stages the removal if it is loaded.</summary>
    public void Uninstall(string slug)
    {
        // A DLL's file name instead of its slug still means the module that file belongs to
        slug = SlugOfFile(slug + ".dll") ?? slug;
        if (CoreModules.Contains(slug))
            throw new InvalidOperationException("This module is part of Trion Control Panel and cannot be removed.");
        // A module others need stays while they are installed
        if (Dependents(slug) is { Count: > 0 } dependents)
            throw new InvalidOperationException(dependents.Count == 1
                ? $"The module {dependents[0]} needs this module. Remove {dependents[0]} first."
                : $"These modules need this module: {string.Join(", ", dependents)}. Remove them first.");
        lock (_gate)
        {
            var fileName = FindReceipt(slug)?.FileName ?? FindLegacyFile(slug);

            if (fileName is not null)
            {
                var pending = Path.Combine(_pluginsFolder, PendingDir);
                // Drop any staged update for it
                DeleteIfExists(Path.Combine(pending, fileName));
                DeleteIfExists(Path.Combine(pending, fileName + ".sig"));

                var dllPath = Path.Combine(_pluginsFolder, fileName);
                Activator?.Deactivate(Path.GetFullPath(dllPath));
                if (File.Exists(dllPath))
                {
                    if ((Activator is null && _isLoaded(Path.GetFullPath(dllPath))) || !TryDelete(dllPath))
                    {
                        Directory.CreateDirectory(pending);
                        File.WriteAllText(Path.Combine(pending, fileName + RemoveSuffix), slug);
                        _logger?.LogInformation("Plugin {Slug} is loaded; removal staged until restart.", slug);
                    }
                }
            }

            UpdateReceipts(list => list.RemoveAll(r => r.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase)));
            _logger?.LogInformation("Plugin {Slug} uninstalled.", slug);
        }
    }

    /// <summary>Install state of every store module present on disk, keyed by slug (lowercase).</summary>
    public IReadOnlyDictionary<string, ModuleStatus> GetStatuses()
    {
        var result  = new Dictionary<string, ModuleStatus>(StringComparer.OrdinalIgnoreCase);
        var pending = Path.Combine(_pluginsFolder, PendingDir);

        foreach (var r in ReadReceipts())
        {
            var dllPath = Path.Combine(_pluginsFolder, r.FileName);
            var state = File.Exists(Path.Combine(pending, r.FileName))
                ? ModuleInstallState.PendingInstall
                : File.Exists(dllPath)
                    ? (_wasScanned(Path.GetFullPath(dllPath)) ? ModuleInstallState.Installed : ModuleInstallState.PendingInstall)
                    : ModuleInstallState.NotInstalled;
            if (state != ModuleInstallState.NotInstalled)
                result[r.Slug] = new ModuleStatus(state, r.Version, r.Channel ?? "stable");
        }

        // DLLs installed before receipts existed: detected by file name, version unknown
        if (Directory.Exists(_pluginsFolder))
        {
            var known = ReadReceipts().Select(r => r.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var dll in Directory.GetFiles(_pluginsFolder, "*.dll"))
            {
                // A file with a receipt is already listed under its slug (Trion.Plugin.Dashboard.dll is "dashboard")
                if (known.Contains(Path.GetFileName(dll))) continue;
                var slug = Path.GetFileNameWithoutExtension(dll).ToLowerInvariant();
                if (!result.ContainsKey(slug) && File.Exists(dll + ".sig"))
                    result[slug] = new ModuleStatus(ModuleInstallState.Installed, null);
            }
        }

        // Removals waiting for a restart override everything else
        if (Directory.Exists(pending))
        {
            foreach (var marker in Directory.GetFiles(pending, "*" + RemoveSuffix))
            {
                var slug = File.ReadAllText(marker).Trim();
                if (slug.Length > 0)
                    result[slug] = new ModuleStatus(ModuleInstallState.PendingRemoval, null);
            }
        }

        return result;
    }

    /// <summary>
    /// The store slug of a module file in the plugins folder: its receipt's, else (installed before receipts
    /// existed) the file's name when it is signed. Null for a DLL the store did not install.
    /// </summary>
    public string? SlugOfFile(string fileName)
    {
        fileName = Path.GetFileName(fileName);
        if (ReadReceipts().FirstOrDefault(r => r.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase)) is { } receipt)
            return receipt.Slug.ToLowerInvariant();
        return File.Exists(Path.Combine(_pluginsFolder, fileName + ".sig"))
            ? Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant()
            : null;
    }

    /// <summary>Number of changes that need a restart: staged files plus installs not loaded yet.</summary>
    public int PendingChangeCount()
    {
        var pending = Path.Combine(_pluginsFolder, PendingDir);
        var staged  = Directory.Exists(pending)
            ? Directory.GetFiles(pending).Count(f => !f.EndsWith(".sig", StringComparison.OrdinalIgnoreCase))
            : 0;
        return staged + AwaitingRestart().Count;
    }

    /// <summary>Every module the store installed, as the receipts record it.</summary>
    public IReadOnlyList<InstalledModule> Installed() => ReadReceipts();

    /// <summary>
    /// Installed modules the loader does not have: their DLL is in place but could not be
    /// loaded while Trion runs (see <see cref="IPluginActivator.Activate"/>), so they load at
    /// the next restart.
    /// </summary>
    public IReadOnlyList<InstalledModule> AwaitingRestart()
    {
        var pending = Path.Combine(_pluginsFolder, PendingDir);
        return ReadReceipts()
            .Where(r =>
            {
                var dllPath = Path.Combine(_pluginsFolder, r.FileName);
                return File.Exists(dllPath)
                    && !File.Exists(Path.Combine(pending, r.FileName))
                    && !_wasScanned(Path.GetFullPath(dllPath));
            })
            .ToList();
    }

    /// <summary>Returns the slugs of plugins currently installed (including staged installs).</summary>
    public IReadOnlyList<string> InstalledSlugs() =>
        GetStatuses()
            .Where(kv => kv.Value.State is ModuleInstallState.Installed or ModuleInstallState.PendingInstall)
            .Select(kv => kv.Key.ToLowerInvariant())
            .ToList();

    /// <summary>
    /// Applies changes staged while their DLL was loaded. Call once at startup,
    /// before any plugin assembly is loaded. Staged files are moved, never executed here;
    /// <see cref="PluginLoader"/> still verifies each one when it loads it.
    /// </summary>
    public static void ApplyPendingChanges(string pluginsFolder, ILogger? logger = null)
    {
        var pending = Path.Combine(pluginsFolder, PendingDir);
        if (!Directory.Exists(pending)) return;

        foreach (var marker in Directory.GetFiles(pending, "*" + RemoveSuffix))
        {
            var fileName = Path.GetFileName(marker)[..^RemoveSuffix.Length];
            try
            {
                DeleteIfExists(Path.Combine(pluginsFolder, fileName));
                DeleteIfExists(Path.Combine(pluginsFolder, fileName + ".sig"));
                File.Delete(marker);
                logger?.LogInformation("Removed module {File} (staged removal).", fileName);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Could not apply staged removal of {File}", fileName);
            }
        }

        foreach (var staged in Directory.GetFiles(pending, "*.dll"))
        {
            var fileName = Path.GetFileName(staged);
            try
            {
                var sig = staged + ".sig";
                File.Move(staged, Path.Combine(pluginsFolder, fileName), overwrite: true);
                if (File.Exists(sig))
                    File.Move(sig, Path.Combine(pluginsFolder, fileName + ".sig"), overwrite: true);
                logger?.LogInformation("Installed module {File} (staged update).", fileName);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Could not apply staged update of {File}", fileName);
            }
        }
    }

    // -- Helpers ---------------------------------------------------------------

    private static bool TryWrite(string dllPath, byte[] dllBytes, string sigBase64)
    {
        try
        {
            File.WriteAllBytes(dllPath, dllBytes);
            File.WriteAllText(dllPath + ".sig", sigBase64);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryDelete(string dllPath)
    {
        try
        {
            File.Delete(dllPath);
            DeleteIfExists(dllPath + ".sig");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private InstalledModule? FindReceipt(string slug) =>
        ReadReceipts().FirstOrDefault(r => r.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));

    private string? FindLegacyFile(string slug)
    {
        if (!Directory.Exists(_pluginsFolder)) return null;
        return Directory.GetFiles(_pluginsFolder, "*.dll")
            .Select(Path.GetFileName)
            .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f)!.Equals(slug, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Phoenix's answer to GET /api/v1/modules/{slug}/download (plans/phoenix-api.md).</summary>
    private sealed record ModuleDownload(
        [property: JsonPropertyName("version")]   string?       Version,
        [property: JsonPropertyName("channel")]   string?       Channel,
        [property: JsonPropertyName("platforms")] List<string>? Platforms,
        [property: JsonPropertyName("sha256")]    string?       Sha256,
        [property: JsonPropertyName("signature")] string?       Signature,
        [property: JsonPropertyName("filename")]  string?       Filename,
        [property: JsonPropertyName("url")]       string?       Url,
        // The slugs of the modules it needs; missing = none
        [property: JsonPropertyName("requires")]  List<string>? Requires = null);

    private List<InstalledModule> ReadReceipts()
    {
        var path = Path.Combine(_pluginsFolder, ReceiptsFile);
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<InstalledModule>>(File.ReadAllText(path)) ?? [];
        }
        catch (JsonException ex)
        {
            _logger?.LogWarning(ex, "Ignoring unreadable {File}", ReceiptsFile);
            return [];
        }
    }

    private void UpdateReceipts(Action<List<InstalledModule>> change)
    {
        var list = ReadReceipts();
        change(list);
        Directory.CreateDirectory(_pluginsFolder);
        File.WriteAllText(Path.Combine(_pluginsFolder, ReceiptsFile),
            JsonSerializer.Serialize(list.OrderBy(r => r.Slug).ToList(), JsonOpts));
    }
}
