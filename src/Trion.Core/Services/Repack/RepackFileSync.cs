using System.IO.Compression;
using System.Security.Cryptography;

namespace Trion.Core.Services.Repack;

/// <summary>
/// Repair and update by file: compares an install with the file list of the build it should be
/// (<see cref="RepackFileList"/>) and takes only the files that are missing or differ out of the package in
/// storage (<see cref="HttpRangeStream"/>), instead of downloading all of it. Every file is checked against its
/// SHA-256 before it replaces the one on disk.
/// </summary>
public static class RepackFileSync
{
    /// <summary>What an install needs to become the build of a list.</summary>
    /// <param name="Download">Files that are missing or differ.</param>
    /// <param name="Remove">Files of the build before (its saved list) that this build no longer has.</param>
    /// <param name="Checked">How many files were compared.</param>
    public sealed record Plan(IReadOnlyList<RepackFile> Download, IReadOnlyList<string> Remove, int Checked)
    {
        public long DownloadBytes => Download.Sum(f => f.Size);
    }

    /// <summary>
    /// Compares the install with <paramref name="list"/>. With <paramref name="keepConfigs"/> the configuration
    /// files are left out as long as they exist (a missing one is still fetched), and none is removed.
    /// <paramref name="report"/> gets the percent done.
    /// </summary>
    public static async Task<Plan> PlanAsync(string installDirectory, RepackFileList list, bool keepConfigs,
        Func<int, string, ValueTask> report, CancellationToken ct)
    {
        var download = new List<RepackFile>();
        long total = Math.Max(1, list.Files.Sum(f => f.Size)), done = 0;
        var last = -1;
        foreach (var file in list.Files)
        {
            ct.ThrowIfCancellationRequested();
            var local = RepackFileList.LocalPath(installDirectory, file.Path)
                ?? throw new InvalidOperationException($"The file list names '{file.Path}', which is not a file of the install folder.");
            var keep = keepConfigs && file.Config && File.Exists(local);
            if (!keep && !await RepackFileList.MatchesAsync(local, file, ct)) download.Add(file);
            done += file.Size;
            var percent = (int)(done * 100 / total);
            if (percent != last) await report(last = percent, $"Checking the files: {percent}%");
        }

        // Only what the build before brought: logs, the user's own files and data stay
        var now = list.Files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remove = (RepackFileList.LoadLocal(installDirectory)?.Files ?? [])
            .Where(f => !now.Contains(f.Path) && !(keepConfigs && f.Config))
            .Select(f => RepackFileList.LocalPath(installDirectory, f.Path)).OfType<string>().Where(File.Exists).ToList();
        return new Plan(download, remove, list.Files.Count);
    }

    /// <summary>
    /// How much of the zip the files of <paramref name="plan"/> take (compressed), from the zip's own index:
    /// when that is most of it, downloading the whole zip in one go is the better way.
    /// </summary>
    public static long CompressedBytes(ZipArchive zip, Plan plan) =>
        plan.Download.Sum(f => zip.GetEntry(f.Path)?.CompressedLength ?? 0);

    /// <summary>
    /// Takes the plan's files out of <paramref name="zip"/> (opened over the package in storage) into the
    /// install: each into a file next to its place, checked against its SHA-256, then moved over the old one.
    /// Synchronous reads: call it from a worker thread. <paramref name="progress"/> gets the unpacked bytes done.
    /// </summary>
    public static void Fetch(ZipArchive zip, string installDirectory, Plan plan, Action<long> progress, CancellationToken ct)
    {
        // In the order they lie in the zip: one pass over the package, no piece fetched twice
        var entries = plan.Download
            .Select(f => (File: f, Entry: zip.GetEntry(f.Path) ?? throw new InvalidOperationException($"The package does not hold '{f.Path}', which its file list names.")))
            .OrderBy(x => zip.Entries.IndexOf(x.Entry)).ToList();

        long done = 0;
        var buffer = new byte[1 << 20];
        foreach (var (file, entry) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var target = RepackFileList.LocalPath(installDirectory, file.Path)
                ?? throw new InvalidOperationException($"'{file.Path}' is not a file of the install folder.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = target + ".trion-new";
            try
            {
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    long written = 0;
                    using (var source = entry.Open())
                    using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        int n;
                        while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            if ((written += n) > file.Size) throw new InvalidOperationException($"'{file.Path}' is larger in the package than its file list says.");
                            hash.AppendData(buffer, 0, n);
                            output.Write(buffer, 0, n);
                            progress(done + written);
                        }
                    }
                    if (written != file.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"'{file.Path}' arrived damaged (its SHA-256 does not match). Try again.");
                }
                File.Move(temp, target, overwrite: true);
                done += file.Size;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { /* a leftover only */ }
            }
        }
    }

    /// <summary>Deletes the plan's left-over files; one that cannot be deleted stays (it harms nothing).</summary>
    public static int Remove(Plan plan)
    {
        var removed = 0;
        foreach (var file in plan.Remove)
        {
            try { File.Delete(file); removed++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* stays */ }
        }
        return removed;
    }
}
