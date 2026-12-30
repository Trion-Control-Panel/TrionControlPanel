using Trion.Agent.Security;
using Xunit;

namespace Trion.Agent.Tests.Security;

public sealed class CommandAllowlistTests
{
    private readonly CommandAllowlist _sut = new();

    // -- Emulator executables --------------------------------------------------

    [Theory]
    [InlineData("/opt/trinitycore/worldserver",     new string[0])]
    [InlineData("/opt/trinitycore/authserver",      new string[0])]
    [InlineData("/opt/mangos/mangosd",              new string[0])]
    [InlineData("/opt/mangos/realmd",               new string[0])]
    [InlineData("/opt/ascemu/world",                new string[0])]
    [InlineData("/opt/ascemu/logon",                new string[0])]
    public void KnownEmulatorExecutable_IsPermitted(string path, string[] args)
        => Assert.True(_sut.IsPermitted(path, args));

    // Windows paths are only paths on Windows: elsewhere "C:\TC\worldserver.exe" is a relative file name
    [Theory]
    [InlineData(@"C:\TC\worldserver.exe")]
    [InlineData(@"C:\TC\authserver.exe")]
    public void KnownEmulatorExecutable_OnWindows_IsPermitted(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(_sut.IsPermitted(path, []));
    }

    [Fact]
    public void UnknownExecutable_IsRejected()
        => Assert.False(_sut.IsPermitted("/usr/bin/bash", []));

    [Fact]
    public void RelativePath_IsRejected()
        => Assert.False(_sut.IsPermitted("worldserver", []));

    // -- Shell metacharacters --------------------------------------------------

    [Theory]
    [InlineData("/opt/trinitycore/worldserver", new[] { "; rm -rf /" })]
    [InlineData("/opt/trinitycore/worldserver", new[] { "$(evil)" })]
    [InlineData("/opt/trinitycore/worldserver", new[] { "arg | cat /etc/passwd" })]
    [InlineData("/opt/trinitycore/worldserver", new[] { "arg & whoami" })]
    public void MetacharactersInArguments_AreRejected(string path, string[] args)
        => Assert.False(_sut.IsPermitted(path, args));

    // -- systemctl (Linux) ----------------------------------------------------
    // [InlineData] cannot pass a string[] as the sole argument (CS0182);
    // use [MemberData] with TheoryData<string[]> instead.

    public static TheoryData<string[]> ValidSystemctlArgs => new()
    {
        { new[] { "start",   "nginx"                       } },
        { new[] { "stop",    "trion-server-world-abc123"   } },
        { new[] { "restart", "php8.3-fpm"                  } },
        { new[] { "status",  "mysql"                       } },
        { new[] { "restart", "mariadb.service"             } },
    };

    [Theory]
    [MemberData(nameof(ValidSystemctlArgs))]
    public void SystemctlWithValidArgs_IsPermitted(string[] args)
        => Assert.True(_sut.IsPermitted("/usr/bin/systemctl", args));

    public static TheoryData<string[]> InvalidSystemctlArgs => new()
    {
        { new[] { "enable",  "worldserver"      } },  // not in allowlist
        { new[] { "start",   "../../etc/passwd" } },  // path traversal in service name
        { new[] { "start",   "name with spaces" } },  // fails service name regex
        { new[] { "start",   "--no-block", "nginx" } },  // no flags
        { new[] { "start",   "nginx", "extra"      } },  // nothing after the name
        { new[] { "stop",    "ssh"                 } },  // not a service Trion manages
        { new[] { "restart", "trion-agent"         } },  // never itself
        { new[] { "restart", "trion-web"           } },
        { new[] { "start",   "nginx\n"             } },  // a trailing line break is not part of a name
        { new[] { "start"                          } },
    };

    [Theory]
    [MemberData(nameof(InvalidSystemctlArgs))]
    public void SystemctlWithInvalidArgs_IsRejected(string[] args)
        => Assert.False(_sut.IsPermitted("/usr/bin/systemctl", args));

