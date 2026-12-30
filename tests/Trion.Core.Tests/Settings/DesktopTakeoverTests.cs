using System.Text.Json;
using Microsoft.Data.Sqlite;
using Trion.Core.Infrastructure;
using Trion.Core.Services.Repack;
using Trion.Core.Setup;

namespace Trion.Core.Tests.Settings;

/// <summary>An old Trion Desktop install, as its setup left it, taken over by Trion Control Panel's setup wizard.</summary>
public class DesktopTakeoverTests : IDisposable
{
    private readonly string _root    = Directory.CreateTempSubdirectory("trion-takeover-").FullName;
    private string Desktop => Path.Combine(_root, "AppData", "Trion");
    private string App     => Path.Combine(_root, "Program Files", "Trion");
    // Trion starts .exe servers on Windows only; elsewhere a server is the bare name (InstalledRepackStore.FindExecutable)
    private static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : "";

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch (IOException) { } }

    /// <summary>Settings.db as Trion Desktop wrote it: one AppConfig row with the whole settings object as JSON.</summary>
    private void DesktopWith(object settings)
    {
        Directory.CreateDirectory(Desktop);
        File.WriteAllText(Path.Combine(Desktop, "Trion.Desktop.exe"), "");
        using var conn = new SqliteConnection($"Data Source={Path.Combine(Desktop, "Settings.db")};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE AppConfig (Id INTEGER PRIMARY KEY CHECK (Id = 1), Data TEXT NOT NULL); INSERT INTO AppConfig VALUES (1, $d)";
        cmd.Parameters.AddWithValue("$d", JsonSerializer.Serialize(settings));
        cmd.ExecuteNonQuery();
    }

    private string File_(string relative, string content = "x")
    {
        var path = Path.Combine(Desktop, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private object Typical(string client) => new
    {
        MySqlAdminPassword = "rootpw",
        RepackInstalled    = new Dictionary<string, bool>   { ["spp-wotlk"] = true, ["gone"] = true, ["off"] = false },
        RepackInstallPaths = new Dictionary<string, string> { ["spp-wotlk"] = Path.Combine(Desktop, "servers", "spp-wotlk"), ["gone"] = Path.Combine(Desktop, "servers", "gone") },
        RepackVersion      = new Dictionary<string, string> { ["spp-wotlk"] = "1.2.3" },
        RepackEnabled      = new Dictionary<string, bool>   { ["spp-wotlk"] = true },
        GameClientPaths    = new Dictionary<string, string> { ["wotlk"] = client, ["tbc"] = Path.Combine(_root, "missing") },
        DDNSServiceName    = "DuckDNS", DDNSDomain = "myrealm", DDNSUsername = "N/A", DDNSPassword = "token123",
        DDNSInterval       = 600, DDNSRunOnStartup = true,
        WebServerPort      = 8080, EnableHttps = true, HttpsPort = 8443,
    };

    private void TypicalFiles()
    {
        File_(@"database/bin/mysqld.exe");
        File_(@"database/data/ibdata1");
        File_("servers/spp-wotlk/worldserver" + Exe);
        File_("servers/spp-wotlk/authserver" + Exe);
        File_(@"servers/spp-wotlk/repack-manifest.json", """{"emulatorId":"ac-wotlk","baseType":"AzerothCore","expansion":"wotlk"}""");
        File_(@"servers/spp-wotlk/configs/worldserver.conf",
              $"DataDir = \"{Path.Combine(Desktop, "GameData", "wotlk", "ac-wotlk")}\"\nLogsDir = \"{Path.Combine(Desktop, "servers", "spp-wotlk", "logs").Replace('\\', '/')}\"\n");
        File_(@"GameData/wotlk/ac-wotlk/maps/0000000.map");
        File_(@"webserver/www/index.php", "<?php");
    }

    [Fact]
    public void Reads_what_the_old_install_has()
    {
        var client = Directory.CreateDirectory(Path.Combine(_root, "WoW")).FullName;
        DesktopWith(Typical(client));
        TypicalFiles();

        var plan = DesktopTakeover.Read(Desktop, App, App);

        Assert.True(plan.MySql is { Usable: true, AdminPassword: "rootpw", AdminUser: "root" });
        var repack = Assert.Single(plan.Repacks);   // "gone" has no folder, "off" is not installed
        Assert.Equal(("spp-wotlk", "1.2.3", true, true), (repack.Slug, repack.Version, repack.Enabled, repack.Usable));
        Assert.Equal("ac-wotlk", repack.Manifest?.EmulatorId);
        Assert.Equal(("wotlk", "ac-wotlk"), (Assert.Single(plan.GameData).Expansion, plan.GameData[0].Core));
        Assert.Equal(client, Assert.Single(plan.GameClients).Value);   // the tbc folder does not exist
        Assert.True(plan.Ddns is { Service: "DuckDNS", Hostname: "myrealm", Username: "", Password: "token123", IntervalMinutes: 10, Enabled: true });
        Assert.True(plan.Website is { Files: 1, Port: 8080, Https: true, HttpsPort: 8443 });
    }

    [Fact]
    public void Nothing_is_offered_twice_when_Trion_already_has_it()
    {
        DesktopWith(Typical(_root));
        TypicalFiles();
        Directory.CreateDirectory(Path.Combine(App, "database", "data"));
        Directory.CreateDirectory(Path.Combine(App, "repacks", "spp-wotlk"));
        Directory.CreateDirectory(Path.Combine(App, "GameData", "wotlk", "ac-wotlk"));

        var plan = DesktopTakeover.Read(Desktop, App, App);

        Assert.False(plan.MySql!.Usable);
        Assert.False(plan.Repacks[0].Usable);
        Assert.False(plan.GameData[0].Usable);
    }

    [Fact]
    public async Task Moves_and_registers_what_was_chosen()
    {
        var client = Directory.CreateDirectory(Path.Combine(_root, "WoW")).FullName;
        DesktopWith(Typical(client));
        TypicalFiles();
        var plan  = DesktopTakeover.Read(Desktop, App, App);
        var infra = new Infra();
        var added = new List<InstalledRepack>();
        string? chosen = null;
        var clients = new Dictionary<string, string>();
        DesktopTakeover.DdnsFound? ddns = null;

        var report = await DesktopTakeover.ApplyAsync(plan,
            new DesktopTakeover.Choices(true, new HashSet<string> { "spp-wotlk" }, true, true, true, true),
            new DesktopTakeover.Targets(App, App, infra,
                r => { added.Add(r); return Task.CompletedTask; },
                s => { chosen = s; return Task.CompletedTask; },
                (e, p) => { clients[e] = p; return Task.CompletedTask; },
                d => { ddns = d; return Task.CompletedTask; }));

        // MySQL moved into the program folder and registered as Trion's own, with Desktop's root password
        Assert.True(File.Exists(Path.Combine(App, "database", "data", "ibdata1")));
        Assert.False(Directory.Exists(Path.Combine(Desktop, "database")));
        Assert.True(infra.DBInstalled);
        Assert.Equal(Path.Combine(App, "database", "bin", "mysqld.exe"), infra.DBExeLoc);
        Assert.Equal("rootpw", infra.MySqlAdminPassword);
        Assert.Equal(1, infra.Saves > 0 ? 1 : 0);

        // The repack: moved, registered with its programs, chosen, its configs pointed at the new folders
        var target = Path.Combine(App, "repacks", "spp-wotlk");
        var repack = Assert.Single(added);
        Assert.Equal((target, "ac-wotlk", "wotlk", "1.2.3", "Spp Wotlk"),
                     (repack.InstallDirectory, repack.EmulatorId, repack.Expansion, repack.Version, repack.Name));
        Assert.Equal(Path.Combine(target, "worldserver" + Exe), repack.WorldExecutable);
        Assert.Equal(Path.Combine(target, "authserver" + Exe), repack.AuthExecutable);
        Assert.Equal("spp-wotlk", chosen);
        var conf = File.ReadAllText(Path.Combine(target, "configs", "worldserver.conf"));
        Assert.Contains(Path.Combine(App, "GameData", "wotlk", "ac-wotlk"), conf);
        Assert.Contains(Path.Combine(target, "logs").Replace('\\', '/'), conf);
        Assert.DoesNotContain(Desktop, conf);

        // Game data, client, DDNS, website
        Assert.True(File.Exists(Path.Combine(App, "GameData", "wotlk", "ac-wotlk", "maps", "0000000.map")));
        Assert.Equal(client, clients["wotlk"]);
        Assert.Equal("myrealm", ddns?.Hostname);
        Assert.True(File.Exists(Path.Combine(App, "webserver", "www", "index.php")));
        Assert.True(File.Exists(Path.Combine(Desktop, "webserver", "www", "index.php")));   // copied, not moved
        Assert.Equal((8080, true, 8443), (infra.WebServerPort, infra.EnableHttps, infra.HttpsPort));
        Assert.Contains(report, l => l.StartsWith("Repack Spp Wotlk taken over"));
    }

    [Fact]
    public async Task What_is_unticked_stays_where_it_is()
    {
        DesktopWith(Typical(_root));
        TypicalFiles();
        var plan  = DesktopTakeover.Read(Desktop, App, App);
        var infra = new Infra();

        var report = await DesktopTakeover.ApplyAsync(plan, new DesktopTakeover.Choices(false, new HashSet<string>(), false, false, false, false),
            new DesktopTakeover.Targets(App, App, infra, _ => throw new Exception("no repack"), _ => throw new Exception("no choice"),
                (_, _) => throw new Exception("no client"), _ => throw new Exception("no ddns")));

        Assert.Empty(report);
        Assert.True(Directory.Exists(Path.Combine(Desktop, "database", "data")));
        Assert.True(Directory.Exists(Path.Combine(Desktop, "servers", "spp-wotlk")));
        Assert.False(infra.DBInstalled);
        Assert.Equal(0, infra.Saves);
    }

    [Fact]
    public void The_installers_note_is_read_once_then_closed()
    {
        DesktopWith(new { });
        Directory.CreateDirectory(App);
        Assert.Null(DesktopTakeover.FoundDirectory(App));

        File.WriteAllText(Path.Combine(App, DesktopTakeover.MarkerFile), JsonSerializer.Serialize(new { path = Desktop }));
        Assert.Equal(Path.GetFullPath(Desktop), DesktopTakeover.FoundDirectory(App));
        Assert.True(DesktopTakeover.Read(Desktop, App, App).IsEmpty);

        DesktopTakeover.Close(App, ["Skipped: started fresh."]);
        Assert.Null(DesktopTakeover.FoundDirectory(App));
        Assert.Contains("Skipped", File.ReadAllText(Path.Combine(App, DesktopTakeover.DoneFile)));
    }

    [Fact]
    public void A_note_pointing_at_a_folder_without_Trion_Desktop_is_ignored()
    {
        Directory.CreateDirectory(App);
        File.WriteAllText(Path.Combine(App, DesktopTakeover.MarkerFile), JsonSerializer.Serialize(new { path = Path.Combine(_root, "elsewhere") }));
        Assert.Null(DesktopTakeover.FoundDirectory(App));
    }

    private sealed class Infra : IInfraSettings
    {
        public int    Saves;
        public bool   ConsoleHide          { get; set; }
        public bool   ServerCrashDetection { get; set; }
        public bool   DBInstalled          { get; set; }
        public string DBLocation           { get; set; } = "";
        public string DBWorkingDir         { get; set; } = "";
        public string DBExeLoc             { get; set; } = "";
        public string DBExeName            { get; set; } = "";
        public string MySqlAdminPassword   { get; set; } = "";
        public bool   WebServerInstalled   { get; set; }
        public string WebServerLocation    { get; set; } = "";
        public int    WebServerPort        { get; set; }
        public bool   EnableHttps          { get; set; }
        public int    HttpsPort            { get; set; }
        public string SslCertPath          { get; set; } = "";
        public string SslKeyPath           { get; set; } = "";
        public void   Save() => Saves++;
    }
}
