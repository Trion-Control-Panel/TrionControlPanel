using System.Text;
using Trion.Core.Database.Accounts;
using Trion.Core.Infrastructure;
using Trion.Core.Services.Phoenix;
using Xunit;

namespace Trion.Core.Tests.GameSite;

/// <summary>
/// What the host keeps of the players' website, which is a module's now: the password formats of the cores
/// (against values worked out with an independent implementation: SHA-1 and modular exponentiation in Python,
/// x = SHA1(salt || SHA1("TEST:SECRET1"))), the check of an ad's picture, and the lines that put a module's
/// site behind nginx.
/// </summary>
public sealed class GameSiteTests
{
    private static readonly byte[] Salt = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

    [Fact]
    public void AzerothCore_verifier_is_the_clients()
    {
        var v = Srp6.LegacySha1.CreateVerifier("TEST", "SECRET1", Salt);
        Assert.Equal("270DA85A490E079CAA981BFB034C81EBC9DFBD9ADB585C1B60D345FBFAADB233", Convert.ToHexString(v));
        // Small letters give the same account: the game does not tell them apart
        Assert.Equal(v, Srp6.LegacySha1.CreateVerifier("test", "secret1", Salt));
    }

    [Fact]
    public void Verifier_always_fits_the_binary_32_column()
    {
        for (var i = 0; i < 200; i++)
            Assert.Equal(32, Srp6.LegacySha1.CreateVerifier("PLAYER" + i, "password", Srp6.GenerateSalt()).Length);
    }

    [Fact]
    public void Cataclysm_verifier_reads_x_the_other_way_round()
    {
        Assert.Equal("B3255E080E732E1C98E396B4B3F3BEC5D165E3B83CBE965F0B4F28D7DB4BFA5B",
            Convert.ToHexString(Srp6.GruntSRP6.CalculateVerifier("TEST", "SECRET1", Salt)));
    }

    [Fact]
    public void CMaNGOS_keeps_salt_and_verifier_as_hex_numbers()
    {
        // The salt 01 02 .. 20 as the login server sends it is the number 20 1F .. 01
        const string s = "201F1E1D1C1B1A191817161514131211100F0E0D0C0B0A090807060504030201";
        Assert.Equal("33B2ADFAFB45D3601B5C58DB9ABDDFC9EB814C03FB1B98AA9C070E495AA80D27", Srp6.CMaNGos.CalculateVerifierHex("TEST", "SECRET1", s));
    }

    [Fact]
    public void CMaNGOS_new_account_checks_out_with_its_own_salt()
    {
        var (salt, verifier) = Srp6.CMaNGos.MakeRegistrationData("Player", "hunter22");
        Assert.Equal(64, salt.Length);
        Assert.Equal(64, verifier.Length);
        Assert.NotEqual("00", salt[..2]);
        Assert.True(Srp6.CMaNGos.SameNumber(verifier, Srp6.CMaNGos.CalculateVerifierHex("PLAYER", "HUNTER22", salt)));
        Assert.False(Srp6.CMaNGos.SameNumber(verifier, Srp6.CMaNGos.CalculateVerifierHex("PLAYER", "hunter23", salt)));
    }

    [Theory]
    [InlineData("0ABC", "abc", true)]     // the server writes numbers without leading zeros
    [InlineData("ABC", "ABD", false)]
    [InlineData("xyz", "xyz", false)]     // not a number
    public void CMaNGOS_compares_numbers_not_text(string a, string b, bool same) =>
        Assert.Equal(same, Srp6.CMaNGos.SameNumber(a, b));

    // -- Ads --------------------------------------------------------------------------------------

    [Fact]
    public void Only_real_pictures_are_served_as_a_banner()
    {
        Assert.Equal("image/png", PhoenixContentService.ImageType([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49]));
        Assert.Equal("image/jpeg", PhoenixContentService.ImageType([0xFF, 0xD8, 0xFF, 0xE0, 0, 16]));
        Assert.Equal("image/gif", PhoenixContentService.ImageType("GIF89a...."u8));
        Assert.Equal("image/webp", PhoenixContentService.ImageType("RIFF\0\0\0\0WEBPVP8 "u8));
        Assert.Null(PhoenixContentService.ImageType("<svg xmlns='http://www.w3.org/2000/svg'><script>alert(1)</script></svg>"u8));
        Assert.Null(PhoenixContentService.ImageType("<html><script>alert(1)</script></html>"u8));
        Assert.Null(PhoenixContentService.ImageType([]));
    }

