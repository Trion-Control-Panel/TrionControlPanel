using Trion.Agent.Handlers;
using Trion.Core.Agent;
using Trion.Plugins.Sdk.Platform;
using Xunit;

namespace Trion.Agent.Tests.Handlers;

/// <summary>The repack builder accepts only checked values, and reads its state from the build log.</summary>
public sealed class RepackBuildHandlerTests
{
    private static RepackBuildSpec Spec(Func<RepackBuildSpec, RepackBuildSpec>? change = null)
    {
        var s = new RepackBuildSpec(
            "azerothcore", "https://github.com/azerothcore/azerothcore-wotlk.git", "master", "wotlk",
            [new("mod-ahbot", "https://github.com/azerothcore/mod-ah-bot.git")], null, null,
            "/var/lib/trion/repacks/build-my-realm-1a2b3c",
            "127.0.0.1", 3306, "tb_1a2b3c", "Abcdefghijklmnop1234",
            "tb_1a2b3c_auth", "tb_1a2b3c_world", "tb_1a2b3c_characters", "tb_1a2b3c_logs",
            "My Realm", 4);
        return change is null ? s : change(s);
    }

    [Fact]
    public void A_good_spec_passes() => Assert.Null(RepackBuildHandler.Validate("b-1a2b3c", Spec()));

    [Theory]
    [InlineData("https://github.com/me/my-fork.git")]
    [InlineData("https://git.example.org/team/azerothcore")]
    [InlineData("https://gitea.example.org:3000/me/core.git")]
    [InlineData("https://gitlab.com/group/sub/core.git")]
    public void Any_https_git_address_is_fine(string url) =>
        Assert.Null(RepackBuildHandler.Validate("b-1", Spec(s => s with { RepoUrl = url })));

