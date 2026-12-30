using Trion.Core.Services.Repack;

namespace Trion.Core.Tests.Orchestration;

/// <summary>The Repack Builder's sizing and naming.</summary>
public sealed class LinuxRepackBuilderTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Theory]
    [InlineData(8, 8, 4)]     // memory-bound: a C++ compiler wants about 2 GB
    [InlineData(4, 32, 4)]    // core-bound
    [InlineData(2, 1, 1)]     // never fewer than one
    [InlineData(64, 256, 16)] // never more than sixteen
    public void Jobs_fit_cores_and_memory(int cores, int memoryGb, int expected) =>
        Assert.Equal(expected, LinuxRepackBuilder.Jobs(cores, memoryGb * Gb));

    [Theory]
    [InlineData("My Realm", "my-realm")]
    [InlineData("  Lich--King 3.3.5 ", "lich-king-3-3-5")]
    [InlineData("!!!", "repack")]
    [InlineData("A very long realm name that goes on", "a-very-long-realm-name-t")]
    public void Names_become_safe_folder_names(string name, string expected) =>
        Assert.Equal(expected, LinuxRepackBuilder.Safe(name));

    [Fact]
    public void TrinityCore_gets_a_hotfixes_database()
    {
        var now = DateTimeOffset.UtcNow;
        ServerConfig Server(string core) => new("s-1a2b3c", "R", core, "https://github.com/x/y.git", "master", "wotlk", [], null, null, [],
                                                 "build-r-1a2b3c", "/var/lib/trion/repacks/build-r-1a2b3c", "tb_1a2b3c", now, now);
        Assert.Equal("tb_1a2b3c_hotfixes", LinuxRepackBuilder.HotfixDatabase(Server("trinitycore")));
        Assert.Null(LinuxRepackBuilder.HotfixDatabase(Server("azerothcore")));
        Assert.Null(LinuxRepackBuilder.HotfixDatabase(Server("cmangos")));
        Assert.Equal("tb_1a2b3c_hotfixes", LinuxRepackBuilder.HotfixDatabase(Server("other")));   // a custom core may have one
    }
}
