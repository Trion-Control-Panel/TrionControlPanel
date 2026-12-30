using System.IO.Compression;
using System.Text.RegularExpressions;
using Trion.Core.Services.Uploads;
using Trion.Core.Setup;

namespace Trion.Core.Services.Repack;

/// <summary>
/// WoW clients and map data zips the user uploaded for the Repack Builder (Trion provides no game data). A
/// client zip is unpacked into <c>uploads/clients/&lt;name&gt;</c> in Trion's data folder, laid out so that
/// folder has <c>Data/</c> with the MPQ files in it, whatever the zip's own layout was (the whole client, its
/// Data folder, or the MPQs alone); builds extract the maps from it. A map data zip is kept as it is in
/// <c>uploads/data/</c>. Both are readable by the build user (trion-games).
/// </summary>
public sealed partial class ClientLibrary
{
    public sealed record Client(string Name, string Path, long SizeBytes, DateTimeOffset UploadedAt);

    private readonly UploadStore _uploads;

    public ClientLibrary(UploadStore uploads) => _uploads = uploads;

    public static string ClientsRoot => TrionPaths.Data("uploads", "clients");
    public static string DataRoot    => TrionPaths.Data("uploads", "data");

    public IReadOnlyList<Client> GetClients() =>
        !Directory.Exists(ClientsRoot) ? [] :
        [.. new DirectoryInfo(ClientsRoot).EnumerateDirectories()
            .Where(d => !d.Name.StartsWith('.'))
            .Select(d => new Client(d.Name, d.FullName,
                d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length), d.CreationTimeUtc))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Unpacks an uploaded client zip (minutes for 15 GB) under a name made from <paramref name="name"/>.</summary>
    public async Task<Client> ImportClientAsync(string uploadId, string name, CancellationToken ct = default)
    {
        var (zip, fileName) = await _uploads.TakeAsync(uploadId, ct) ?? throw new InvalidOperationException("The upload is not complete or was removed.");
        var folder = UniqueName(name.Length > 0 ? name : Path.GetFileNameWithoutExtension(fileName));
        Directory.CreateDirectory(ClientsRoot);
        var target = Path.Combine(ClientsRoot, folder);
        var temp   = Path.Combine(ClientsRoot, $".{folder}.unpacking");
        try
        {
            await Task.Run(() =>
            {
                using (var archive = ZipFile.OpenRead(zip))
                {
                    var size = archive.Entries.Sum(e => e.Length);
                    var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(ClientsRoot))!).AvailableFreeSpace;
                    if (free < size + (1L << 30))
                        throw new InvalidOperationException($"Not enough free disk space to unpack it: it needs {size >> 30} GB.");
                }
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
                ZipFile.ExtractToDirectory(zip, temp);   // refuses entries that would land outside it
                Directory.Move(ClientFolder(temp), target);
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
                Readable(target);
            }, ct);
        }
        catch
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            throw;
        }
        _uploads.Delete(uploadId);
        return GetClients().First(c => c.Name == folder);
    }

    /// <summary>Keeps an uploaded map data zip; its full path, for <c>DataZip</c>.</summary>
    public async Task<string> ImportDataZipAsync(string uploadId, CancellationToken ct = default)
    {
        var (zip, _) = await _uploads.TakeAsync(uploadId, ct) ?? throw new InvalidOperationException("The upload is not complete or was removed.");
        Directory.CreateDirectory(DataRoot);
        var path = Path.Combine(DataRoot, $"{uploadId}.zip");
        File.Move(zip, path, overwrite: true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, FileMode644);
        _uploads.Delete(uploadId);
        return path;
    }

    public void RemoveClient(string name)
    {
        if (!ClientName().IsMatch(name)) throw new InvalidOperationException("Bad client name.");
        var path = Path.Combine(ClientsRoot, name);
        if (Directory.Exists(path)) Directory.Delete(path, true);
    }

    // The client folder in what was unpacked, with Data/ holding the MPQs: found where they are (up to four folders
    // down; a locale folder such as Data/enUS has MPQs too, so the shortest path with MPQs is Data itself)
    private static string ClientFolder(string root)
    {
        var mpqDir = Directory.EnumerateFiles(root, "*.*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4 })
                         .Where(f => f.EndsWith(".mpq", StringComparison.OrdinalIgnoreCase))
                         .Select(f => Path.GetDirectoryName(f)!)
                         .OrderBy(d => d.Length)
                         .FirstOrDefault()
                     ?? throw new InvalidOperationException("The zip holds no MPQ files: it is not a WoW client (zip the client folder, or its Data folder).");
        if (Path.GetFullPath(mpqDir) == Path.GetFullPath(root))
        {
            // The MPQs alone: they become Data/
            var data = Path.Combine(root, ".data");
            Directory.CreateDirectory(data);
            foreach (var entry in Directory.EnumerateFileSystemEntries(root).Where(e => e != data).ToList())
            {
                var to = Path.Combine(data, Path.GetFileName(entry));
                if (Directory.Exists(entry)) Directory.Move(entry, to); else File.Move(entry, to);
            }
            Directory.Move(data, Path.Combine(root, "Data"));
            return root;
        }
        // Data (in any case, or a folder of another name holding the MPQs): its parent is the client
        var client = Path.GetDirectoryName(mpqDir)!;
        if (Path.GetFileName(mpqDir) != "Data")
        {
            if (Directory.Exists(Path.Combine(client, "Data")) && !string.Equals(Path.GetFileName(mpqDir), "Data", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The zip has two Data folders.");
            var temp = mpqDir + ".moving";
            Directory.Move(mpqDir, temp);   // via another name: on a case-insensitive disk data and Data are one
            Directory.Move(temp, Path.Combine(client, "Data"));
        }
        return client;
    }

    // Whatever modes the zip carried: the build user (trion-games) reads it
    private const UnixFileMode FileMode644 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode DirMode755  = FileMode644 | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private static void Readable(string folder)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(folder, DirMode755);
        foreach (var d in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories)) File.SetUnixFileMode(d, DirMode755);
        foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetUnixFileMode(f, FileMode644);
    }

    private static string UniqueName(string name)
    {
        var clean = BadChars().Replace(name.Trim(), "-").Trim('-', '.', ' ');
        if (clean.Length == 0) clean = "client";
        if (clean.Length > 48) clean = clean[..48].TrimEnd('-', '.', ' ');
        var unique = clean;
        for (var n = 2; Directory.Exists(Path.Combine(ClientsRoot, unique)); n++) unique = $"{clean}-{n}";
        return unique;
    }

    [GeneratedRegex(@"[^A-Za-z0-9 ._-]+")]
    private static partial Regex BadChars();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 ._-]{0,55}$")]
    private static partial Regex ClientName();
}
