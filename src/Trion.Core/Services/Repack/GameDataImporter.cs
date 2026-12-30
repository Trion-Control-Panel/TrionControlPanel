using System.IO.Compression;
using Trion.Core.Services.Emulator;
using Trion.Core.Services.Uploads;
using Trion.Core.Setup;

namespace Trion.Core.Services.Repack;

/// <summary>
/// Game data (dbc, maps, vmaps, mmaps) the user already has as a zip, instead of extracting it from a WoW client:
/// a zip on this machine, one uploaded in the browser, or one downloaded from an https address the user gives.
/// Trion offers no game data of its own. Only the data folders leave the zip, into a new folder next to the
/// target, which replaces the target when everything is out; the extractor's marker file is written last, so
/// the data counts as ready exactly like an extraction.
/// </summary>
public static class GameDataImporter
{
    /// <summary>What a download may weigh at most (the uploads' limit).</summary>
    public const long MaxDownload = UploadStore.MaxSize;

    // The folders a world server reads, under the names it expects
    private static readonly string[] Folders = ["dbc", "maps", "vmaps", "mmaps", "Cameras", "gt", "db2"];

    /// <summary>
    /// Puts the data of <paramref name="zipPath"/> into <paramref name="dataPath"/>, replacing what is there.
    /// <paramref name="report"/> gets the percent done and a line of text.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file is no zip of game data, or the disk is too small.</exception>
    public static async Task ImportZipAsync(string zipPath, string dataPath, Func<int, string, ValueTask> report, CancellationToken ct)
    {
        ZipArchive zip;
        try { zip = ZipFile.OpenRead(zipPath); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"The file cannot be read as a zip: {ex.Message}");
        }

        using (zip)
        {
            var root = FindRoot(zip.Entries.Select(e => e.FullName))
                ?? throw new InvalidOperationException(
                    "The zip holds no game data: it needs the folders dbc and maps (and vmaps, mmaps when you have them), at its top or up to two folders down.");

            // (entry, path below the data folder) for everything in a data folder
            var wanted = new List<(ZipArchiveEntry Entry, string Relative)>();
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                var name = entry.FullName.Replace('\\', '/');
                if (!name.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                var parts = name[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || parts.Any(p => p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) continue;
                // vMaNGOS keeps its dbc in a folder named after the client build (5875/dbc)
                var top = Folders.FirstOrDefault(f => f.Equals(parts[0], StringComparison.OrdinalIgnoreCase))
                          ?? (parts[0].All(char.IsAsciiDigit) ? parts[0] : null);
                if (top is null) continue;
                wanted.Add((entry, Path.Combine([top, .. parts[1..]])));
            }

            var total = wanted.Sum(w => w.Entry.Length);
            var parent = Path.GetDirectoryName(Path.GetFullPath(dataPath))!;
            Directory.CreateDirectory(parent);
            var free = new DriveInfo(Path.GetPathRoot(parent)!).AvailableFreeSpace;
            if (free < total + (1L << 30))
                throw new InvalidOperationException($"Not enough free disk space: the data needs {total >> 20:N0} MB and 1 GB to spare.");

            var staging = dataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".import";
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            Directory.CreateDirectory(staging);
            var stagingRoot = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            try
            {
                long done = 0;
                var lastPercent = -1;
                var buffer = new byte[1 << 20];
                foreach (var (entry, relative) in wanted)
                {
                    ct.ThrowIfCancellationRequested();
                    var target = Path.GetFullPath(Path.Combine(staging, relative));
                    if (!target.StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    await using var source = entry.Open();
                    await using var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
                    long written = 0;
                    int n;
                    while ((n = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        // A zip may claim a small size for a huge entry
                        if ((written += n) > entry.Length) throw new InvalidOperationException($"The zip is damaged: {entry.FullName} is larger than it says.");
                        await file.WriteAsync(buffer.AsMemory(0, n), ct);
                        done += n;
                        var percent = total == 0 ? 100 : (int)(done * 100 / total);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            await report(percent, $"Unpacking the game data: {done >> 20:N0} of {total >> 20:N0} MB");
                        }
                    }
                }

                // Swap: the old data goes only when the new is complete
                var old = dataPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".old";
                if (Directory.Exists(old)) Directory.Delete(old, recursive: true);
                try
                {
                    if (Directory.Exists(dataPath)) Directory.Move(dataPath, old);
                }
                catch (IOException)
                {
                    throw new InvalidOperationException("The game data in use could not be replaced: stop the game servers that use it, then try again.");
                }
                Directory.Move(staging, dataPath);
                await File.WriteAllTextAsync(Path.Combine(dataPath, ClientDataExtractor.SentinelFileName),
                    DateTime.UtcNow.ToString("O") + " imported", CancellationToken.None);
                try { if (Directory.Exists(old)) Directory.Delete(old, recursive: true); } catch (IOException) { /* leftovers only */ }
            }
            catch
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (IOException) { /* leftovers only */ }
                throw;
            }
        }
    }