    // -- Behind nginx --------------------------------------------------------------------------

    [Theory]
    [InlineData("http://127.0.0.1:57001", true)]
    [InlineData("https://127.0.0.1:56999", true)]
    [InlineData("http://example.com:80", false)]             // only this machine
    [InlineData("http://127.0.0.1:57001/;\n}", false)]
    [InlineData("http://127.0.0.1:57001;", false)]
    [InlineData(null, false)]
    public void Only_a_loopback_address_reaches_nginx(string? upstream, bool ok) =>
        Assert.Equal(ok, GameSiteProxy.IsUpstream(upstream));

    [Theory]
    [InlineData("/gamesite", true)]
    [InlineData("/my-site-2", true)]
    [InlineData("/a", true)]
    [InlineData("/abcdefghijklmnopqrstuvwxyz1234", true)]     // 30
    [InlineData("/abcdefghijklmnopqrstuvwxyz12345", false)]   // 31
    [InlineData("gamesite", false)]
    [InlineData("/", false)]
    [InlineData("", false)]
    [InlineData("/GameSite", false)]
    [InlineData("/game/site", false)]
    [InlineData("/game site", false)]
    [InlineData("/site;", false)]
    [InlineData("/site$1", false)]
    [InlineData("/site\n", false)]
    [InlineData(null, false)]
    public void Only_a_plain_prefix_reaches_nginx(string? prefix, bool ok) =>
        Assert.Equal(ok, GameSiteProxy.IsPrefix(prefix));

    [Fact]
    public void The_site_is_handed_to_Trion_with_the_key_and_the_visitors_address()
    {
        var key  = new string('a', 48);
        var conf = GameSiteProxy.Locations("http://127.0.0.1:57001", key, "/players", "    ");
        Assert.Contains("try_files $uri @trion_gamesite;", conf);
        Assert.Contains("rewrite ^(.*)$ /players$1 break;", conf);
        Assert.Contains("proxy_pass http://127.0.0.1:57001;", conf);
        Assert.Contains($"proxy_set_header X-Trion-Site-Key {key};", conf);
        Assert.Contains("proxy_set_header X-Real-IP $remote_addr;", conf);
        Assert.Throws<ArgumentException>(() => GameSiteProxy.Locations("http://127.0.0.1:57001", "key; }", "/players", "    "));
        Assert.Throws<ArgumentException>(() => GameSiteProxy.Locations("http://127.0.0.1:57001", key, "/players; }", "    "));
    }

    [Fact]
    public void The_site_is_off_until_its_values_are_there()
    {
        const string upstream = "http://127.0.0.1:57001";
        var key = new string('b', 32);
        Assert.False(new InfraTuning { GameSite = true }.GameSiteReady);
        Assert.False(new InfraTuning { GameSite = false, GameSiteUpstream = upstream, GameSiteKey = key, GameSitePrefix = "/gamesite" }.GameSiteReady);
        Assert.True(new InfraTuning { GameSite = true, GameSiteUpstream = upstream, GameSiteKey = key, GameSitePrefix = "/players" }.GameSiteReady);
        Assert.False(new InfraTuning { GameSite = true, GameSiteUpstream = upstream, GameSiteKey = key, GameSitePrefix = "/Players/" }.GameSiteReady);
    }

    [Fact]
    public void A_site_switched_on_before_the_prefix_was_a_setting_keeps_gamesite()
    {
        var t = new InfraTuning { GameSite = true, GameSiteUpstream = "http://127.0.0.1:57001", GameSiteKey = new string('b', 32) };
        Assert.True(t.GameSiteReady);
        Assert.Equal("/gamesite", t.GameSiteActivePrefix);
    }
}
