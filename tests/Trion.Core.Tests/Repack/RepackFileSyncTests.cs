using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Trion.Core.Services.Repack;

namespace Trion.Core.Tests.Repack;

/// <summary>Repair and update by file: what is compared, what is fetched out of the package, what is left alone.</summary>
public sealed class RepackFileSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"trion-sync-{Guid.NewGuid():N}");
    private readonly string _install;
    private readonly string _zip;

    // The package: path -> content
    private static readonly Dictionary<string, string> Package = new()
    {
        ["worldserver.exe"]          = "world v2",
        ["authserver.exe"]           = "auth v2",
        ["configs/worldserver.conf"] = "Rate = 1",
        ["data/sql/base.sql"]        = "CREATE TABLE a (b INT);",
    };

    public RepackFileSyncTests()
    {
        _install = Path.Combine(_root, "install");
        _zip     = Path.Combine(_root, "package.zip");
        Directory.CreateDirectory(_install);
        using var zip = ZipFile.Open(_zip, ZipArchiveMode.Create);
        foreach (var (path, content) in Package)
        {
            using var writer = new StreamWriter(zip.CreateEntry(path).Open());
            writer.Write(content);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private static RepackFile Entry(string path, string content) => new(path, Encoding.UTF8.GetByteCount(content),
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content))), path.EndsWith(".conf"));

    private static RepackFileList List() => new("2", Package.Select(p => Entry(p.Key, p.Value)).ToList());

    private void Put(string path, string content)
    {
        var full = Path.Combine(_install, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private string Read(string path) => File.ReadAllText(Path.Combine(_install, path.Replace('/', Path.DirectorySeparatorChar)));

    private Task<RepackFileSync.Plan> PlanAsync(bool keepConfigs) =>
        RepackFileSync.PlanAsync(_install, List(), keepConfigs, (_, _) => ValueTask.CompletedTask, CancellationToken.None);

    [Fact]
    public async Task Only_missing_and_changed_files_are_fetched_and_the_users_config_stays()
    {
        Put("worldserver.exe", "world v1");                       // changed
        Put("authserver.exe", "auth v2");                         // as it should be
        Put("configs/worldserver.conf", "Rate = 5");              // the user's
        Put("logs/Server.log", "the user's own file");            // not the package's
        // data/sql/base.sql is missing

        var plan = await PlanAsync(keepConfigs: true);
        Assert.Equal(["data/sql/base.sql", "worldserver.exe"], plan.Download.Select(f => f.Path).Order());
        Assert.Equal(4, plan.Checked);

        using (var zip = ZipFile.OpenRead(_zip))
            RepackFileSync.Fetch(zip, _install, plan, _ => { }, CancellationToken.None);

        Assert.Equal("world v2", Read("worldserver.exe"));
        Assert.Equal("CREATE TABLE a (b INT);", Read("data/sql/base.sql"));
        Assert.Equal("Rate = 5", Read("configs/worldserver.conf"));
        Assert.Equal("the user's own file", Read("logs/Server.log"));
        Assert.Empty(Directory.GetFiles(_install, "*.trion-new", SearchOption.AllDirectories));
        Assert.Empty((await PlanAsync(keepConfigs: true)).Download);
    }

    [Fact]
    public async Task Without_keeping_them_the_configs_are_replaced_and_a_missing_one_always_comes_back()
    {
        foreach (var (path, content) in Package) Put(path, content);
        Put("configs/worldserver.conf", "Rate = 5");
        Assert.Equal(["configs/worldserver.conf"], (await PlanAsync(keepConfigs: false)).Download.Select(f => f.Path));

        File.Delete(Path.Combine(_install, "configs", "worldserver.conf"));
        Assert.Equal(["configs/worldserver.conf"], (await PlanAsync(keepConfigs: true)).Download.Select(f => f.Path));
    }

    [Fact]
    public async Task Files_the_build_before_brought_and_this_one_dropped_are_removed()
    {
        foreach (var (path, content) in Package) Put(path, content);
        Put("old-tool.exe", "gone in v2");
        Put("configs/old.conf", "x");
        Put("notes.txt", "mine");
        new RepackFileList("1", [Entry("old-tool.exe", "gone in v2"), Entry("configs/old.conf", "x"), Entry("worldserver.exe", "world v1")])
            .SaveLocal(_install);

        // Keeping the configs keeps the dropped one too
        var kept = await PlanAsync(keepConfigs: true);
        Assert.Equal([Path.Combine(_install, "old-tool.exe")], kept.Remove);

        var plan = await PlanAsync(keepConfigs: false);
        Assert.Equal(2, RepackFileSync.Remove(plan));
        Assert.False(File.Exists(Path.Combine(_install, "old-tool.exe")));
        Assert.True(File.Exists(Path.Combine(_install, "notes.txt")));
        Assert.True(File.Exists(Path.Combine(_install, "worldserver.exe")));
    }

    [Fact]
    public async Task A_file_that_does_not_match_its_hash_never_replaces_the_one_on_disk()
    {
        Put("worldserver.exe", "world v1");
        var list = new RepackFileList("2", [Entry("worldserver.exe", "world v2") with { Sha256 = new string('0', 64) }]);
        var plan = await RepackFileSync.PlanAsync(_install, list, false, (_, _) => ValueTask.CompletedTask, CancellationToken.None);

        using var zip = ZipFile.OpenRead(_zip);
        Assert.Throws<InvalidOperationException>(() => RepackFileSync.Fetch(zip, _install, plan, _ => { }, CancellationToken.None));
        Assert.Equal("world v1", Read("worldserver.exe"));
    }

    [Theory]
    [InlineData("../evil.exe")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/x.dll")]
    [InlineData("a\\b.exe")]
    [InlineData("a//b.exe")]
    public void A_path_that_leaves_the_install_folder_is_refused(string path) =>
        Assert.Null(RepackFileList.LocalPath(_install, path));
}
