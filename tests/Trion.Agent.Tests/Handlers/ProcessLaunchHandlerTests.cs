using Trion.Agent.Handlers;
using Trion.Agent.Security;
using Trion.Core.Agent;
using Xunit;

namespace Trion.Agent.Tests.Handlers;

public sealed class ProcessLaunchHandlerTests
{
    private readonly ProcessLaunchHandler _sut =
        new(new CommandAllowlist(), TestLogger.Instance);

    // -- Allowlist enforcement --------------------------------------------------

    [Fact]
    public async Task NonAllowlistedPath_ReturnsFailure()
    {
        var cmd = new LaunchProcessCommand("/usr/bin/bash", [], null);
        var resp = await _sut.HandleAsync(cmd);

        Assert.False(resp.Success);
        Assert.Null(resp.Pid);
        Assert.NotNull(resp.ErrorMessage);
    }

    [Fact]
    public async Task RelativePath_ReturnsFailure()
    {
        var cmd = new LaunchProcessCommand("worldserver", [], null);
        var resp = await _sut.HandleAsync(cmd);

        Assert.False(resp.Success);
        Assert.Null(resp.Pid);
    }

    [Theory]
    [InlineData("/opt/trinitycore/worldserver", "; rm -rf /")]
    [InlineData("/opt/trinitycore/worldserver", "$(evil)")]
    [InlineData("/opt/trinitycore/worldserver", "arg | cat")]
    public async Task MetacharactersInArgs_ReturnsFailure(string path, string arg)
    {
        var cmd = new LaunchProcessCommand(path, [arg], null);
        var resp = await _sut.HandleAsync(cmd);

        Assert.False(resp.Success);
    }

    // -- Allowlisted path with non-existent binary -----------------------------
    // The allowlist check passes; the OS then rejects the missing file.

    [Fact]
    public async Task AllowlistedPath_NonExistentBinary_ReturnsOsError()
    {
        // On Linux a server is started as a systemd unit: a host without systemd (a build container) cannot run this
        if (OperatingSystem.IsLinux() && !File.Exists("/usr/bin/systemctl")) return;

        // /opt/trinitycore/worldserver is in the allowlist but won't exist on the test host
        var cmd = new LaunchProcessCommand("/opt/trinitycore/worldserver", [], null);
        var resp = await _sut.HandleAsync(cmd);

        // Must NOT return "not permitted" -- the allowlist passed
        Assert.DoesNotContain("permitted", resp.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
        // Must fail because the binary doesn't exist
        Assert.False(resp.Success);
    }

    // -- Linux: a unit per game server --------------------------------------------------------

    [Fact]
    public void UnitName_IsTheProgramAndAHashOfItsPath()
    {
        var a = ProcessLaunchHandler.UnitName("/var/lib/trion/repacks/wotlk/bin/worldserver");
        var b = ProcessLaunchHandler.UnitName("/var/lib/trion/repacks/other/bin/worldserver");
        Assert.Matches("^trion-server-worldserver-[0-9a-f]{8}$", a);
        Assert.NotEqual(a, b);
        Assert.Equal(a, ProcessLaunchHandler.UnitName("/var/lib/trion/repacks/wotlk/bin/worldserver"));
    }

    [Fact]
    public void UnitArguments_RunAsTheOwnerInTheServersFolderWithASandbox()
    {
        var args = ProcessLaunchHandler.UnitArguments("trion-server-worldserver-0", 998, 997, "/srv/wow/bin", "/srv/wow/bin/worldserver");
        Assert.Contains("--uid=998", args);
        Assert.Contains("--gid=997", args);
        Assert.Contains("--property=WorkingDirectory=/srv/wow/bin", args);
        Assert.Contains("--property=NoNewPrivileges=yes", args);
        Assert.Contains("--property=ProtectHome=read-only", args);
        Assert.Contains(args, a => a.StartsWith("--property=InaccessiblePaths=") && a.Contains("/var/lib/trion/keys"));
        Assert.DoesNotContain("--wait", args);   // a server keeps running
    }

    [Fact]
    public void A_server_in_a_home_folder_may_write_there()
    {
        var props = ProcessLaunchHandler.SandboxProperties("/home/player/wow/bin/worldserver").ToList();
        Assert.DoesNotContain("ProtectHome=read-only", props);
        Assert.Contains("ProtectSystem=full", props);
    }

    [Fact]
    public void IsElf_TellsLinuxProgramsFromWindowsOnes()
    {
        var dir = Directory.CreateTempSubdirectory("trion_elf_").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "linux"), [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1]);
            File.WriteAllBytes(Path.Combine(dir, "windows"), [(byte)'M', (byte)'Z', 0x90, 0]);
            Assert.True(ProcessLaunchHandler.IsElf(Path.Combine(dir, "linux")));
            Assert.False(ProcessLaunchHandler.IsElf(Path.Combine(dir, "windows")));
            Assert.False(ProcessLaunchHandler.IsElf(Path.Combine(dir, "missing")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
