using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Trion.Core.Abstractions.Services;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Logging;
using Trion.Core.Services.Emulator;
using Trion.Core.Services.Orchestration;
using Trion.Plugins.Sdk.Repack;

namespace Trion.Core.Services.Repack;

/// <summary>
/// Lifecycle of installed repacks for Trion.Web -- the counterpart of the actions on
/// Trion.Desktop's Single Player emulator cards (update/repair, clear databases,
/// uninstall, changelog) and its game-client data extraction. Every operation takes
/// a slug and resolves paths from <see cref="InstalledRepackStore"/>.
/// </summary>
public sealed class RepackManager
{
    private readonly InstalledRepackStore      _installed;
    private readonly RepackInstaller           _installer;
    private readonly RepackDatabaseProvisioner _databases;
    private readonly RepackDatabaseImporter    _importer;
    private readonly IEmulatorOrchestrator     _orchestrator;
    private readonly ClientDataExtractor       _extractor;
    private readonly Uploads.UploadStore       _uploads;
    private readonly PhoenixIdentityService    _identity;
    private readonly ISettingsRepository       _settings;
    private readonly ILogger                   _log;
    private readonly HttpClient                _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public RepackManager(
        InstalledRepackStore      installed,
        RepackInstaller           installer,
        RepackDatabaseProvisioner databases,
        RepackDatabaseImporter    importer,
        IEmulatorOrchestrator     orchestrator,
        ClientDataExtractor       extractor,
        Uploads.UploadStore       uploads,
        PhoenixIdentityService    identity,
        ISettingsRepository       settings,
        TrionLogger               trionLogger)
    {
        _installed    = installed;
        _installer    = installer;
        _databases    = databases;
        _importer     = importer;
        _orchestrator = orchestrator;
        _extractor    = extractor;
        _uploads      = uploads;
        _identity     = identity;
        _settings     = settings;
        _log          = trionLogger.CreateLogger(nameof(RepackManager));
    }

    private static string BaseUrl => PhoenixBackend.Host;

    // -- Queries ---------------------------------------------------------------------

    public async Task<IReadOnlyList<InstalledRepackInfo>> GetInstalledAsync(CancellationToken ct = default)
    {
        // Custom servers are not repacks: nothing to update, repair or delete here
        var repacks = (await _installed.GetAllAsync(ct)).Where(r => !r.Custom).ToList();
        if (repacks.Count == 0) return [];

        var latest = await GetLatestVersionsAsync(ct);
        var result = new List<InstalledRepackInfo>();
        foreach (var r in repacks)
        {
            result.Add(new InstalledRepackInfo(
                Slug:             r.Slug,
                Name:             r.Name,
                EmulatorName:     r.EmulatorName,
                Expansion:        r.Expansion,
                InstalledVersion: r.Version,
                LatestVersion:    latest.GetValueOrDefault(r.Slug),
                InstallDirectory: r.InstallDirectory,
                InstalledAt:      r.InstalledAt,
                HasWorldServer:   r.WorldExecutable is not null,
                HasAuthServer:    r.AuthExecutable is not null,
                // Extracted for its core, and this repack's world server reads it from there
                GameDataReady:    await GetDataPathAsync(r, ct) is var data
                                  && File.Exists(Path.Combine(data, ClientDataExtractor.SentinelFileName))
                                  && DataDirIs(r, data)));
        }
        return result;
    }

    public Task<string> GetAccountTierAsync(CancellationToken ct = default) =>
        _identity.GetActiveTierAsync(ct);