    /// <summary>
    /// The folder of the zip that holds the data ("" for its top, else ending in a slash): the one with <c>maps</c>
    /// in it and <c>dbc</c> in it or one folder below, at most two folders down. Null when there is none.
    /// </summary>
    public static string? FindRoot(IEnumerable<string> entryNames)
    {
        var names = entryNames.Select(n => n.Replace('\\', '/')).ToList();
        var candidates = names
            .Select(n => n.Split('/'))
            .SelectMany(p => Enumerable.Range(0, Math.Min(p.Length - 1, 3)).Where(i => p[i].Equals("maps", StringComparison.OrdinalIgnoreCase))
                .Select(i => string.Concat(p.Take(i).Select(s => s + "/"))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r.Length);
        foreach (var root in candidates)
        {
            var below = names.Where(n => n.StartsWith(root, StringComparison.OrdinalIgnoreCase)).Select(n => n[root.Length..].Split('/'));
            if (below.Any(p => (p.Length > 1 && p[0].Equals("dbc", StringComparison.OrdinalIgnoreCase))
                               || (p.Length > 2 && p[1].Equals("dbc", StringComparison.OrdinalIgnoreCase))))
                return root;
        }
        return null;
    }

    /// <summary>Null when <paramref name="address"/> may be downloaded from, else why not.</summary>
    public static string? CheckAddress(string? address, out Uri? url)
    {
        url = null;
        if (!Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            return "Give the full address of the zip, starting with https://.";
        if (parsed.UserInfo.Length > 0) return "The address must not carry a login (user:password@).";
        url = parsed;
        return null;
    }

    /// <summary>
    /// Downloads the zip at <paramref name="url"/> into Trion's uploads folder; the file's path. The caller deletes
    /// it when it is done with it.
    /// </summary>
    public static async Task<string> DownloadAsync(Uri url, Func<int, string, ValueTask> report, CancellationToken ct)
    {
        var folder = TrionPaths.Data("uploads", "data");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"download-{Guid.NewGuid():N}.zip");

        // Its own client: a download of many GB has no overall time limit, only one for silence (below)
        using var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) }) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Trion");
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((response.RequestMessage?.RequestUri ?? url).Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("The address sent the download on to a site without https.");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"The address answered {(int)response.StatusCode} {response.ReasonPhrase}.");

            var size = response.Content.Headers.ContentLength;
            if (size > MaxDownload) throw new InvalidOperationException("The file is larger than 64 GB.");
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
            if (size is { } known && free < known + (2L << 30))
                throw new InvalidOperationException($"Not enough free disk space: the download needs {known >> 20:N0} MB and 2 GB to spare.");

            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
            var buffer = new byte[1 << 20];
            long done = 0;
            var lastShown = -1L;
            while (true)
            {
                // No byte for two minutes: the other side has gone
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
                silence.CancelAfter(TimeSpan.FromMinutes(2));
                int n;
                try { n = await source.ReadAsync(buffer, silence.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new InvalidOperationException("The download stopped: nothing arrived for two minutes.");
                }
                if (n == 0) break;
                if ((done += n) > MaxDownload) throw new InvalidOperationException("The file is larger than 64 GB.");
                await target.WriteAsync(buffer.AsMemory(0, n), ct);
                if (done >> 23 != lastShown)   // every 8 MB
                {
                    lastShown = done >> 23;
                    await report(size is > 0 ? (int)(done * 100 / size.Value) : 0,
                        size is > 0 ? $"Downloading: {done >> 20:N0} of {size.Value >> 20:N0} MB" : $"Downloading: {done >> 20:N0} MB");
                }
            }
            if (size is { } expected && done != expected)
                throw new InvalidOperationException("The download ended early.");
            return file;
        }
        catch (Exception ex)
        {
            try { File.Delete(file); } catch (IOException) { /* temp */ }
            if (ex is HttpRequestException) throw new InvalidOperationException($"The download failed: {ex.Message}");
            throw;
        }
    }
}
