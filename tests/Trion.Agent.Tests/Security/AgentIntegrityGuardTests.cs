using Trion.Agent.Security;
using Xunit;

namespace Trion.Agent.Tests.Security;

public sealed class AgentIntegrityGuardTests
{
    [Fact]
    public void A_folder_only_administrators_can_change_passes()
    {
        // Windows' own folder: SYSTEM, Administrators and TrustedInstaller only
        var path = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : "/usr/bin";
        Assert.Null(AgentIntegrityGuard.WritableByOthers(path));
    }

    [Fact]
    public void A_folder_the_current_user_can_change_is_reported()
    {
        var dir = Directory.CreateTempSubdirectory("trion-agent-guard-");
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                                   UnixFileMode.UserExecute | UnixFileMode.OtherWrite);

            // A temp folder belongs to the (non-root, non-admin-only) user running the tests
            Assert.NotNull(AgentIntegrityGuard.WritableByOthers(dir.FullName));
        }
        finally
        {
            dir.Delete();
        }
    }

    [Fact]
    public void A_server_ordinary_users_can_change_is_not_started_elevated()
    {
        // S-08: a worldserver.exe in a user's folder could be swapped (or a DLL put next to it)
        var dir = Directory.CreateTempSubdirectory("trion-agent-launch-");
        try
        {
            // As in the test above: a temp folder is only "a user's folder" when the tests do not run as root (a CI
            // container does), so on Linux it is made writable for others the way a user's folder can be
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                                   UnixFileMode.UserExecute | UnixFileMode.OtherWrite);
            var exe = Path.Combine(dir.FullName, OperatingSystem.IsWindows() ? "worldserver.exe" : "worldserver");
            File.WriteAllText(exe, "");
            var reason = AgentIntegrityGuard.WhyNotStartElevated(exe);
            Assert.NotNull(reason);
            Assert.Contains(dir.FullName, reason);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_program_only_administrators_can_change_may_be_started_elevated()
    {
        var exe = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe")
            : "/usr/bin/env";
        Assert.Null(AgentIntegrityGuard.WhyNotStartElevated(exe));
    }
}
