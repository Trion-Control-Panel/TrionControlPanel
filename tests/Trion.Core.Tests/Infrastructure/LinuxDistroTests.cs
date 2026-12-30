using Trion.Plugins.Sdk.Platform;
using Xunit;

namespace Trion.Core.Tests.Infrastructure;

/// <summary>/etc/os-release as shipped by each distribution, and what Trion makes of it.</summary>
public sealed class LinuxDistroTests
{
    private static LinuxDistro? Parse(string osRelease) => LinuxDistro.Parse(osRelease.Split('\n'));

    [Theory]
    // os-release, family, package manager, codename, major
    [InlineData("ID=debian\nVERSION_ID=\"12\"\nVERSION_CODENAME=bookworm\nPRETTY_NAME=\"Debian GNU/Linux 12 (bookworm)\"", "debian", "apt", "bookworm", 12)]
    [InlineData("ID=ubuntu\nID_LIKE=debian\nVERSION_ID=\"24.04\"\nVERSION_CODENAME=noble\nUBUNTU_CODENAME=noble", "ubuntu", "apt", "noble", 24)]
    [InlineData("ID=linuxmint\nID_LIKE=\"ubuntu debian\"\nVERSION_ID=\"22\"\nVERSION_CODENAME=wilma\nUBUNTU_CODENAME=noble", "ubuntu", "apt", "noble", 22)]
    [InlineData("ID=fedora\nVERSION_ID=42\nPRETTY_NAME=\"Fedora Linux 42\"", "fedora", "dnf", "", 42)]
    [InlineData("ID=\"rhel\"\nID_LIKE=\"fedora\"\nVERSION_ID=\"9.4\"", "rhel", "dnf", "", 9)]
    [InlineData("ID=\"rocky\"\nID_LIKE=\"rhel centos fedora\"\nVERSION_ID=\"9.5\"", "rhel", "dnf", "", 9)]
    [InlineData("ID=\"almalinux\"\nID_LIKE=\"rhel centos fedora\"\nVERSION_ID=\"10.0\"", "rhel", "dnf", "", 10)]
    [InlineData("ID=\"ol\"\nID_LIKE=\"fedora\"\nVERSION_ID=\"8.10\"", "rhel", "dnf", "", 8)]
    [InlineData("ID=arch\nPRETTY_NAME=\"Arch Linux\"\nBUILD_ID=rolling", "arch", "pacman", "", 0)]
    [InlineData("ID=manjaro\nID_LIKE=arch\nVERSION_ID=25.0.0", "arch", "pacman", "", 0)]
    public void Recognises_supported_distributions(string osRelease, string family, string manager, string codename, int major)
    {
        var d = Parse(osRelease);
        Assert.NotNull(d);
        Assert.Equal(family, d!.Family);
        Assert.Equal(manager, d.PackageManager);
        Assert.Equal(codename, d.Codename);
        Assert.Equal(major, d.Major);
    }

    [Theory]
    [InlineData("ID=alpine\nVERSION_ID=3.20.0")]
    [InlineData("ID=opensuse-tumbleweed\nID_LIKE=\"opensuse suse\"")]
    [InlineData("")]
    public void Others_are_not_supported(string osRelease) => Assert.Null(Parse(osRelease));

    [Fact]
    public void Fedora_and_EL_use_their_own_MySQL_repository_paths()
    {
        Assert.Equal("fc", Parse("ID=fedora\nVERSION_ID=42")!.YumOs);
        Assert.Equal("el", Parse("ID=rocky\nID_LIKE=\"rhel centos fedora\"\nVERSION_ID=9.5")!.YumOs);
    }
}
