using System.IO.Compression;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Logging;
using Trion.Plugins.Sdk.Monitoring;

namespace Trion.Core.Services.Repack;

/// <summary>
/// Downloads a pre-built repack ZIP (server binaries/config + repack-manifest.json)
/// from Phoenix's repack catalog, extracts it and creates the MySQL databases it declares
/// (over TCP with Trion's MySQL admin login, on every platform). On Linux the programs get
/// their executable bit back (archives made on Windows lose it), and a Windows build is
/// named as such instead of failing later at Start.
/// </summary>
public sealed class RepackInstaller
{
    private readonly PhoenixIdentityService    _phoenixIdentity;
    private readonly InstalledRepackStore      _installed;
    private readonly RepackDatabaseProvisioner _databases;
    private readonly RepackDatabaseImporter    _importer;
    private readonly ILogger               _log;
    private readonly HttpClient            _http = new() { Timeout = TimeSpan.FromHours(2) };

    public RepackInstaller(
        PhoenixIdentityService    phoenixIdentity,
        InstalledRepackStore      installed,
        RepackDatabaseProvisioner databases,
        RepackDatabaseImporter    importer,
        TrionLogger               trionLogger)
    {
        _importer        = importer;
        _phoenixIdentity = phoenixIdentity;
        _installed       = installed;
        _databases       = databases;
        _log             = trionLogger.CreateLogger(nameof(RepackInstaller));
    }

