using System.IO.Compression;
using Trion.Core.Services.Emulator;
using Trion.Core.Services.Repack;

namespace Trion.Core.Tests.Repack;

public class GameDataImporterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("trion-gamedata-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private string Zip(params (string Name, string Content)[] entries)
    {
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(content);
        }
        return path;
    }

    private static Func<int, string, ValueTask> Quiet => (_, _) => ValueTask.CompletedTask;

    [Fact]
    public void The_data_folder_is_found_at_the_top_or_two_folders_down()
    {
        Assert.Equal("", GameDataImporter.FindRoot(["dbc/Map.dbc", "maps/0002035.map"]));
        Assert.Equal("wotlk/data/", GameDataImporter.FindRoot(["wotlk/readme.txt", "wotlk/data/dbc/Map.dbc", "wotlk/data/maps/0002035.map"]));
        Assert.Equal("Data/", GameDataImporter.FindRoot([@"Data\DBC\Map.dbc", @"Data\Maps\0002035.map"]));
        // vMaNGOS: dbc in a folder named after the client build
        Assert.Equal("", GameDataImporter.FindRoot(["5875/dbc/Map.dbc", "maps/0002035.map"]));
        Assert.Null(GameDataImporter.FindRoot(["maps/0002035.map"]));
        Assert.Null(GameDataImporter.FindRoot(["a/b/c/dbc/Map.dbc", "a/b/c/maps/0002035.map"]));
        Assert.Null(GameDataImporter.FindRoot(["Data/common.MPQ", "Wow.exe"]));
    }

    [Fact]
    public async Task Only_the_data_folders_leave_the_zip_and_replace_the_old_data()
    {
        var target = Path.Combine(_dir, "GameData", "wotlk", "core");
        Directory.CreateDirectory(Path.Combine(target, "maps"));
        File.WriteAllText(Path.Combine(target, "maps", "old.map"), "old");

        var zip = Zip(("pack/DBC/Map.dbc", "dbc"), ("pack/maps/0002035.map", "map"), ("pack/vmaps/0.vmtree", "vmap"),
                      ("pack/readme.txt", "no"), ("pack/tools/run.exe", "no"), ("pack/maps/../../escape.txt", "no"));
        await GameDataImporter.ImportZipAsync(zip, target, Quiet, CancellationToken.None);

        Assert.Equal("dbc", File.ReadAllText(Path.Combine(target, "dbc", "Map.dbc")));
        Assert.Equal("map", File.ReadAllText(Path.Combine(target, "maps", "0002035.map")));
        Assert.True(File.Exists(Path.Combine(target, "vmaps", "0.vmtree")));
        Assert.True(File.Exists(Path.Combine(target, ClientDataExtractor.SentinelFileName)));
        Assert.False(File.Exists(Path.Combine(target, "maps", "old.map")));
        Assert.False(File.Exists(Path.Combine(target, "readme.txt")));
        Assert.False(Directory.Exists(Path.Combine(target, "tools")));
        Assert.Empty(Directory.GetFiles(_dir, "escape.txt", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(target + ".import"));
        Assert.False(Directory.Exists(target + ".old"));
    }

    [Fact]
    public async Task A_zip_without_game_data_changes_nothing()
    {
        var target = Path.Combine(_dir, "GameData", "wotlk", "core");
        Directory.CreateDirectory(Path.Combine(target, "maps"));
        File.WriteAllText(Path.Combine(target, "maps", "old.map"), "old");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GameDataImporter.ImportZipAsync(Zip(("Wow.exe", "x"), ("Data/common.MPQ", "x")), target, Quiet, CancellationToken.None));
        Assert.Contains("dbc and maps", ex.Message);
        Assert.True(File.Exists(Path.Combine(target, "maps", "old.map")));

        var noZip = Path.Combine(_dir, "broken.zip");
        File.WriteAllText(noZip, "this is no zip");
        await Assert.ThrowsAsync<InvalidOperationException>(() => GameDataImporter.ImportZipAsync(noZip, target, Quiet, CancellationToken.None));
    }

    [Theory]
    [InlineData("http://example.com/data.zip")]
    [InlineData("ftp://example.com/data.zip")]
    [InlineData("https://user:secret@example.com/data.zip")]
    [InlineData("data.zip")]
    [InlineData("")]
    public void Only_plain_https_addresses_are_downloaded_from(string address) =>
        Assert.NotNull(GameDataImporter.CheckAddress(address, out _));

    [Fact]
    public void An_https_address_is_accepted()
    {
        Assert.Null(GameDataImporter.CheckAddress(" https://example.com/files/data.zip ", out var url));
        Assert.Equal("example.com", url!.Host);
    }
}