    public async Task<RepackChangelog?> GetChangelogAsync(string slug, CancellationToken ct = default)
    {
        try
        {
            // The published build's changelog (a tester's: the newest, testing included)
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiEndpoints.Url(BaseUrl, ApiEndpoints.RepackChangelog(slug)));
            await AddApiKeyAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;   // nothing built yet
            resp.EnsureSuccessStatusCode();

            var c = await resp.Content.ReadFromJsonAsync<ChangelogDto>(ct);
            return c is null ? null : new RepackChangelog(
                c.Slug, c.DisplayName, c.Version, c.BuiltAt,
                (c.Entries ?? []).ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value),
                c.Modules ?? [],
                WebLink.Safe(c.PageUrl) ?? ApiEndpoints.ChangelogPageUrl(BaseUrl, c.Slug, c.Version));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Could not load changelog for {Slug}: {Error}", slug, ex.Message);
            return null;
        }
    }

    // -- Lifecycle -------------------------------------------------------------------

    /// <summary>
    /// Update and repair: brings the install to the latest build, file by file where Phoenix has the build's file
    /// list (only missing or changed files are downloaded), else from the whole package.
    /// <paramref name="keepConfigs"/> leaves the configuration files as they are.
    /// </summary>
    public async Task ReinstallAsync(string slug, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct = default,
        bool keepConfigs = false)
    {
        var repack = await RequireAsync(slug, ct);
        var entry  = (await _installer.GetCatalogAsync(ct))
                     .FirstOrDefault(e => e.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            await Fail(progress, "Download", $"'{slug}' is no longer in the repack catalog for your account.", ct);
            return;
        }

        await Report(progress, "Stopping", 0, "Stopping running servers...", ct);
        await StopServersAsync(slug, ct);

        // RepackInstaller completes the channel on its own failure paths; it records the
        // refreshed install (version, executables) on success.
        // The same version again is a repair, which Phoenix charges fewer points for
        await _installer.InstallAsync(entry, repack.InstallDirectory, progress, ct,
            repair: string.Equals(entry.Version, repack.Version, StringComparison.OrdinalIgnoreCase), keepConfigs: keepConfigs);

        // New configuration files name the package's data folder again: back to the shared game data
        if (!keepConfigs)
        {
            try { await UseSharedGameDataAsync(slug, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _log.LogWarning(ex, "Could not point {Slug} at its game data after its configs were replaced.", slug);
            }
        }
    }

    public async Task<RepackOperationResult> ClearDatabasesAsync(string slug, CancellationToken ct = default)
    {
        var repack   = await RequireAsync(slug, ct);
        var manifest = RepackManifest.Load(repack.InstallDirectory);
        if (manifest is null)
            return new RepackOperationResult(false, "repack-manifest.json not found in the install directory.");

        await StopServersAsync(slug, ct);
        var (ok, message) = await _databases.ClearAsync(manifest, ct);
        if (!ok) return new RepackOperationResult(false, message);
        // The world database the package brought goes back in (the cores that fill theirs themselves do so at the next start)
        var import = await _importer.ImportAsync(manifest, repack.InstallDirectory, ct: ct);
        if (!import.Success) return new RepackOperationResult(false, import.Message);
        var update = await _importer.UpdateAsync(manifest, repack.InstallDirectory, ct: ct);
        return new RepackOperationResult(update.Success, update.Success ? $"{message} {import.Message} {update.Message}".Trim() : update.Message);
    }

    public async Task UninstallAsync(
        string slug, bool dropDatabases, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct = default)
    {
        var repack = await RequireAsync(slug, ct);
        var dir    = repack.InstallDirectory;

        // Read the manifest before any files are deleted so we still have the DB names.
        var manifest = RepackManifest.Load(dir);

        await Report(progress, "Removing", 0, "Stopping server processes...", ct);
        await StopServersAsync(slug, ct);

        if (dropDatabases)
        {
            await Report(progress, "Removing", 33, "Dropping databases...", ct);
            if (manifest is null)
                await Report(progress, "Removing", 33, "No repack-manifest.json – skipping database removal.", ct);
            else
            {
                var (ok, message) = await _databases.DropAsync(manifest, ct);
                await Report(progress, "Removing", 50, message, ct, isError: !ok);
            }
        }

        await Report(progress, "Removing", 66, "Deleting files...", ct);
        if (!IsSafeToDelete(repack, manifest))
        {
            await Fail(progress, "Removing",
                $"Refusing to delete '{dir}': it does not look like a repack install directory. Delete it manually.", ct);
            await _installed.RemoveAsync(slug, ct);
            return;
        }

        if (Directory.Exists(dir))
            await Task.Run(() => Directory.Delete(dir, recursive: true), ct);

        // The rule that let its ports in (SetRealmAddressAsync) goes with it
        await GameServerFirewall.ApplyAsync(slug, [], System.Net.IPAddress.Loopback, ct);

        await _installed.RemoveAsync(slug, ct);
        await Report(progress, "Done", 100, "Uninstalled.", ct);
        progress.TryComplete();
    }

    // -- Realm address ----------------------------------------------------------------

    /// <summary>The address the repack's realm announces to game clients; null when it cannot be read.</summary>
    public async Task<string?> GetRealmAddressAsync(string slug, CancellationToken ct = default)
    {
        var repack = await RequireAsync(slug, ct);
        if (RepackManifest.Load(repack.InstallDirectory) is not { } manifest) return null;
        try { return (await _databases.GetRealmAsync(manifest, ct))?.Address; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>
    /// Opens the repack's servers for other machines, or closes them again: the realm announces
    /// <paramref name="address"/> (an IPv4 address of this machine; 127.0.0.1 = this machine only), and on Windows
    /// the firewall lets the login and world port in (<see cref="GameServerFirewall"/>), or no longer does.
    /// </summary>
    public async Task<RepackOperationResult> SetRealmAddressAsync(string slug, string address, CancellationToken ct = default)
    {
        var repack = await RequireAsync(slug, ct);
        if (!System.Net.IPAddress.TryParse(address?.Trim(), out var ip)
            || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return new RepackOperationResult(false, "That is not an IPv4 address.");
        if (RepackManifest.Load(repack.InstallDirectory) is not { } manifest)
            return new RepackOperationResult(false, "repack-manifest.json not found in the install directory.");

        var (ok, message, worldPorts) = await _databases.SetRealmAddressAsync(manifest, ip.ToString(), ct);
        if (!ok) return new RepackOperationResult(false, message);

        var local    = System.Net.IPAddress.IsLoopback(ip);
        var firewall = await GameServerFirewall.ApplyAsync(slug, local ? [] : [GameServerFirewall.LoginPort, .. worldPorts], ip, ct);
        if (!firewall.Ok) _log.LogWarning("Firewall for {Slug}: {Message}", slug, firewall.Message);
        // The login server reads the realm list again on its own (RealmsStateUpdateDelay, 20 s unless changed)
        var note = local ? "Only this machine can connect now."
                         : $"Players on your network connect to {ip}. A running login server picks it up within a minute.";
        return new RepackOperationResult(true, $"{message} {note} {firewall.Message}".Trim());
    }

    // -- Game client data ------------------------------------------------------------

    public Task<GameClientSettings?> GetGameClientAsync(string expansion, CancellationToken ct = default) =>
        _settings.GetAsync<GameClientSettings>(GameClientKey(expansion), ct);

    public Task SaveGameClientAsync(GameClientSettings value, CancellationToken ct = default) =>
        _settings.SetAsync(GameClientKey(value.Expansion), value with
        {
            ClientPath = value.ClientPath.Trim(),
            // Extracted data always goes to Trion's GameData folder, so repacks of one core share it
            DataPath   = null,
        }, ct);

    public async Task ExtractClientDataAsync(
        string slug, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct = default)
    {
        var repack = await RequireAsync(slug, ct);
        var dataPath = await GetDataPathAsync(repack, ct);

        // Another repack of the same core has extracted it already: this one only gets pointed at it.
        // (When it already points there, the user asked to extract again.)
        if (File.Exists(Path.Combine(dataPath, ClientDataExtractor.SentinelFileName)) && !DataDirIs(repack, dataPath))
        {
            var pointed = PatchDataDir(repack, dataPath);
            await Report(progress, "Done", 100,
                pointed ? $"The game data in {dataPath} was extracted before: this repack uses it too."
                        : "Could not find worldserver.conf – set DataDir manually to " + dataPath,
                ct, isError: !pointed);
            progress.TryComplete();
            return;
        }

        var client = await GetGameClientAsync(repack.Expansion, ct);
        if (client is null || !Directory.Exists(client.ClientPath))
        {
            await Fail(progress, "Extracting",
                $"Set the path to your {repack.Expansion} WoW client first (Repacks → Game client).", ct);
            return;
        }
        var bridge   = Channel.CreateUnbounded<ExtractProgressEvent>(new UnboundedChannelOptions { SingleWriter = true });
        var pump     = Task.Run(async () =>
        {
            await foreach (var ev in bridge.Reader.ReadAllAsync(ct))
                await progress.WriteAsync(new RepackInstallProgress(
                    ev.StepName, ev.PercentComplete, 0, ev.Message ?? ev.StepName, ev.IsError), ct);
        }, ct);

        try
        {
            await _extractor.ExtractAsync(client.ClientPath, repack.InstallDirectory, dataPath, bridge.Writer, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Client data extraction failed for {Slug}.", slug);
            bridge.Writer.TryComplete();
            await pump;
            await Fail(progress, "Failed", ex.Message, ct);
            return;
        }
        finally
        {
            bridge.Writer.TryComplete();
        }
        await pump;

        var patched = PatchDataDir(repack, dataPath);
        var ready   = File.Exists(Path.Combine(dataPath, ClientDataExtractor.SentinelFileName));
        await Report(progress, "Done", 100,
            (ready ? "Game data extracted and ready." : "Some extraction steps were skipped (tools not found).")
            + (patched ? " worldserver DataDir updated." : " Could not find worldserver.conf – set DataDir manually to " + dataPath),
            ct, isError: !ready);
        progress.TryComplete();
    }

    public async Task<bool> UseSharedGameDataAsync(string slug, CancellationToken ct = default)
    {
        var repack   = await RequireAsync(slug, ct);
        var dataPath = await GetDataPathAsync(repack, ct);
        if (!File.Exists(Path.Combine(dataPath, ClientDataExtractor.SentinelFileName))) return false;
        return DataDirIs(repack, dataPath) || PatchDataDir(repack, dataPath);
    }

    /// <summary>
    /// Game data from a zip the user has (see <see cref="GameDataImporter"/>) instead of an extraction: an upload
    /// (its id), a zip on this machine (its path) or one at an https address. It replaces the core's shared data.
    /// </summary>
    public async Task ImportGameDataAsync(
        string slug, GameDataSource source, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct = default)
    {
        var repack   = await RequireAsync(slug, ct);
        var dataPath = await GetDataPathAsync(repack, ct);
        var value    = source.Value?.Trim() ?? "";
        string? downloaded = null;
        try
        {
            string zip;
            switch (source.Kind)
            {
                case GameDataSourceKind.Upload:
                    if (await _uploads.TakeAsync(value, ct) is not { } upload)
                    {
                        await Fail(progress, "Importing", "The uploaded file is no longer there: upload it again.", ct);
                        return;
                    }
                    zip = upload.Path;
                    break;

                case GameDataSourceKind.File:
                    if (!Path.IsPathFullyQualified(value) || !value.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !File.Exists(value))
                    {
                        await Fail(progress, "Importing", "Give the full path of a .zip file on this machine.", ct);
                        return;
                    }
                    zip = value;
                    break;

                default:
                    if (GameDataImporter.CheckAddress(value, out var url) is { } problem)
                    {
                        await Fail(progress, "Downloading", problem, ct);
                        return;
                    }
                    await Report(progress, "Downloading", 0, $"Downloading from {url!.Host}...", ct);
                    // The download is the first half of the bar, unpacking the second
                    zip = downloaded = await GameDataImporter.DownloadAsync(url,
                        (percent, text) => Report(progress, "Downloading", percent / 2, text, ct), ct);
                    break;
            }

            // The world server holds these files open
            await StopServersAsync(slug, ct);
            var half = downloaded is not null;
            await GameDataImporter.ImportZipAsync(zip, dataPath,
                (percent, text) => Report(progress, "Importing", half ? 50 + percent / 2 : percent, text, ct), ct);
            if (source.Kind == GameDataSourceKind.Upload) _uploads.Delete(value);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Game data import for {Slug} failed: {Message}", slug, ex.Message);
            await Fail(progress, "Failed", ex.Message, ct);
            return;
        }
        finally
        {
            if (downloaded is not null) try { File.Delete(downloaded); } catch (IOException) { /* temp */ }
        }

        var patched = PatchDataDir(repack, dataPath);
        await Report(progress, "Done", 100,
            "Game data imported and ready." + (patched ? " worldserver DataDir updated." : " Could not find worldserver.conf – set DataDir manually to " + dataPath),
            ct, isError: !patched);
        progress.TryComplete();
    }

    // -- Helpers ---------------------------------------------------------------------

    private async Task<InstalledRepack> RequireAsync(string slug, CancellationToken ct) =>
        await _installed.GetAsync(slug, ct) is { Custom: false } r ? r
        : throw new KeyNotFoundException($"Repack '{slug}' is not installed.");

    private async Task StopServersAsync(string slug, CancellationToken ct)
    {
        foreach (var role in new[] { ServerRole.World, ServerRole.Auth })
            await _orchestrator.StopAsync(ServerProfileRegistry.IdFor(slug, role), ct);
    }

    /// <summary>
    /// Always GameData/&lt;expansion&gt;/&lt;core&gt; in Trion's data folder (next to the program on Windows;
    /// /var/lib/trion as a Linux service): one extraction per core, shared by every repack built on it.
    /// Cores do not share it with each other, since each writes its own map formats.
    /// </summary>
    private Task<string> GetDataPathAsync(InstalledRepack repack, CancellationToken ct)
    {
        var basePath = Setup.TrionPaths.Data("GameData", Safe(repack.Expansion));
        return Task.FromResult(string.IsNullOrEmpty(repack.EmulatorId) ? basePath : Path.Combine(basePath, Safe(repack.EmulatorId)));

        static string Safe(string name)
        {
            var safe = string.Concat(name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')).Trim('.');
            return safe.Length > 0 ? safe : "unknown";
        }
    }

    private static string? FindWorldConf(InstalledRepack repack)
    {
        var confName = RepackManifest.Load(repack.InstallDirectory)?.WorldConf ?? "worldserver.conf";
        if (string.IsNullOrWhiteSpace(confName)) confName = "worldserver.conf";
        if (!Directory.Exists(repack.InstallDirectory)) return null;
        IEnumerable<string> dirs = [repack.InstallDirectory, .. Directory.GetDirectories(repack.InstallDirectory)];
        return dirs.Select(d => Path.Combine(d, confName)).FirstOrDefault(File.Exists);
    }

    /// <summary>Whether the repack's worldserver.conf already has <paramref name="dataPath"/> as its DataDir.</summary>
    private static bool DataDirIs(InstalledRepack repack, string dataPath)
    {
        if (FindWorldConf(repack) is not { } conf) return false;
        var line = File.ReadLines(conf).Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("DataDir", StringComparison.OrdinalIgnoreCase) && l.Contains('='));
        if (line is null) return false;
        var value = line[(line.IndexOf('=') + 1)..].Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
        return string.Equals(value, dataPath.TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string GameClientKey(string expansion) => $"gameclient:{expansion.ToLowerInvariant()}";

    /// <summary>
    /// Points <c>DataDir</c> in the repack's worldserver.conf at <paramref name="dataPath"/>.
    /// Looks in the install directory and one level below (e.g. bin/, etc/).
    /// </summary>
    private static bool PatchDataDir(InstalledRepack repack, string dataPath)
    {
        if (FindWorldConf(repack) is not { } conf) return false;

        var lines = File.ReadAllLines(conf);
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("DataDir", StringComparison.OrdinalIgnoreCase) && trimmed.Contains('='))
            {
                lines[i] = $"DataDir = \"{dataPath}\"";
                File.WriteAllLines(conf, lines);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Only delete a directory that is not a filesystem root and still looks like what
    /// the installer extracted -- guards against a stale or edited install record.
    /// </summary>
    private static bool IsSafeToDelete(InstalledRepack repack, RepackManifest? manifest)
    {
        var dir = repack.InstallDirectory;
        if (!Directory.Exists(dir)) return true;   // nothing to delete
        if (!Path.IsPathRooted(dir)) return false;

        var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) == full)
            return false;

        return manifest is not null
            || (repack.WorldExecutable is { } w && File.Exists(w))
            || (repack.AuthExecutable  is { } a && File.Exists(a));
    }

    /// <summary>The published version of every repack in the catalog (empty when Phoenix cannot be reached).</summary>
    private async Task<Dictionary<string, string>> GetLatestVersionsAsync(CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in await _installer.GetCatalogAsync(ct))
            if (!string.IsNullOrEmpty(e.Version)) result[e.Slug] = e.Version;
        return result;
    }

    private Task AddApiKeyAsync(HttpRequestMessage req, CancellationToken ct) => _identity.AddKeyAsync(req, ct);

    private static ValueTask Report(
        ChannelWriter<RepackInstallProgress> w, string phase, int percent, string text,
        CancellationToken ct, bool isError = false) =>
        w.WriteAsync(new RepackInstallProgress(phase, percent, 0, text, isError), ct);

    private static async ValueTask Fail(
        ChannelWriter<RepackInstallProgress> w, string phase, string message, CancellationToken ct)
    {
        await w.WriteAsync(new RepackInstallProgress(phase, -1, 0, message, IsError: true), ct);
        w.TryComplete(new InvalidOperationException(message));
    }

    private sealed record ChangelogDto(
        [property: JsonPropertyName("slug")]         string                            Slug,
        [property: JsonPropertyName("display_name")] string                            DisplayName,
        [property: JsonPropertyName("version")]      string                            Version,
        [property: JsonPropertyName("built_at")]     string?                           BuiltAt,
        [property: JsonPropertyName("entries")]      Dictionary<string, List<string>>? Entries,
        [property: JsonPropertyName("modules")]      List<string>?                     Modules,
        [property: JsonPropertyName("page_url")]     string?                           PageUrl);
}
