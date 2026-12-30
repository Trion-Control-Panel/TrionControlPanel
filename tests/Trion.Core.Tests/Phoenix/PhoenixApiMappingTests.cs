using System.Text.Json;
using Trion.Core.Auth;
using Trion.Core.Constants;
using Trion.Core.Plugins;
using Trion.Core.Services.Repack;
using Xunit;

namespace Trion.Core.Tests.Phoenix;

/// <summary>Phoenix API v1's names and answers as Trion reads them (plans/phoenix-api.md).</summary>
public sealed class PhoenixApiMappingTests
{
    [Theory]
    // Phoenix calls a signed-in account without a supporter tier "account"; Trion and its modules say "free"
    [InlineData("account", "free")]
    [InlineData(null, "free")]
    [InlineData("guest", "guest")]
    [InlineData("support", "support")]
    [InlineData("legend", "legend")]
    public void Tiers_take_Trions_names(string? phoenix, string trion) =>
        Assert.Equal(trion, PhoenixIdentityService.LocalTier(phoenix));

    [Fact]
    public void Addresses_are_v1_paths_with_escaped_slugs()
    {
        Assert.Equal("https://p.test/api/v1/keys/guest", ApiEndpoints.Url("https://p.test/", ApiEndpoints.GuestKey));
        Assert.Equal("/api/v1/repacks/a%20b/download", ApiEndpoints.RepackDownload("a b"));
        Assert.Equal("/api/v1/modules/dashboard/download", ApiEndpoints.ModuleDownload("dashboard"));
        Assert.Equal("https://p.test/api/v1/trion/update?channel=beta&os=windows-setup",
            ApiEndpoints.WebUpdateUrl("https://p.test", "beta", "windows-setup"));
    }

    [Theory]
    [InlineData("cmangos", "classic", "https://github.com/cmangos/classic-db.git")]
    [InlineData("cmangos", "wotlk", "https://github.com/cmangos/wotlk-db.git")]
    [InlineData("cmangos", "cata", null)]
    [InlineData("azerothcore", "wotlk", null)]
    public void Cmangos_presets_get_their_world_database_repository(string kind, string expansion, string? repo) =>
        Assert.Equal(repo, LinuxRepackBuilder.CmangosDbRepo(kind, expansion));

    [Fact]
    public void The_store_reads_Phoenixs_module_list()
    {
        const string json = """
            {"channel":"stable","modules":[{"slug":"dashboard","name":"Dashboard","description":"d","author":"Trion",
             "min_tier":"guest","platforms":["linux"],"version":"1.2.0.3","channel":"stable","min_sdk":"2.6.0",
             "size":12345,"published_at":"2026-11-01T10:00:00+00:00","notes":null,"locked":false}]}
            """;
        var body = JsonSerializer.Deserialize<PluginStoreResponse>(json)!;
        var m = Assert.Single(body.Modules);
        Assert.Equal(("dashboard", "1.2.0.3", 12345L, "2.6.0"), (m.Slug, m.Version, m.FileSize, m.MinSdk));
        Assert.Equal(["linux"], m.Platforms!);
        Assert.False(m.Locked);
    }

    [Fact]
    public void The_repack_catalog_reads_snake_case_and_has_no_lasting_link()
    {
        const string json = """
            [{"slug":"wotlk-ac","name":"WotLK","emulator_id":"azerothcore","emulator_name":"AzerothCore","core_kind":"azerothcore",
              "expansion":"wotlk","access_type":"account","branch":"master","server_executable":"worldserver.exe",
              "auth_executable":"authserver.exe","version":"1.0.0.5","size":100,"built_at":null,"tester_version":null,
              "download_count":7,"locked":false}]
            """;
        var e = Assert.Single(JsonSerializer.Deserialize<List<RepackCatalogEntry>>(json)!);
        Assert.Equal(("azerothcore", "worldserver.exe", "1.0.0.5", 7), (e.EmulatorId, e.ServerExecutable, e.Version, e.DownloadCount));
        Assert.Null(e.DownloadUrl);   // set by RepackInstaller.GetCatalogAsync, never read from Phoenix
    }
}