    public async Task<IReadOnlyList<RepackCatalogEntry>> GetCatalogAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get, ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.Repacks));
            await AddApiKeyHeaderAsync(req, ct);

            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var list = await resp.Content.ReadFromJsonAsync<List<RepackCatalogEntry>>(cancellationToken: ct) ?? [];
            // Trion's tier names, and a marker for "a build can be installed" where the catalog had a link
            return list.Select(e => new RepackCatalogEntry
            {
                Slug = e.Slug, Name = e.Name, EmulatorId = e.EmulatorId, EmulatorName = e.EmulatorName,
                Expansion = e.Expansion, Branch = e.Branch, ServerExecutable = e.ServerExecutable,
                AuthExecutable = e.AuthExecutable, Version = e.Version ?? "", TesterVersion = e.TesterVersion,
                Size = e.Size, Locked = e.Locked, DownloadCount = e.DownloadCount,
                AccessType  = e.AccessType is null or "" or "guest" ? "free" : PhoenixIdentityService.LocalTier(e.AccessType),
                DownloadUrl = string.IsNullOrEmpty(e.Version) ? null : RepackCatalogEntry.PhoenixDownload,
            }).ToList();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to fetch repack catalog.");
            return [];
        }
    }

    /// <param name="repair">
    /// True when the same version is installed again (Repair): Phoenix charges fewer points for it than for an
    /// install or update.
    /// </param>
    /// <param name="keepConfigs">
    /// Over an existing install (repair, update): leave its configuration files as they are. False replaces them
    /// with the package's, as a first install does.
    /// </param>
    public async Task InstallAsync(
        RepackCatalogEntry                   entry,
        string                                installDirectory,
        ChannelWriter<RepackInstallProgress> progress,
        CancellationToken                    ct = default,
        bool                                 repair = false,
        bool                                 keepConfigs = false)
    {
        if (string.IsNullOrWhiteSpace(entry.DownloadUrl))
        {
            await ReportError(progress, "Download", "This repack has no build available yet.", ct);
            return;
        }

        if (WriteProblem(installDirectory) is { } problem)
        {
            await ReportError(progress, "Install directory", problem, ct);
            return;
        }
        var zipPath = Path.Combine(Path.GetTempPath(), $"trion_repack_{entry.Slug}_{Guid.NewGuid():N}.zip");

        try
        {
            // An install that is already there (repair, update) is brought to the build file by file when Phoenix
            // has the build's file list: only what is missing or differs is downloaded. A first install, a build
            // without a list, a server that hands out no parts, or a change of nearly everything take the whole zip.
            var existing = File.Exists(Path.Combine(installDirectory, "repack-manifest.json"));
            var list     = await GetFileListAsync(entry.Slug, entry.Version, ct);
            DownloadTicket? ticket = null;
            var done = false;
            if (existing && list is not null)
                (done, ticket, list) = await SyncAsync(entry, installDirectory, list, repair, keepConfigs, progress, ct);

            if (!done)
            {
                await Report(progress, "Downloading", 0, "Asking Phoenix for the download...", ct);
                ticket ??= await RequestDownloadAsync(entry.Slug, repair, ct);
                var link = CheckedLink(ticket);
                await DownloadAsync(link.ToString(), zipPath, progress, ct);
                if (!Sha256Matches(zipPath, ticket.Sha256!))
                    throw new InvalidOperationException("The download is damaged (its SHA-256 does not match). Try again.");
                VerifyZip(zipPath);
                await Report(progress, "Verifying", 90, "Archive verified.", ct);
                await ExtractAsync(zipPath, installDirectory, progress, ct, keepConfigs && existing);
                if (list is null || !string.Equals(list.Version, ticket.Version, StringComparison.OrdinalIgnoreCase))
                    list = await GetFileListAsync(entry.Slug, ticket.Version, ct);
            }

            // Kept for the next update: which files are the package's
            try { list?.SaveLocal(installDirectory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning(ex, "Could not save the file list of {Slug}.", entry.Slug);
            }
            if (!OperatingSystem.IsWindows()) MarkExecutables(installDirectory);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Repack install failed for {Slug}.", entry.Slug);
            await ReportError(progress, "Failed", ex.Message, ct);
            return;
        }
        finally
        {
            TryDelete(zipPath);
        }

        var manifest = RepackManifest.Load(installDirectory);
        var servers  = await RecordInstallAsync(entry, installDirectory, manifest, ct);

        if (!OperatingSystem.IsWindows() && !servers && IsWindowsBuild(installDirectory))
        {
            await ReportError(progress, "Done",
                "This build is for Windows: its servers cannot run on Linux. The files are installed; " +
                "uninstall it, and install a Linux build of this repack once one is published.", ct);
            return;
        }

        if (manifest is null)
        {
            await Report(progress, "Done", 100,
                "Files installed, but repack-manifest.json was not found in this package – " +
                "databases were not created automatically.", ct);
            return;
        }

        // The package's configs name MySQL's port on the machine that built it: this machine's goes in
        try { RepackDatabaseImporter.PointServersAtMySql(manifest, installDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not set MySQL's port in {Slug}'s configs.", entry.Slug);
        }

        const int maxAttempts = 3;
        (bool Success, string Message) result = (false, "");

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            await Report(progress, "Setting up databases", 99,
                attempt == 1
                    ? "Creating MySQL databases..."
                    : $"Retrying database setup (attempt {attempt}/{maxAttempts})...", ct);

            result = await _databases.CreateAsync(manifest, ct);
            if (result.Success) break;
            if (attempt < maxAttempts) await Task.Delay(3000, ct);
        }

        // The world database the package brings (cores that do not fill theirs themselves), and MySQL's client
        // for the cores whose own updater fills them at the first start
        if (result.Success)
        {
            try { RepackDatabaseImporter.PointServersAtClient(manifest, installDirectory); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not set MySQLExecutable in {Slug}'s configs.", entry.Slug); }

            var import = await _importer.ImportAsync(manifest, installDirectory,
                text => Report(progress, "Setting up databases", 99, text, ct).AsTask(), ct);
            result = import.Success ? (true, $"{result.Message} {import.Message}".Trim()) : import;

            // The database updates the package brings (vMaNGOS' migrations, CMaNGOS' core updates): every install,
            // update and repair, so a kept world follows its core
            if (result.Success)
            {
                var update = await _importer.UpdateAsync(manifest, installDirectory,
                    text => Report(progress, "Setting up databases", 99, text, ct).AsTask(), ct);
                result = update.Success ? (true, $"{result.Message} {update.Message}".Trim()) : update;
            }
        }

        await Report(progress, "Done", 100,
            result.Success
                ? $"Installation complete. {result.Message}"
                : $"Files installed. Database setup failed: {result.Message}",
            ct, isError: !result.Success);
    }

    // -- Installed-repack registry --------------------------------------------

    /// <summary>
    /// Records the install so its world/auth servers become startable profiles
    /// (see <see cref="Orchestration.ServerProfileRegistry"/>). The manifest's executable
    /// names win over the catalog's; known names are the fallback. True when both servers were found.
    /// </summary>
    private async Task<bool> RecordInstallAsync(
        RepackCatalogEntry entry, string installDirectory, RepackManifest? manifest, CancellationToken ct)
    {
        var dir = Path.GetFullPath(installDirectory);
        var world = InstalledRepackStore.FindExecutable(dir,
            manifest?.ServerExecutable ?? entry.ServerExecutable, InstalledRepackStore.WorldFallbacks);
        var auth  = InstalledRepackStore.FindExecutable(dir,
            manifest?.AuthExecutable ?? entry.AuthExecutable, InstalledRepackStore.AuthFallbacks);

        if (world is null || auth is null)
            _log.LogWarning("Repack {Slug}: could not find the {Missing} executable in {Dir}.",
                entry.Slug, world is null ? "world server" : "auth server", dir);

        await _installed.UpsertAsync(new InstalledRepack(
            Slug:             entry.Slug,
            EmulatorId:       entry.EmulatorId,
            Name:             !string.IsNullOrWhiteSpace(manifest?.RealmName) ? manifest.RealmName : entry.Name,
            EmulatorName:     entry.EmulatorName,
            Expansion:        entry.Expansion,
            Version:          entry.Version ?? "",
            AccessType:       entry.AccessType,
            InstallDirectory: dir,
            WorldExecutable:  world,
            AuthExecutable:   auth,
            InstalledAt:      DateTimeOffset.UtcNow), ct);
        return world is not null && auth is not null;
    }

    // -- Linux ----------------------------------------------------------------

    /// <summary>
    /// Why Trion cannot install into <paramref name="dir"/>, or null. As a Linux service Trion
    /// may only write below its data folder (/var/lib/trion), so /opt and the like fail here.
    /// </summary>
    public static string? WriteProblem(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".trion-write-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return $"Trion cannot write to {dir} ({ex.Message.TrimEnd('.')}). " +
                   $"Choose a folder Trion may write to, such as {Setup.TrionPaths.Data("repacks")}.";
        }
    }

    /// <summary>
    /// Gives Linux programs and scripts (ELF or "#!") their executable bit back: zip archives
    /// made on Windows carry no Unix permissions. Executable for whoever may read the file.
    /// </summary>
    public static void MarkExecutables(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try
            {
                if (!IsProgram(file)) continue;
                var mode = File.GetUnixFileMode(file);
                var add  = UnixFileMode.UserExecute
                         | (mode.HasFlag(UnixFileMode.GroupRead) ? UnixFileMode.GroupExecute : 0)
                         | (mode.HasFlag(UnixFileMode.OtherRead) ? UnixFileMode.OtherExecute : 0);
                if ((mode & add) != add) File.SetUnixFileMode(file, mode | add);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { /* left as it is */ }
        }
    }

    private static bool IsProgram(string file)
    {
        using var f = File.OpenRead(file);
        Span<byte> head = stackalloc byte[4];
        var n = f.Read(head);
        return (n == 4 && head.SequenceEqual("\u007fELF"u8)) || (n >= 2 && head[0] == '#' && head[1] == '!');
    }

    /// <summary>A world server for Windows (worldserver.exe, ...) in the folder or one level below.</summary>
    public static bool IsWindowsBuild(string dir)
    {
        IEnumerable<string> dirs = [dir, .. Directory.GetDirectories(dir)];
        return dirs.Any(d => InstalledRepackStore.WorldFallbacks.Concat(InstalledRepackStore.AuthFallbacks)
                                .Any(n => File.Exists(Path.Combine(d, n + ".exe"))));
    }

    // -- Download -----------------------------------------------------------

    /// <summary>
    /// GET /api/v1/repacks/{slug}/files: every file of that build with its size and SHA-256. Null when Phoenix has
    /// none for it (a build made before the hashes, an older Phoenix) or cannot be asked: the whole zip is used then.
    /// </summary>
    private async Task<RepackFileList?> GetFileListAsync(string slug, string? version, CancellationToken ct)
    {
        try
        {
            var url = ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.RepackFiles(slug))
                      + (string.IsNullOrWhiteSpace(version) ? "" : "?version=" + Uri.EscapeDataString(version));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            await AddApiKeyHeaderAsync(req, ct);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var list = await resp.Content.ReadFromJsonAsync<RepackFileList>(ct);
            return list is { Files.Count: > 0, Version.Length: > 0 } &&
                   list.Files.All(f => f is { Size: >= 0, Sha256.Length: 64 } && RepackFileList.LocalPath(Path.GetTempPath(), f.Path) is not null)
                ? list
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            _log.LogWarning(ex, "Could not get the file list of {Slug}; the whole package is used.", slug);
            return null;
        }
    }

    /// <summary>
    /// Brings the install to <paramref name="list"/>'s build by file. Done = true when it is; false when the whole
    /// zip has to be taken after all (with the ticket already asked for, so the points are spent once).
    /// </summary>
    private async Task<(bool Done, DownloadTicket? Ticket, RepackFileList? List)> SyncAsync(
        RepackCatalogEntry entry, string installDirectory, RepackFileList list, bool repair, bool keepConfigs,
        ChannelWriter<RepackInstallProgress> progress, CancellationToken ct)
    {
        ValueTask Checking(int percent, string text) => Report(progress, "Checking files", percent * 30 / 100, text, ct);

        var plan = await RepackFileSync.PlanAsync(installDirectory, list, keepConfigs, Checking, ct);
        if (plan.Download.Count == 0)
        {
            var gone = RepackFileSync.Remove(plan);
            await Report(progress, "Checking files", 98,
                $"All {plan.Checked:N0} files are as they should be: nothing to download." + (gone > 0 ? $" {gone} old file(s) removed." : ""), ct);
            return (true, null, list);
        }

        await Report(progress, "Downloading", 30, $"{plan.Download.Count:N0} of {plan.Checked:N0} files are missing or changed. Asking Phoenix for the download...", ct);
        var ticket = await RequestDownloadAsync(entry.Slug, repair, ct);
        var link   = CheckedLink(ticket);
        if (!string.Equals(ticket.Version, list.Version, StringComparison.OrdinalIgnoreCase))
        {
            // A newer build was published in between: its list counts
            if (await GetFileListAsync(entry.Slug, ticket.Version, ct) is not { } newer) return (false, ticket, null);
            list = newer;
            plan = await RepackFileSync.PlanAsync(installDirectory, list, keepConfigs, Checking, ct);
        }

        var package = await HttpRangeStream.OpenAsync(_http, link, ct);
        if (package is null) return (false, ticket, list);   // this storage hands out no parts

        var total = Math.Max(1, plan.DownloadBytes);
        var last  = -1;
        var fetched = await Task.Run(() =>
        {
            using (package)
            using (var zip = new ZipArchive(package, ZipArchiveMode.Read))
            {
                // Nearly all of it changed: one download of the whole zip is quicker than its parts
                if (RepackFileSync.CompressedBytes(zip, plan) > package.Length * 8 / 10) return false;
                RepackFileSync.Fetch(zip, installDirectory, plan, done =>
                {
                    var percent = 30 + (int)(done * 68 / total);
                    if (percent == last) return;
                    last = percent;
                    progress.TryWrite(new RepackInstallProgress("Downloading", percent, 0,
                        $"Replacing {plan.Download.Count:N0} file(s): {MetricsFormatter.FormatBytes(done)} of {MetricsFormatter.FormatBytes(total)}"));
                }, ct);
                return true;
            }
        }, ct);
        if (!fetched) return (false, ticket, list);

        var removed = RepackFileSync.Remove(plan);
        await Report(progress, "Downloading", 98,
            $"Replaced {plan.Download.Count:N0} of {plan.Checked:N0} files: {MetricsFormatter.FormatBytes(package.BytesFetched)} downloaded instead of {MetricsFormatter.FormatBytes(package.Length)}."
            + (removed > 0 ? $" {removed} old file(s) removed." : "")
            + (keepConfigs ? " Your configuration files were left as they are." : ""), ct);
        return (true, ticket, list);
    }

    // The archive holds programs Trion will start: no link without its SHA-256, and no plain http
    // (except when Phoenix itself is a local test server on http)
    private static Uri CheckedLink(DownloadTicket ticket)
    {
        if (string.IsNullOrEmpty(ticket.Sha256) || ticket.Sha256.Length != 64)
            throw new InvalidOperationException("Phoenix sent no SHA-256 for this download, so it cannot be checked. Try again later.");
        if (!Uri.TryCreate(ticket.Url, UriKind.Absolute, out var link) ||
            !(link.Scheme == Uri.UriSchemeHttps ||
              (link.Scheme == Uri.UriSchemeHttp && PhoenixBackend.Host.StartsWith("http://", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("Phoenix sent a download link that is not https.");
        return link;
    }

    /// <summary>
    /// POST /api/v1/repacks/{slug}/download: spends the points and answers a signed link (6 hours) to the build in
    /// storage, with its SHA-256. Throws with Phoenix's own words when it says no.
    /// </summary>
    private async Task<DownloadTicket> RequestDownloadAsync(string slug, bool repair, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, ApiEndpoints.Url(PhoenixBackend.Host, ApiEndpoints.RepackDownload(slug)))
        {
            Content = JsonContent.Create(new { reason = repair ? "repair" : "install" }),
        };
        await AddApiKeyHeaderAsync(req, ct);
        using var resp = await _http.SendAsync(req, ct);
        var ticket = await resp.Content.ReadFromJsonAsync<DownloadTicket>(ct);
        if (resp.IsSuccessStatusCode && !string.IsNullOrEmpty(ticket?.Url)) return ticket;

        throw new InvalidOperationException(ticket?.Message ?? resp.StatusCode switch
        {
            System.Net.HttpStatusCode.Forbidden       => "Your account tier does not have access to this repack.",
            System.Net.HttpStatusCode.PaymentRequired => "Not enough Phoenix points left today.",
            System.Net.HttpStatusCode.NotFound        => "This repack has no build available yet.",
            _ => $"Phoenix answered {(int)resp.StatusCode}.",
        });
    }

    private static bool Sha256Matches(string path, string expected)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))
            .Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record DownloadTicket(
        [property: System.Text.Json.Serialization.JsonPropertyName("url")]     string? Url,
        [property: System.Text.Json.Serialization.JsonPropertyName("sha256")]  string? Sha256,
        [property: System.Text.Json.Serialization.JsonPropertyName("version")] string? Version,
        [property: System.Text.Json.Serialization.JsonPropertyName("message")] string? Message);

    /// <summary>Downloads from a signed storage link: no Phoenix key on it.</summary>
    private async Task DownloadAsync(
        string url, string destPath, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? -1;
        await using var httpStream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fileStream = new FileStream(
            destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer            = new byte[81920];
        long totalRead         = 0;
        long lastReportedBytes = 0;
        var sw                 = System.Diagnostics.Stopwatch.StartNew();
        var lastReportAt       = TimeSpan.Zero;

        int read;
        while ((read = await httpStream.ReadAsync(buffer, ct)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
            totalRead += read;

            var sinceLast = sw.Elapsed - lastReportAt;
            if (sinceLast < TimeSpan.FromMilliseconds(250)) continue;

            var speedMbps = sinceLast.TotalSeconds > 0
                ? (totalRead - lastReportedBytes) / sinceLast.TotalSeconds / 1_048_576.0
                : 0;
            var percent = total > 0 ? (int)(totalRead * 100 / total) : 0;

            await Report(progress, "Downloading", Math.Min(percent, 89),
                $"{MetricsFormatter.FormatBytes(totalRead)}" +
                (total > 0 ? $" / {MetricsFormatter.FormatBytes(total)}" : ""), ct, speedMbps);

            lastReportedBytes = totalRead;
            lastReportAt      = sw.Elapsed;
        }

        await Report(progress, "Downloading", 89, $"Downloaded {MetricsFormatter.FormatBytes(totalRead)}.", ct);
    }

    private static void VerifyZip(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath); // throws if corrupt/truncated
        if (zip.Entries.Count == 0)
            throw new InvalidOperationException("Downloaded archive is empty.");
    }

    /// <param name="keepConfigs">Configuration files (*.conf) that are there already are not overwritten.</param>
    private async Task ExtractAsync(
        string zipPath, string destDir, ChannelWriter<RepackInstallProgress> progress, CancellationToken ct, bool keepConfigs = false)
    {
        await Report(progress, "Extracting", 90, "Extracting files...", ct);

        await Task.Run(() =>
        {
            using var zip      = ZipFile.OpenRead(zipPath);
            var       destFull = Path.GetFullPath(destDir) + Path.DirectorySeparatorChar;

            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();

                var targetPath = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
                if (!targetPath.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"Archive entry '{entry.FullName}' escapes the install directory.");

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(targetPath);
                }
                else
                {
                    if (keepConfigs && entry.Name.EndsWith(".conf", StringComparison.OrdinalIgnoreCase) && File.Exists(targetPath)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                    entry.ExtractToFile(targetPath, overwrite: true);
                }
            }
        }, ct);

        await Report(progress, "Extracting", 98, "Extraction complete.", ct);
    }

    // -- Helpers --------------------------------------------------------------

    private async Task AddApiKeyHeaderAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var apiKey = await _phoenixIdentity.GetActiveKeyAsync(ct);
        if (!string.IsNullOrEmpty(apiKey))
            req.Headers.Add("X-API-Key", apiKey);
    }

    private static ValueTask Report(
        ChannelWriter<RepackInstallProgress> w, string phase, int percent, string text,
        CancellationToken ct, double speedMbps = 0, bool isError = false) =>
        w.WriteAsync(new RepackInstallProgress(phase, percent, speedMbps, text, isError), ct);

    private static async ValueTask ReportError(
        ChannelWriter<RepackInstallProgress> w, string phase, string message, CancellationToken ct)
    {
        await w.WriteAsync(new RepackInstallProgress(phase, -1, 0, message, IsError: true), ct);
        w.TryComplete(new InvalidOperationException(message));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}
