using System.IO.Compression;
using System.Text.Json;
using Trion.Core.Services.Repack;
using Xunit.Abstractions;

namespace Trion.Core.Tests.Repack;

/// <summary>
/// Repair and update by file against a real package in storage. Runs only where these are set (a test server):
/// TRION_SYNC_LIVE_ZIP (the signed download link of a build), TRION_SYNC_LIVE_LIST (a file with Phoenix's answer
/// to /repacks/{slug}/files for that build) and TRION_SYNC_LIVE_INSTALL (an install of the repack, which is
/// copied: the install itself is never changed).
/// </summary>
public sealed class RepackFileSyncLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task An_update_then_a_repair_download_only_what_differs()
    {
        var url     = Environment.GetEnvironmentVariable("TRION_SYNC_LIVE_ZIP");
        var listAt  = Environment.GetEnvironmentVariable("TRION_SYNC_LIVE_LIST");
        var install = Environment.GetEnvironmentVariable("TRION_SYNC_LIVE_INSTALL");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(listAt) || string.IsNullOrEmpty(install)) return;

        var list = JsonSerializer.Deserialize<RepackFileList>(await File.ReadAllTextAsync(listAt))!;
        var copy = Path.Combine(Path.GetTempPath(), $"trion-sync-live-{Guid.NewGuid():N}");
        try
        {
            foreach (var file in Directory.EnumerateFiles(install, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(copy, Path.GetRelativePath(install, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

            // 1. Update: the copy is the build before; its configs stay
            var config = list.Files.First(f => f.Config);
            var configBefore = await File.ReadAllBytesAsync(RepackFileList.LocalPath(copy, config.Path)!);
            var update = await RepackFileSync.PlanAsync(copy, list, keepConfigs: true, (_, _) => ValueTask.CompletedTask, CancellationToken.None);
            var (updateBytes, zipSize) = await FetchAsync(http, url, copy, update);
            output.WriteLine($"UPDATE to {list.Version}: {update.Download.Count} of {update.Checked} files differ ({update.DownloadBytes / 1048576.0:N1} MB unpacked); " +
                             $"downloaded {updateBytes / 1048576.0:N1} MB of the {zipSize / 1048576.0:N1} MB package" +
                             (updateBytes < 0 ? " (more than 80% changed: the whole package would be taken)" : ""));
            Assert.Equal(configBefore, await File.ReadAllBytesAsync(RepackFileList.LocalPath(copy, config.Path)!));

            // When the update was taken by file, the copy is the new build now
            if (updateBytes >= 0)
                Assert.Empty((await RepackFileSync.PlanAsync(copy, list, true, (_, _) => ValueTask.CompletedTask, CancellationToken.None)).Download);
            else
                return;

            // 2. Repair: one program deleted, one file damaged, a config edited
            var program = list.Files.Where(f => !f.Config && f.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).MaxBy(f => f.Size)!;
            var other   = list.Files.Where(f => !f.Config && f != program && f.Size > 0).MinBy(f => f.Size)!;
            File.Delete(RepackFileList.LocalPath(copy, program.Path)!);
            await File.AppendAllTextAsync(RepackFileList.LocalPath(copy, other.Path)!, "damaged");
            await File.AppendAllTextAsync(RepackFileList.LocalPath(copy, config.Path)!, "\n# my own setting\n");

            var repair = await RepackFileSync.PlanAsync(copy, list, keepConfigs: true, (_, _) => ValueTask.CompletedTask, CancellationToken.None);
            Assert.Equal(new[] { program.Path, other.Path }.Order(), repair.Download.Select(f => f.Path).Order());
            var (repairBytes, _) = await FetchAsync(http, url, copy, repair);
            output.WriteLine($"REPAIR: {program.Path} deleted, {other.Path} damaged, {config.Path} edited (kept): " +
                             $"downloaded {repairBytes / 1048576.0:N1} MB of the {zipSize / 1048576.0:N1} MB package");
            Assert.InRange(repairBytes, 1, zipSize / 2);
            Assert.EndsWith("# my own setting\n", await File.ReadAllTextAsync(RepackFileList.LocalPath(copy, config.Path)!));
            Assert.Empty((await RepackFileSync.PlanAsync(copy, list, true, (_, _) => ValueTask.CompletedTask, CancellationToken.None)).Download);

            // 3. Repair with the configs too: the edited one goes back to the package's
            var withConfigs = await RepackFileSync.PlanAsync(copy, list, keepConfigs: false, (_, _) => ValueTask.CompletedTask, CancellationToken.None);
            Assert.Contains(config.Path, withConfigs.Download.Select(f => f.Path));
            var (configBytes, _) = await FetchAsync(http, url, copy, withConfigs);
            output.WriteLine($"REPAIR with configs: {withConfigs.Download.Count} config file(s) replaced, downloaded {configBytes / 1048576.0:N1} MB");
            Assert.Empty((await RepackFileSync.PlanAsync(copy, list, false, (_, _) => ValueTask.CompletedTask, CancellationToken.None)).Download);
        }
        finally
        {
            try { Directory.Delete(copy, recursive: true); } catch { /* temp */ }
        }
    }

    // As RepackInstaller.SyncAsync does it; -1 when most of the package changed (the whole zip is the better way)
    private static async Task<(long Fetched, long ZipSize)> FetchAsync(HttpClient http, string url, string install, RepackFileSync.Plan plan)
    {
        var package = await HttpRangeStream.OpenAsync(http, new Uri(url), CancellationToken.None);
        Assert.NotNull(package);
        return await Task.Run(() =>
        {
            using (package)
            using (var zip = new ZipArchive(package, ZipArchiveMode.Read))
            {
                if (RepackFileSync.CompressedBytes(zip, plan) > package.Length * 8 / 10) return (-1L, package.Length);
                RepackFileSync.Fetch(zip, install, plan, _ => { }, CancellationToken.None);
                return (package.BytesFetched, package.Length);
            }
        });
    }
}