    [Theory]
    [InlineData("http://github.com/a/b.git")]
    [InlineData("https://user:token@github.com/a/b.git")]
    [InlineData("https://github.com/a/b.git; rm -rf /")]
    [InlineData("git@github.com:a/b.git")]
    [InlineData("https://github.com/a/../b.git")]
    [InlineData("https://github.com/only-one")]
    [InlineData("file:///etc/passwd")]
    public void Other_addresses_are_refused(string url)
    {
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { RepoUrl = url })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Modules = [new("m", url)] })));
    }

    [Fact]
    public void Only_AzerothCore_takes_modules_and_only_CMaNGOS_a_database_repository()
    {
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "trinitycore" })));
        Assert.Null(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "trinitycore", Branch = "3.3.5", Modules = [] })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "cmangos", Modules = [] })));
        Assert.Null(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "cmangos", Modules = [], DbRepoUrl = "https://github.com/cmangos/wotlk-db.git" })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { DbRepoUrl = "https://github.com/cmangos/wotlk-db.git" })));
        Assert.Null(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "vmangos", Expansion = "classic", Modules = [] })));
        Assert.Null(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "other", Modules = [] })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "mangoszero" })));
    }

    [Theory]
    [InlineData("/home/wow/WoW 3.3.5a", true)]
    [InlineData("/srv/clients/wow-1.12", true)]
    [InlineData("relative/path", false)]
    [InlineData("/home/wow/../root", false)]
    [InlineData("/home/wow/\"quoted\"", false)]
    [InlineData("/home/wow/$HOME", false)]
    public void Client_folders_are_plain_full_paths(string path, bool ok)
    {
        var problem = RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "trinitycore", Modules = [], ClientPath = path }));
        Assert.Equal(ok, problem is null);
    }

    [Fact]
    public void Modules_go_into_folders_named_after_their_repositories()
    {
        // AzerothCore calls a module's loader after its folder: mod-ah-bot defines Addmod_ah_botScripts
        Assert.Equal("mod-ah-bot", RepackBuildChecks.RepoName("https://github.com/azerothcore/mod-ah-bot.git"));
        Assert.Equal("mod-eluna", RepackBuildChecks.RepoName("https://github.com/azerothcore/mod-eluna/"));
        Assert.Contains("dir=\"${dir%.git}\"", RepackBuildHandler.Script);
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Modules =
            [new("a", "https://github.com/one/mod-x.git"), new("b", "https://gitlab.com/two/mod-x")] })));
    }

    [Theory]
    [InlineData("SCRIPTS=dynamic", true)]
    [InlineData("CMAKE_BUILD_TYPE=Release", true)]
    [InlineData("WITH_WARNINGS=0", true)]
    [InlineData("CMAKE_CXX_FLAGS=-O2", true)]
    [InlineData("SOME_PATH=/opt/boost-1.84", true)]
    [InlineData("EMPTY=", true)]
    [InlineData("CMAKE_INSTALL_PREFIX=/usr", false)]
    [InlineData("NAME=two words", false)]
    [InlineData("NAME=\"quoted\"", false)]
    [InlineData("NAME=$(id)", false)]
    [InlineData("NAME=a;b", false)]
    [InlineData("-DNAME=1", false)]
    [InlineData("1NAME=1", false)]
    public void Build_options_are_plain_name_value_pairs(string option, bool ok) =>
        Assert.Equal(ok, RepackBuildHandler.Validate("b-1", Spec(s => s with { CmakeOptions = [option] })) is null);

    [Fact]
    public void Build_options_reach_cmake_as_arguments_after_the_defaults()
    {
        // Read line by line into an array: never through a shell; the install folder is set last, by Trion
        Assert.Contains("done < \"$TRION_WORK/cmake-options.txt\"", RepackBuildHandler.Script);
        Assert.Contains("args=(\"${common[@]}\" \"${defaults[@]}\" \"${user[@]}\" \"${extra[@]}\" -DCMAKE_INSTALL_PREFIX=\"$TRION_INSTALL\")", RepackBuildHandler.Script);
        Assert.DoesNotContain("eval", RepackBuildHandler.Script);
    }

    [Fact]
    public void Trion_downloads_no_game_data()
    {
        // The maps come from the user's own client or a zip they give, never from a download Trion picks
        Assert.DoesNotContain("client-data", RepackBuildHandler.Script);
        Assert.Contains("DATA_ZIP", RepackBuildHandler.Script);
    }

    [Theory]
    [InlineData("https://example.com/files/wow-335-data.zip")]
    [InlineData("/home/wow/data.zip")]
    public void A_map_data_zip_is_an_https_address_or_a_full_path(string zip) =>
        Assert.Null(RepackBuildHandler.Validate("b-1", Spec(s => s with { DataZip = zip, ClientPath = null })));

    [Theory]
    [InlineData("http://example.com/data.zip")]
    [InlineData("https://user:pw@example.com/data.zip")]
    [InlineData("https://example.com/data.zip?x=1")]
    [InlineData("/home/wow/../etc/data.zip")]
    [InlineData("/home/wow/data.tar")]
    [InlineData("data.zip")]
    public void A_bad_map_data_zip_is_refused(string zip) =>
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { DataZip = zip, ClientPath = null })));

    [Fact]
    public void Map_data_comes_from_a_client_or_a_zip_not_both() =>
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { DataZip = "/home/wow/data.zip", ClientPath = "/home/wow/client" })));

    [Theory]
    [InlineData("/var/lib/trion/repacks/../keys")]
    [InlineData("/var/lib/trion/repacks/A")]
    [InlineData("/etc")]
    [InlineData("/var/lib/trion/repacks/x/y")]
    public void The_install_folder_is_a_repack_folder_under_var_lib_trion(string dir) =>
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { InstallDir = dir })));

    [Fact]
    public void Values_that_reach_the_script_have_no_quotes_or_newlines()
    {
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { RealmName = "My \"Realm\"" })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { RealmName = "a\nb" })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { DbPassword = "short" })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { DbPassword = "has$dollar1234567890" })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Branch = "../x" })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { DbHost = "10.0.0.5" })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Expansion = "cata" })));
        Assert.NotNull(RepackBuildHandler.Validate("B_1", Spec()));
    }

    [Fact]
    public void The_environment_file_quotes_every_value()
    {
        var env = RepackBuildHandler.EnvironmentFile(Spec(s => s with { Kind = "trinitycore", ClientPath = "/home/wow/WoW 3.3.5a" }), "/var/lib/trion/builds/b-1");
        Assert.Contains("REALM_NAME=\"My Realm\"\n", env);
        Assert.Contains("TRION_KIND=\"trinitycore\"\n", env);
        Assert.Contains("CLIENT_PATH=\"/home/wow/WoW 3.3.5a\"\n", env);
        Assert.Contains("DB_REPO=\"\"\n", env);
        Assert.All(env.TrimEnd('\n').Split('\n'), line => Assert.Matches("^[A-Z_]+=\"[^\"\n]*\"$", line));
    }

    [Fact]
    public void The_unit_runs_as_the_games_user_in_a_sandbox()
    {
        var args = RepackBuildHandler.UnitArguments("trion-build-b-1", "/var/lib/trion/builds/b-1", "/var/lib/trion/builds/b-1/build.log");
        Assert.Contains("--uid=trion-games", args);
        Assert.Contains("--property=NoNewPrivileges=yes", args);
        Assert.Contains("--property=ProtectHome=read-only", args);
        Assert.Contains(args, a => a.StartsWith("--property=InaccessiblePaths=") && a.Contains("/run/trion") && a.Contains("agent-secrets.json"));
        Assert.DoesNotContain("--wait", args);
    }

    [Theory]
    [InlineData("##STEP clone\n##STEP compile\n[ 12%] Building\n[ 45%] Building\n", true, "running", "compile", 45)]
    [InlineData("##STEP data\n##WARN No WoW client folder given\n##STEP database\n##STEP done\n##RESULT ok\n", false, "succeeded", "done", null)]
    [InlineData("##STEP compile\n[ 45%] Building\nerror: boom\n##RESULT failed compile\n", false, "failed", "compile", 45)]
    [InlineData("##STEP clone\n", false, "failed", "clone", null)]
    public void State_comes_from_the_log(string log, bool running, string state, string? step, int? percent)
    {
        var (s, st, p) = RepackBuildHandler.ParseLog(log, running);
        Assert.Equal(state, s);
        Assert.Equal(step, st);
        Assert.Equal(percent, p);
    }

    [Fact]
    public void Build_tools_match_the_database_server()
    {
        var ubuntu = new LinuxDistro("ubuntu", "Ubuntu", "ubuntu", "noble", 24);
        Assert.Contains("libmysqlclient-dev", RepackBuildHandler.BuildPackages(ubuntu, mariaDb: false, oracleMySql: true, hasMySqlClient: true));
        Assert.Contains("libmariadb-dev", RepackBuildHandler.BuildPackages(ubuntu, mariaDb: true, oracleMySql: false, hasMySqlClient: true));
        Assert.Contains("p7zip-full", RepackBuildHandler.BuildPackages(ubuntu, false, true, true));
        Assert.Contains("mysql-client", RepackBuildHandler.BuildPackages(ubuntu, false, true, hasMySqlClient: false));
        Assert.DoesNotContain("mysql-client", RepackBuildHandler.BuildPackages(ubuntu, false, true, hasMySqlClient: true));
        var fedora = new LinuxDistro("fedora", "Fedora", "fedora", "", 41);
        Assert.Contains("mysql-community-devel", RepackBuildHandler.BuildPackages(fedora, mariaDb: false, oracleMySql: true, hasMySqlClient: true));
    }

    [Fact]
    public void The_script_has_a_recipe_for_every_core()
    {
        foreach (var kind in RepackBuildChecks.Kinds.Where(k => k != "other"))
            Assert.Contains($"{kind})", RepackBuildHandler.Script);
        Assert.Contains("--update-databases-only", RepackBuildHandler.Script);   // TrinityCore fills its databases
        Assert.Contains("InstallFullDB.sh -World", RepackBuildHandler.Script);     // CMaNGOS' world database
        Assert.Contains("./dbimport", RepackBuildHandler.Script);                  // AzerothCore
    }

    [Fact]
    public void AscEmu_builds_for_every_expansion_without_modules_or_a_hotfixes_database()
    {
        foreach (var expansion in new[] { "classic", "wotlk", "legion", "midnight" })
            Assert.Null(RepackBuildHandler.Validate("b-1", Spec(s => s with
            {
                Kind = "ascemu", RepoUrl = "https://github.com/AscEmu/AscEmu.git", Expansion = expansion, Modules = [],
            })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "ascemu" })));   // the spec's module
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "ascemu", Modules = [], HotfixDatabase = "tb_1a2b3c_hotfixes" })));

        var script = RepackBuildHandler.Script;
        Assert.Contains("ascemu)      defaults=(-DBUILD_WITH_WARNINGS=OFF)", script);
        Assert.Contains("_SUPPORTS_VERSION", script);                                // its compiler minimum
        Assert.Contains("cp \"$f\" \"$TRION_INSTALL/configs/\"", script);            // world.conf and logon.conf, which it does not install
        Assert.Contains("ae world.conf Realm1 ClientVersion \"$cv\"", script);        // the expansion
        Assert.Contains("OneDB/raw/master/world_base.zip", script);                  // its world database
        Assert.Contains("INSERT INTO realms", script);                               // no realmlist table
    }

    private static RepackBuildSpec Trinity(string expansion, string branch = "master") => Spec(s => s with
    {
        Kind = "trinitycore", RepoUrl = "https://github.com/TrinityCore/TrinityCore.git", Branch = branch,
        Expansion = expansion, Modules = [], HotfixDatabase = "tb_1a2b3c_hotfixes",
    });

    [Theory]
    [InlineData("wotlk", "3.3.5")]
    [InlineData("wotlk", "wotlk_classic")]
    [InlineData("cata", "cata_classic")]
    [InlineData("midnight", "master")]
    [InlineData("legion", "main")]   // ArgusCore
    public void TrinityCore_builds_every_branch_with_its_hotfixes_database(string expansion, string branch) =>
        Assert.Null(RepackBuildHandler.Validate("b-1", Trinity(expansion, branch)));

    [Fact]
    public void Only_TrinityCore_goes_past_WotLK_and_has_a_hotfixes_database()
    {
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Expansion = "legion" })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "vmangos", Expansion = "wotlk", Modules = [] })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { HotfixDatabase = "tb_1a2b3c_hotfixes" })));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Trinity("legion") with { HotfixDatabase = "bad name" }));
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Trinity("pandaria")));
        Assert.Contains("HOTFIX_DB=\"tb_1a2b3c_hotfixes\"\n", RepackBuildHandler.EnvironmentFile(Trinity("cata"), "/var/lib/trion/builds/b-1"));
        Assert.Contains("HOTFIX_DB=\"\"\n", RepackBuildHandler.EnvironmentFile(Spec(), "/var/lib/trion/builds/b-1"));
    }

    [Fact]
    public void TrinityCore_takes_the_databases_its_source_names()
    {
        var script = RepackBuildHandler.Script;
        Assert.Contains("revision_data.h.in.cmake", script);           // TDB_ / ADB_ named by the source
        Assert.Contains("$(ghrepo \"$CORE_REPO\") TrinityCore/TrinityCore", script);   // the fork's own release first
        Assert.DoesNotContain("TDB_full_world_335.*", script);         // no longer "the newest 3.3.5 TDB"
        Assert.Contains("HotfixDatabaseInfo", script);
        Assert.Contains("bnetserver.conf", script);
        Assert.Contains(".build.info", script);                        // CASC clients
        Assert.Contains("command -v mysqldump", script);               // InstallFullDB.sh wants the program, not its folder
    }

    private static RepackBuildSpec Custom(string[]? imports = null, string[]? values = null) => Spec(s => s with
    {
        Kind = "other", Modules = [], Expansion = "legion", HotfixDatabase = "tb_1a2b3c_hotfixes", SqlImports = imports, ConfigValues = values,
    });

    [Theory]
    [InlineData("auth|sql/base/auth_database.sql")]
    [InlineData("world|sql/updates/world")]
    [InlineData("hotfixes|https://github.com/me/core/releases/download/v1/hotfixes.sql.gz")]
    [InlineData("characters|https://example.org/db/characters.7z")]
    public void A_custom_core_takes_its_sql(string import) => Assert.Null(RepackBuildHandler.Validate("b-1", Custom([import])));

    [Theory]
    [InlineData("realm|sql/base/auth.sql")]                 // no such database
    [InlineData("auth|../../etc/shadow")]                    // outside the source
    [InlineData("auth|/etc/passwd")]                         // not relative
    [InlineData("auth|sql/x.sql;rm -rf /")]
    [InlineData("world|http://example.org/world.sql")]       // https only
    [InlineData("world|https://user@example.org/world.sql")] // no login
    [InlineData("world|https://example.org/world.exe")]
    [InlineData("auth|a|b")]
    public void Bad_sql_imports_are_refused(string import) => Assert.NotNull(RepackBuildHandler.Validate("b-1", Custom([import])));

    [Fact]
    public void Hotfixes_sql_needs_a_hotfixes_database() =>
        Assert.NotNull(RepackBuildHandler.Validate("b-1", Spec(s => s with { Kind = "cmangos", Modules = [], DbRepoUrl = "https://github.com/cmangos/wotlk-db.git", SqlImports = ["hotfixes|x.sql"] })));

    [Theory]
    [InlineData("worldserver.conf|WorldDatabaseInfo|{db:world}")]
    [InlineData("modules/playerbots.conf|AiPlayerbot.MinRandomBots|50")]
    [InlineData("mangosd.conf|Rate.XP.Kill|2.5")]
    [InlineData("worldserver.conf|Motd|Welcome to the realm!")]
    public void A_custom_core_takes_its_configuration(string value) => Assert.Null(RepackBuildHandler.Validate("b-1", Custom(values: [value])));

    [Theory]
    [InlineData("worldserver.conf|Motd|a\"b")]
    [InlineData("worldserver.conf|Motd|a&b")]
    [InlineData("worldserver.conf|Motd|a\\b")]
    [InlineData("worldserver.conf|Motd|$(id)")]
    [InlineData("../etc/x.conf|Key|1")]
    [InlineData("worldserver.ini|Key|1")]
    [InlineData("worldserver.conf|1Key|1")]
    [InlineData("worldserver.conf|Key")]
    public void Bad_configuration_values_are_refused(string value) => Assert.NotNull(RepackBuildHandler.Validate("b-1", Custom(values: [value])));

    [Fact]
    public void A_custom_core_may_take_map_data_and_writes_its_lists()
    {
        Assert.Null(RepackBuildHandler.Validate("b-1", Custom() with { ClientPath = "/home/wow/WoW" }));
        Assert.Contains("sql-imports.txt", RepackBuildHandler.Script);
        Assert.Contains("config-values.txt", RepackBuildHandler.Script);
        Assert.Contains("realpath -m \"$SRC/$source\"", RepackBuildHandler.Script);   // a path stays in the source
    }

    [Fact]
    public void Next_to_MariaDB_Ubuntu_builds_with_Oracles_client_library()
    {
        var ubuntu = new LinuxDistro("ubuntu", "Ubuntu", "ubuntu", "noble", 24);
        var debian = new LinuxDistro("debian", "Debian", "debian", "bookworm", 12);
        Assert.Contains("libmysqlclient-dev", RepackBuildHandler.BuildPackages(ubuntu, mariaDb: true, oracleMySql: false, hasMySqlClient: true, distroMySqlLib: true));
        Assert.DoesNotContain("libmariadb-dev-compat", RepackBuildHandler.BuildPackages(ubuntu, true, false, true, distroMySqlLib: true));
        Assert.Contains("libmariadb-dev", RepackBuildHandler.BuildPackages(debian, mariaDb: true, oracleMySql: false, hasMySqlClient: true));   // Debian has none
    }

    [Fact]
    public void The_script_takes_the_newest_tools_a_core_needs()
    {
        var script = RepackBuildHandler.Script;
        Assert.Contains("_EXPECTED_VERSION", script);                       // TrinityCore's own compiler minimum
        Assert.Contains("/opt/rh/gcc-toolset-", script);                    // RHEL's newer GCC
        Assert.Contains("(clang version |\\) )", script);                  // "clang version 18" and "gcc (...) 13"
        Assert.Contains("cmake_minimum_required", script);                  // a newer CMake when the system's is older
        Assert.Contains("SHA-256.txt", script);                             // checked
        Assert.Contains("mysql_ssl_mode", script);                          // AzerothCore and MariaDB's library: a clear stop
        Assert.Contains("for d in etc configs", script);                   // the core's own config folder (ArgusCore: configs)
        Assert.DoesNotContain("-DCONF_DIR", script);                       // never moved
        Assert.Equal(["clang-21", "clang-20", "clang-19"], RepackBuildHandler.NewerClangs);
    }
}
