using System.Text.Json;
using Trion.Core.Services.Repack;

namespace Trion.Core.Tests.Repack;

/// <summary>The imports a repack's manifest asks for: only its own databases, only .sql files inside its folder.</summary>
public sealed class RepackDatabaseImporterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"trion-import-{Guid.NewGuid():N}");

    public RepackDatabaseImporterTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sql", "database"));
        File.WriteAllText(Path.Combine(_root, "sql", "database", "mangos.sql"), "SELECT 1;");
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "x");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* temp */ }
    }

    private static RepackManifest Manifest(string database, string file) => JsonSerializer.Deserialize<RepackManifest>($$"""
        {"authDatabase":"mangos_auth","worldDatabase":"mangos_world","charDatabase":"mangos_characters","extraDatabases":["mangos_logs"],
         "databaseSteps":[{"database":{{JsonSerializer.Serialize(database)}},"file":{{JsonSerializer.Serialize(file)}}}]}
        """)!;

    [Fact]
    public void The_configs_get_the_port_of_this_machines_mysql()
    {
        Directory.CreateDirectory(Path.Combine(_root, "configs"));
        var world = Path.Combine(_root, "configs", "worldserver.conf");
        var auth  = Path.Combine(_root, "authserver.conf");
        File.WriteAllLines(world,
        [
            "# LoginDatabaseInfo = \"127.0.0.1;3306;a;b;c\"",
            "LoginDatabaseInfo     = \"127.0.0.1;3306;acore;acore;acore_auth\"",
            "WorldDatabaseInfo     = \"127.0.0.1;3306;acore;acore;acore_world\"",
            "WorldServerPort = 8085",
        ]);
        File.WriteAllLines(auth, ["LoginDatabase.Info = \"127.0.0.1;3306;mangos;mangos;realmd\""]);
        // A module's own database (mod-playerbots), in configs/modules
        Directory.CreateDirectory(Path.Combine(_root, "configs", "modules"));
        var bots = Path.Combine(_root, "configs", "modules", "playerbots.conf");
        File.WriteAllLines(bots, ["PlayerbotsDatabaseInfo = \"127.0.0.1;3306;acore;acore;acore_playerbots\""]);
        var manifest = JsonSerializer.Deserialize<RepackManifest>("""{"dbPort":"3308","worldConf":"worldserver.conf","authConf":"authserver.conf"}""")!;

        Assert.Equal(3, RepackDatabaseImporter.PointServersAtMySql(manifest, _root));
        Assert.Equal(["PlayerbotsDatabaseInfo = \"127.0.0.1;3308;acore;acore;acore_playerbots\""], File.ReadAllLines(bots));
        Assert.Equal(
        [
            "# LoginDatabaseInfo = \"127.0.0.1;3306;a;b;c\"",
            "LoginDatabaseInfo     = \"127.0.0.1;3308;acore;acore;acore_auth\"",
            "WorldDatabaseInfo     = \"127.0.0.1;3308;acore;acore;acore_world\"",
            "WorldServerPort = 8085",
        ], File.ReadAllLines(world));
        Assert.Equal(["LoginDatabase.Info = \"127.0.0.1;3308;mangos;mangos;realmd\""], File.ReadAllLines(auth));
        // Nothing left to change the second time
        Assert.Equal(0, RepackDatabaseImporter.PointServersAtMySql(manifest, _root));
    }

    [Fact]
    public void An_empty_source_folder_becomes_the_servers_own_folder()
    {
        Directory.CreateDirectory(Path.Combine(_root, "configs"));
        var world = Path.Combine(_root, "configs", "worldserver.conf");
        string[] before = ["SourceDirectory = \"\"", "# SourceDirectory = \"\"", "DataDir = \"\""];
        File.WriteAllLines(world, before);

        // AzerothCore would read its database files from the build machine's folder
        var ac = JsonSerializer.Deserialize<RepackManifest>("""{"baseType":"azerothcore","dbPort":""}""")!;
        Assert.Equal(1, RepackDatabaseImporter.PointServersAtMySql(ac, _root));
        Assert.Equal(["SourceDirectory = \".\"", "# SourceDirectory = \"\"", "DataDir = \"\""], File.ReadAllLines(world));

        // A folder the user set stays, and so does a core that has no such setting
        File.WriteAllLines(world, ["SourceDirectory = \"D:/core\""]);
        Assert.Equal(0, RepackDatabaseImporter.PointServersAtMySql(ac, _root));
        File.WriteAllLines(world, before);
        var mangos = JsonSerializer.Deserialize<RepackManifest>("""{"baseType":"cmangos","dbPort":""}""")!;
        Assert.Equal(0, RepackDatabaseImporter.PointServersAtMySql(mangos, _root));
    }

    [Fact]
    public void A_step_of_the_package_is_accepted_with_its_full_path()
    {
        var steps = RepackDatabaseImporter.Check(Manifest("mangos_world", "sql/database/mangos.sql"), _root, out var problem);
        Assert.Null(problem);
        var step = Assert.Single(steps!);
        Assert.Equal("mangos_world", step.Database);
        Assert.Equal(Path.Combine(_root, "sql", "database", "mangos.sql"), step.FilePath);

        // The logs database is one of the manifest's too (extraDatabases)
        Assert.NotNull(RepackDatabaseImporter.Check(Manifest("mangos_logs", "sql/database/mangos.sql"), _root, out _));
    }

    [Theory]
    [InlineData("mysql", "sql/database/mangos.sql")]                 // not one of the repack's databases
    [InlineData("mangos_world`; DROP", "sql/database/mangos.sql")]
    [InlineData("mangos_world", "../outside.sql")]
    [InlineData("mangos_world", "sql/../../outside.sql")]
    [InlineData("mangos_world", "/etc/passwd.sql")]
    [InlineData("mangos_world", "notes.txt")]                        // not .sql
    [InlineData("mangos_world", "sql/database/missing.sql")]
    [InlineData("mangos_world", "")]
    public void Anything_else_is_refused(string database, string file)
    {
        Assert.Null(RepackDatabaseImporter.Check(Manifest(database, file), _root, out var problem));
        Assert.False(string.IsNullOrEmpty(problem));
    }

    [Fact]
    public void A_manifest_without_steps_needs_no_import()
    {
        var manifest = JsonSerializer.Deserialize<RepackManifest>("""{"worldDatabase":"acore_world"}""")!;
        Assert.Empty(manifest.DatabaseSteps);
        Assert.Empty(RepackDatabaseImporter.Check(manifest, _root, out var problem)!);
        Assert.Null(problem);
    }

    [Fact]
    public void Updates_are_checked_like_imports_and_keep_their_guard()
    {
        var manifest = JsonSerializer.Deserialize<RepackManifest>("""
            {"authDatabase":"mangos_auth","worldDatabase":"mangos_world","charDatabase":"mangos_characters",
             "databaseUpdates":[{"database":"mangos_world","file":"sql/database/mangos.sql","guarded":true},
                                {"database":"mangos_auth","file":"sql/database/mangos.sql"}]}
            """)!;
        var steps = RepackDatabaseImporter.Check(manifest, manifest.DatabaseUpdates, _root, out var problem);
        Assert.Null(problem);
        Assert.Equal([true, false], steps!.Select(s => s.Guarded));
        Assert.Empty(manifest.DatabaseSteps);   // updates are not imports

        var outside = JsonSerializer.Deserialize<RepackManifest>("""
            {"worldDatabase":"mangos_world","databaseUpdates":[{"database":"mangos_world","file":"../x.sql"}]}
            """)!;
        Assert.Null(RepackDatabaseImporter.Check(outside, outside.DatabaseUpdates, _root, out problem));
        Assert.NotNull(problem);
    }

    [Theory]
    [InlineData("ERROR 1054 (42S22) at line 1: Unknown column 'required_z2780_01_mangos_x' in 'db_version'", true)]
    [InlineData("ERROR 1054 (42S22) at line 9: Unknown column 'guid' in 'field list'", false)]
    [InlineData("ERROR 1146 (42S02) at line 1: Table 'mangos_world.db_version' doesn't exist", false)]
    public void Only_CMaNGOS_guard_counts_as_applied_before(string error, bool guard) =>
        Assert.Equal(guard, RepackDatabaseImporter.IsGuardRefusal(error));
}
