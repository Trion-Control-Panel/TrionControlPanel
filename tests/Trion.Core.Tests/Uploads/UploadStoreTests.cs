using System.IO.Compression;
using Trion.Core.Services.Repack;
using Trion.Core.Services.Uploads;

namespace Trion.Core.Tests.Uploads;

public class UploadStoreTests
{
    private static async Task<string> UploadAsync(UploadStore store, byte[] content, string name = "client.zip")
    {
        var id = await store.CreateAsync(name, content.Length);
        var (accepted, received) = await store.AppendAsync(id, 0, new MemoryStream(content));
        Assert.True(accepted);
        Assert.Equal(content.Length, received);
        return id;
    }

    [Fact]
    public async Task Pieces_arrive_in_order_and_the_last_one_completes_it()
    {
        var store = new UploadStore();
        var id    = await store.CreateAsync("data.zip", 6);

        Assert.Equal((true, 3L), await store.AppendAsync(id, 0, new MemoryStream([1, 2, 3])));
        Assert.Null(await store.TakeAsync(id));

        // A piece sent again (after a lost answer) is not written twice: the caller hears where the file is
        Assert.Equal((false, 3L), await store.AppendAsync(id, 0, new MemoryStream([1, 2, 3])));

        Assert.Equal((true, 6L), await store.AppendAsync(id, 3, new MemoryStream([4, 5, 6])));
        var done = await store.TakeAsync(id);
        Assert.NotNull(done);
        Assert.Equal("data.zip", done.Value.Name);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, await File.ReadAllBytesAsync(done.Value.Path));
        store.Delete(id);
    }

    [Fact]
    public async Task More_than_announced_is_refused()
    {
        var store = new UploadStore();
        var id    = await store.CreateAsync("data.zip", 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(id, 0, new MemoryStream([1, 2, 3])));
        store.Delete(id);
    }

    [Theory]
    [InlineData("client.tar", 10)]
    [InlineData("client.zip", 0)]
    public async Task Only_a_zip_with_a_size_can_be_uploaded(string name, long size) =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => new UploadStore().CreateAsync(name, size));

    [Theory]
    [InlineData("World of Warcraft/Data/common.MPQ")]   // the whole client
    [InlineData("Data/common.MPQ")]                     // its Data folder
    [InlineData("common.MPQ")]                          // the MPQs alone
    [InlineData("wow/data/common.MPQ")]                 // a lower-case data folder
    public async Task An_uploaded_client_gets_a_Data_folder_with_its_MPQs(string entry)
    {
        var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = archive.CreateEntry(entry).Open()) w.Write([1, 2, 3]);
            var locale = Path.Combine(Path.GetDirectoryName(entry) ?? "", "enUS", "locale-enUS.MPQ").Replace('\\', '/');
            using (var l = archive.CreateEntry(locale).Open()) l.Write([4]);
        }
        var store   = new UploadStore();
        var library = new ClientLibrary(store);
        var id      = await UploadAsync(store, zip.ToArray());

        var client = await library.ImportClientAsync(id, "Test client 3.3.5a");
        try
        {
            Assert.True(File.Exists(Path.Combine(client.Path, "Data", "common.MPQ")));
            Assert.True(File.Exists(Path.Combine(client.Path, "Data", "enUS", "locale-enUS.MPQ")));
            Assert.Null(await store.TakeAsync(id));   // the upload is gone once it is unpacked
        }
        finally
        {
            library.RemoveClient(client.Name);
        }
    }

    [Fact]
    public async Task A_zip_without_MPQs_is_not_a_client()
    {
        var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var w = archive.CreateEntry("readme.txt").Open();
            w.Write([1]);
        }
        var store = new UploadStore();
        var id    = await UploadAsync(store, zip.ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ClientLibrary(store).ImportClientAsync(id, "nothing"));
        store.Delete(id);
    }
}