    // -- Client data extraction tools ------------------------------------------

    [Theory]
    [InlineData("/opt/trinitycore/tools/ad",                new string[0])]
    [InlineData("/opt/trinitycore/tools/vmap4extractor",    new string[0])]
    [InlineData("/opt/trinitycore/tools/mmaps_generator",   new string[0])]
    public void ExtractionTools_ArePermitted(string path, string[] args)
        => Assert.True(_sut.IsPermitted(path, args));

    [Theory]
    [InlineData(@"C:\TC\tools\ad.exe")]
    [InlineData(@"C:\TC\tools\vmap4extractor.exe")]
    [InlineData(@"C:\TC\tools\mmaps_generator.exe")]
    public void ExtractionTools_OnWindows_ArePermitted(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(_sut.IsPermitted(path, []));
    }

    // -- git clone / fetch (URL allowlist) ------------------------------------

    public static TheoryData<string[]> ValidGitArgs => new()
    {
        { new[] { "clone", "https://github.com/TrinityCore/TrinityCore.git",        "/opt/tc" } },
        { new[] { "clone", "https://github.com/azerothcore/azerothcore-wotlk.git",  "/opt/ac" } },
        { new[] { "clone", "https://github.com/cmangos/mangos-wotlk.git",           "/opt/cm" } },
        { new[] { "fetch", "https://github.com/TrinityCore/TrinityCore.git" } },
        { new[] { "fetch" } },  // bare fetch (no remote specified)
    };

    [Theory]
    [MemberData(nameof(ValidGitArgs))]
    public void Git_IsNoLongerPermitted(string[] args)   // builds go through the typed repack_build command
        => Assert.False(_sut.IsPermitted("/usr/bin/git", args));

    [Fact]
    public void GitFetch_WithUploadPack_IsRejected()
        => Assert.False(_sut.IsPermitted("/usr/bin/git", ["fetch", "--upload-pack=/var/lib/trion/x.sh", "/var/lib/trion/any"]));

    public static TheoryData<string[]> InvalidGitArgs => new()
    {
        { new[] { "clone", "https://evil.example.com/malware.git" } },   // unknown URL
        { new[] { "push",  "https://github.com/TrinityCore/TrinityCore.git" } }, // push forbidden
        { new[] { "clone" } },                                             // missing URL
    };

    [Theory]
    [MemberData(nameof(InvalidGitArgs))]
    public void GitWithDisallowedArgs_IsRejected(string[] args)
        => Assert.False(_sut.IsPermitted("/usr/bin/git", args));

    [Fact]
    public void UnknownGitExecutable_IsRejected()
        => Assert.False(_sut.IsPermitted("/usr/bin/git-wrapper",
            ["clone", "https://github.com/TrinityCore/TrinityCore.git"]));

    // -- apt-get / dnf package installation -----------------------------------

    [Theory]
    [InlineData("/usr/bin/apt-get", new[] { "install", "-y", "mysql-server" })]
    [InlineData("/usr/bin/apt-get", new[] { "install", "nginx" })]
    [InlineData("/usr/bin/dnf",     new[] { "install", "-y", "mysql-server" })]
    [InlineData("/usr/bin/dnf",     new[] { "install", "nginx" })]
    public void PackageManager_IsNoLongerPermitted(string path, string[] args)   // packages go through the typed package command
        => Assert.False(_sut.IsPermitted(path, args));

    [Theory]
    [InlineData("/usr/bin/apt-get", new[] { "remove",  "mysql-server" })]  // remove not allowed
    [InlineData("/usr/bin/apt-get", new[] { "install"                 })]  // no package
    public void PackageManager_InvalidCommand_IsRejected(string path, string[] args)
        => Assert.False(_sut.IsPermitted(path, args));

