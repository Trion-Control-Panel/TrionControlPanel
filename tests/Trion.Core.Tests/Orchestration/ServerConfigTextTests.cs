using Trion.Core.Agent;
using Trion.Plugins.Sdk.Orchestration;
using Xunit;

namespace Trion.Core.Tests.Orchestration;

/// <summary>Server Control's configuration editor: reading and changing a .conf, and which files it may touch.</summary>
public class ServerConfigTextTests
{
    private const string Conf = """
        ###############################################
        # AzerothCore World Server configuration file #
        ###############################################
        [worldserver]

        #
        #    RealmID
        #        Description: ID of the Realm using this config.
        #        Default:     1

        RealmID = 1

        #    DataDir
        #        Description: Data directory setting.
        DataDir = "."
        LoginDatabaseInfo = "127.0.0.1;3306;acore;acore;acore_auth"
        """;

    [Fact]
    public void Parse_reads_keys_values_section_and_the_comment_above_as_help()
    {
        var e = ServerConfigText.Parse(Conf);
        Assert.Equal(["RealmID", "DataDir", "LoginDatabaseInfo"], e.Select(x => x.Key));
        Assert.Equal("1", e[0].Value);
        Assert.False(e[0].Quoted);
        Assert.Equal("worldserver", e[0].Section);
        Assert.Contains("ID of the Realm", e[0].Help);
        Assert.DoesNotContain("####", e[0].Help);
        Assert.Equal(".", e[1].Value);
        Assert.True(e[1].Quoted);
        Assert.Equal("", e[2].Help);   // no comment right above it
    }

    [Fact]
    public void Set_changes_lines_in_place_keeps_quotes_and_appends_missing_keys()
    {
        var text = ServerConfigText.Set(Conf, new Dictionary<string, string>
        {
            ["RealmID"] = "2", ["DataDir"] = "/srv/data", ["Rate.XP.Kill"] = "3",
        });
        Assert.Contains("RealmID = 2", text);
        Assert.Contains("DataDir = \"/srv/data\"", text);
        Assert.EndsWith("Rate.XP.Kill = 3\n", text);
        Assert.Contains("#        Description: ID of the Realm using this config.", text);   // comments untouched
        Assert.Equal(ServerConfigText.Parse(Conf).Count + 1, ServerConfigText.Parse(text).Count);
    }

    [Fact]
    public void Set_keeps_windows_line_endings()
    {
        var text = ServerConfigText.Set("A = 1\r\nB = \"x\"\r\n", new Dictionary<string, string> { ["B"] = "y" });
        Assert.Equal("A = 1\r\nB = \"y\"\r\n", text);
    }

    [Theory]
    [InlineData("a\nb")]
    [InlineData("say \"hi\"")]
    public void Values_that_would_break_the_file_are_refused(string value)
    {
        Assert.NotNull(ServerConfigText.Problem(value));
        Assert.Throws<ArgumentException>(() => ServerConfigText.Set(Conf, new Dictionary<string, string> { ["RealmID"] = value }));
    }

    [Theory]
    [InlineData("configs/worldserver.conf", false, true)]
    [InlineData("etc/modules/playerbots.conf", false, true)]
    [InlineData("worldserver.conf", false, true)]
    [InlineData("etc/worldserver.conf.dist", false, false)]
    [InlineData("etc/worldserver.conf.dist", true, true)]
    [InlineData("../etc/worldserver.conf", true, false)]
    [InlineData("etc/../../x.conf", true, false)]
    [InlineData("/etc/passwd.conf", true, false)]
    [InlineData(".hidden/x.conf", true, false)]
    [InlineData("etc/world server.conf", true, false)]
    [InlineData("etc/worldserver.conf.bak", true, false)]
    [InlineData("etc/build.env", true, false)]
    public void Only_conf_files_inside_the_servers_folder(string path, bool allowDist, bool ok) =>
        Assert.Equal(ok, RepackBuildChecks.IsConfigPath(path, allowDist));
}
