using Trion.Agent.Handlers;
using Trion.Core.Agent;
using Trion.Core.Infrastructure;
using Trion.Plugins.Sdk.Platform;
using Xunit;

namespace Trion.Agent.Tests.Handlers;

/// <summary>The package requests the agent accepts: only known packages, plain versions, nothing to inject.</summary>
public sealed class InfraPackageHandlerTests
{
    private static readonly LinuxDistro Debian = new("debian", "Debian 12", "debian", "bookworm", 12);
    private static readonly LinuxDistro Rocky  = new("rocky", "Rocky 9", "rhel", "", 9);
    private static readonly LinuxDistro Arch   = new("arch", "Arch Linux", "arch", "", 0);

    private static string? Check(PackageCommand cmd, LinuxDistro d, out List<string> specs) =>
        InfraPackageHandler.Validate(cmd, d, out specs);

    private static string? Install(LinuxDistro d, out List<string> specs, params PackageSpec[] p) =>
        Check(new PackageCommand("install", p), d, out specs);

    [Theory]
    [InlineData("mysql-server")]
    [InlineData("mysql-community-server")]
    [InlineData("nginx")]
    [InlineData("php8.3-fpm")]
    [InlineData("php8.3-mysql")]
    [InlineData("php84-php-fpm")]
    [InlineData("php84-php-mysqlnd")]
    [InlineData("php84-php-pecl-zip")]
    [InlineData("php")]
    [InlineData("php-fpm")]
    [InlineData("php-gd")]
    public void Known_packages_are_accepted(string name) =>
        Assert.Null(Install(Debian, out _, new PackageSpec(name, null)));

    [Theory]
    [InlineData("openssh-server")]
    [InlineData("sudo")]
    [InlineData("nginx;rm")]
    [InlineData("php8.3-fpm extra")]
    [InlineData("-y")]
    [InlineData("--reinstall")]
    [InlineData("../nginx")]
    [InlineData("")]
    public void Other_packages_are_refused(string name) =>
        Assert.NotNull(Install(Debian, out _, new PackageSpec(name, null)));

    [Theory]
    [InlineData("8.0.39-0ubuntu0.24.04.2")]
    [InlineData("1:10.11.6-0+deb12u1")]
    [InlineData("8.0.36-1.el9")]
    public void Repository_versions_are_accepted(string version) =>
        Assert.Null(Install(Debian, out _, new PackageSpec("mysql-server", version)));

    [Theory]
    [InlineData("8.0; reboot")]
    [InlineData("-o Dpkg::Options")]
    [InlineData("$(id)")]
    [InlineData("1.0 2.0")]
    public void Odd_versions_are_refused(string version) =>
        Assert.NotNull(Install(Debian, out _, new PackageSpec("mysql-server", version)));

    [Fact]
    public void Each_package_manager_pins_its_own_way()
    {
        Install(Debian, out var apt, new PackageSpec("nginx", "1.22.1-9"));
        Install(Rocky,  out var dnf, new PackageSpec("nginx", "1.24.0-2.el9"));
        Install(Arch,   out var pac, new PackageSpec("nginx", "1.28.0-1"));
        Assert.Equal(["nginx=1.22.1-9"], apt);
        Assert.Equal(["nginx-1.24.0-2.el9"], dnf);
        Assert.Equal(["nginx"], pac);   // pacman cannot pin
    }

    [Fact]
    public void Remove_ignores_the_version()
    {
        Check(new PackageCommand("remove", [new("nginx", "1.24.0")]), Debian, out var specs);
        Assert.Equal(["nginx"], specs);
    }

    [Theory]
    [InlineData("8.0", true)]
    [InlineData("8.4", true)]
    [InlineData("9.7", true)]
    [InlineData("innovation", true)]
    [InlineData("5.7", false)]
    [InlineData("8.4 main", false)]
    public void Only_known_MySQL_series_get_a_repository(string series, bool ok) =>
        Assert.Equal(ok, Check(new PackageCommand("add-repo", [], Repo: "mysql", Series: series), Debian, out _) is null);

    [Fact]
    public void Unknown_repositories_are_refused() =>
        Assert.NotNull(Check(new PackageCommand("add-repo", [], Repo: "evil"), Debian, out _));

    [Fact]
    public void The_generic_MySQL_build_is_only_for_Arch_and_exact_versions()
    {
        Assert.Null(Check(new PackageCommand("mysql-portable", [], Series: "8.4.11"), Arch, out _));
        Assert.NotNull(Check(new PackageCommand("mysql-portable", [], Series: "8.4.11"), Debian, out _));
        Assert.NotNull(Check(new PackageCommand("mysql-portable", [], Series: "8.4.11; x"), Arch, out _));
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("short", false)]
    [InlineData("0123456789abcdef0123456789ab'; DROP USER root; --", false)]
    public void The_root_password_must_be_plain(string password, bool ok) =>
        Assert.Equal(ok, Check(new PackageCommand("secure-mysql", [], AdminPassword: password), Debian, out _) is null);

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", true)]
    [InlineData("0123456789abcdef0123456789ab'@'%' IDENTIFIED BY 'x", false)]
    public void Trions_own_admin_login_takes_a_plain_password_too(string password, bool ok) =>
        Assert.Equal(ok, Check(new PackageCommand("mysql-admin", [], AdminPassword: password), Debian, out _) is null);

    [Theory]
    [InlineData("php8.3-fpm", true)]
    [InlineData("php84-php-fpm", true)]
    [InlineData("mysqld", true)]
    [InlineData("sshd", false)]
    [InlineData("nginx; reboot", false)]
    public void Only_infrastructure_services_are_enabled(string unit, bool ok) =>
        Assert.Equal(ok, Check(new PackageCommand("install", [new("nginx", null)], EnableServices: [unit]), Debian, out _) is null);

    [Fact]
    public void Unknown_actions_and_empty_requests_are_refused()
    {
        Assert.NotNull(Check(new PackageCommand("purge", [new("nginx", null)]), Debian, out _));
        Assert.NotNull(Install(Debian, out _));
        Assert.Null(Check(new PackageCommand("refresh", []), Debian, out _));
    }
}