    // -- msiexec (Windows silent install) -------------------------------------
    // [InlineData] cannot pass a string[] as the sole argument (CS0182);
    // use [MemberData] with TheoryData<string[]> instead.

    public static TheoryData<string[]> ValidMsiExecArgs => new()
    {
        { new[] { "/i", @"C:\Temp\mysql.msi", "/quiet", "/norestart" } },
        { new[] { "/i", @"C:\Temp\mysql.msi", "/passive" } },
        { new[] { "/i", @"C:\Temp\mysql.msi" } },
    };

    [Theory]
    [MemberData(nameof(ValidMsiExecArgs))]
    public void MsiExec_IsNoLongerPermitted(string[] args)
        => Assert.False(_sut.IsPermitted(@"C:\Windows\System32\msiexec.exe", args));

    public static TheoryData<string[]> InvalidMsiExecArgs => new()
    {
        { new[] { "/x", @"C:\Temp\mysql.msi" } },              // /x = uninstall
        { new[] { "/i", @"C:\Temp\mysql.txt" } },              // not an MSI
        { new[] { "/i", "mysql.msi" } },                        // relative path
        { new[] { "/i", @"C:\Temp\mysql.msi", "/force" } },   // unknown flag
    };

    [Theory]
    [MemberData(nameof(InvalidMsiExecArgs))]
    public void MsiExec_InvalidArgs_IsRejected(string[] args)
        => Assert.False(_sut.IsPermitted(@"C:\Windows\System32\msiexec.exe", args));

    // -- Path traversal in executable path ------------------------------------

    [Fact]
    public void PathTraversal_IsRejected()
        => Assert.False(_sut.IsPermitted("/opt/trion/../../etc/worldserver", []));

    [Fact]
    public void WindowsPathTraversal_IsRejected()
        => Assert.False(_sut.IsPermitted(@"C:\TC\..\..\Windows\worldserver.exe", []));

    // -- Backslashes: allowed in paths only (Windows) --------------------------

    [Theory]
    [InlineData(@"\\evil-host\share\worldserver.exe")]
    [InlineData(@"\\?\C:\TC\worldserver.exe")]
    public void UncOrDevicePath_IsRejected(string path)
        => Assert.False(_sut.IsPermitted(path, []));

    // "//host/share" is a network share only on Windows; on Linux it is the local path /host/share
    [Fact]
    public void ForwardSlashUncPath_OnWindows_IsRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.False(_sut.IsPermitted("//evil-host/share/worldserver.exe", []));
    }

    [Fact]
    public void BackslashInPlainArgument_IsRejected()
        => Assert.False(_sut.IsPermitted(@"C:\TC\worldserver.exe", [@"-c C:\evil.conf"]));

    [Fact]
    public void WindowsExecutable_UnderAllowedRoot_IsPermitted()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sut = new CommandAllowlist([@"C:\TrionServers"]);
        Assert.True(sut.IsPermitted(@"C:\TrionServers\ac\bin\worldserver.exe", []));
    }

    [Fact]
    public void WindowsExecutable_OutsideAllowedRoot_IsRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sut = new CommandAllowlist([@"C:\TrionServers"]);
        Assert.False(sut.IsPermitted(@"C:\TrionServersEvil\worldserver.exe", []));
        Assert.False(sut.IsPermitted(@"D:\worldserver.exe", []));
    }

    [Fact]
    public void GitClone_WithWindowsTarget_IsRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.False(_sut.IsPermitted(@"C:\Program Files\Git\bin\git.exe",
            ["clone", "https://github.com/azerothcore/azerothcore-wotlk.git", @"C:\TrionServers\ac"]));
    }

    [Fact]
    public void GitClone_WithTrailingOptions_IsRejected()
        => Assert.False(_sut.IsPermitted("/usr/bin/git",
            ["clone", "https://github.com/TrinityCore/TrinityCore.git", "/opt/tc", "--config=core.hooksPath=/tmp"]));
}
