using Trion.Agent.Handlers;
using Trion.Core.Agent;
using Xunit;

namespace Trion.Agent.Tests.Handlers;

/// <summary>The fail2ban requests the agent accepts, how it reads fail2ban-client back, and the file it writes.</summary>
public sealed class Fail2banHandlerTests
{
    private static Fail2banConfig Config(string[]? jails = null, string[]? off = null, string[]? ignore = null,
        int ban = 60, int find = 10, int retry = 5, string? log = "/var/log/trion/web/signin.log") =>
        new(jails ?? ["sshd", "trion-signin"], off ?? [], ban, find, retry, true, ignore ?? [], [22], [57001], [80, 443], log);

    [Fact]
    public void A_normal_config_is_accepted() =>
        Assert.Null(Fail2banHandler.ValidateConfig(Config()));

    [Theory]
    [InlineData("nginx-everything")]   // not one of Trion's
    [InlineData("trion-manual")]       // its own jail is always written, never switched
    [InlineData("sshd\nenabled")]
    public void Unknown_jails_are_refused(string jail) =>
        Assert.NotNull(Fail2banHandler.ValidateConfig(Config(jails: [jail])));

    [Fact]
    public void A_jail_cannot_be_on_and_off() =>
        Assert.NotNull(Fail2banHandler.ValidateConfig(Config(jails: ["sshd"], off: ["sshd"])));

    [Theory]
    [InlineData(0, 10, 5)]
    [InlineData(60, 0, 5)]
    [InlineData(60, 10, 0)]
    [InlineData(600_000, 10, 5)]
    public void Numbers_out_of_range_are_refused(int ban, int find, int retry) =>
        Assert.NotNull(Fail2banHandler.ValidateConfig(Config(ban: ban, find: find, retry: retry)));

    [Theory]
    [InlineData("10")]                       // .NET would read it as 0.0.0.10
    [InlineData("example.com")]              // fail2ban would look it up
    [InlineData("1.2.3.4 5.6.7.8")]          // two in one
    [InlineData("1.2.3.4\nmaxretry = 99")]   // a line of its own in the file
    [InlineData("192.168.1.1/24")]           // a network not written from its start
    public void Bad_trusted_addresses_are_refused(string ip) =>
        Assert.NotNull(Fail2banHandler.ValidateConfig(Config(ignore: [ip])));

    [Theory]
    [InlineData(null)]
    [InlineData("relative/signin.log")]
    [InlineData("/etc/shadow")]
    [InlineData("/var/log/../../etc/signin.log")]
    [InlineData("/var/log/trion/web/signin.log\nlogpath = /etc/shadow")]
    public void Trions_log_must_be_a_plain_signin_log(string? log) =>
        Assert.NotNull(Fail2banHandler.ValidateConfig(Config(log: log)));

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    public void Ban_takes_one_address(string given, string expected)
    {
        Assert.Null(Fail2banHandler.Validate(new Fail2banCommand("ban", Address: given), out var address));
        Assert.Equal(expected, address);
    }

    [Theory]
    [InlineData("203.0.113.0/24")]   // one address only
    [InlineData("1.2.3")]
    [InlineData("")]
    public void Ban_refuses_anything_else(string given) =>
        Assert.NotNull(Fail2banHandler.Validate(new Fail2banCommand("ban", Address: given), out _));

    [Fact]
    public void Unban_checks_the_jail_name() =>
        Assert.NotNull(Fail2banHandler.Validate(new Fail2banCommand("unban", Jail: "sshd; reboot", Address: "1.2.3.4"), out _));

    [Fact]
    public void Unknown_actions_are_refused() =>
        Assert.NotNull(Fail2banHandler.Validate(new Fail2banCommand("flush"), out _));

    // -- Reading fail2ban-client ----------------------------------------------------------

    // As fail2ban 1.0.2 on Ubuntu 24.04 prints them
    private const string Dump = """
        ['set', 'dbpurgeage', '1d']
        ['add', 'sshd', 'systemd']
        ['set', 'sshd', 'maxretry', 5]
        ['set', 'sshd', 'findtime', '10m']
        ['set', 'sshd', 'bantime', '10m']
        ['add', 'recidive', 'auto']
        ['set', 'recidive', 'bantime', '1w']
        ['start', 'sshd']
        """;

    [Fact]
    public void The_dump_names_the_jails_and_their_numbers()
    {
        Assert.Equal(["recidive", "sshd"], Fail2banHandler.DumpJails(Dump).Order());
        var v = Fail2banHandler.DumpValues(Dump);
        Assert.Equal(("10m", "10m", (int?)5), v["sshd"]);
        Assert.Equal("1w", v["recidive"].BanTime);
    }

    [Fact]
    public void The_jail_list_is_read()
    {
        const string status = "Status\n|- Number of jail:\t2\n`- Jail list:\tsshd, trion-signin\n";
        Assert.Equal(["sshd", "trion-signin"], Fail2banHandler.ParseJailList(status));
    }

    [Fact]
    public void A_jails_status_is_read()
    {
        const string status = """
            Status for the jail: sshd
            |- Filter
            |  |- Currently failed:	3
            |  |- Total failed:	17
            |  `- Journal matches:	_SYSTEMD_UNIT=sshd.service + _COMM=sshd
            `- Actions
               |- Currently banned:	2
               |- Total banned:	4
               `- Banned IP list:	203.0.113.7 2001:db8::1
            """;
        var j = Fail2banHandler.ParseJailStatus("sshd", status);
        Assert.Equal((3, 17, 2, 4), (j.CurrentlyFailed, j.TotalFailed, j.CurrentlyBanned, j.TotalBanned));
        Assert.Equal(["203.0.113.7", "2001:db8::1"], j.Banned);
    }

    // -- The file Trion writes ---------------------------------------------------------------

    [Fact]
    public void The_jail_file_holds_each_jail_with_its_values()
    {
        var text = Fail2banHandler.RenderJails(Config(off: ["recidive"], ignore: ["198.51.100.0/24"]), authLog: false);
        Assert.StartsWith("# trion-config: {", text);
        Assert.Contains("[sshd]\nenabled  = true\nport     = 22\nbackend  = systemd\n", text);
        Assert.Contains("[trion-signin]\nenabled  = true\nfilter   = trion-signin\nbackend  = auto\nlogpath  = /var/log/trion/web/signin.log\nport     = 57001\n", text);
        Assert.Contains("maxretry = 5\nfindtime = 600\nbantime  = 3600\n", text);
        Assert.Contains("ignoreip = 127.0.0.1/8 ::1 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 fc00::/7 198.51.100.0/24\n", text);
        Assert.Contains("[recidive]\nenabled  = false\n", text);
        Assert.Contains("[trion-manual]\nenabled   = true\n", text);
        Assert.DoesNotContain("[nginx-http-auth]", text);
    }

    [Fact]
    public void Ssh_scanners_switch_the_sshd_jail_to_aggressive_mode()
    {
        var text = Fail2banHandler.RenderJails(Config(jails: ["sshd", "sshd-aggressive"]), authLog: true);
        Assert.Contains("[sshd]\nenabled  = true\nport     = 22\nmode     = aggressive\n", text);
        Assert.DoesNotContain("[sshd-aggressive]", text);   // no second jail counting the same failures
    }

    [Fact]
    public void Ssh_scanners_need_the_ssh_jail() =>
        Assert.NotNull(Fail2banHandler.ValidateConfig(Config(jails: ["sshd-aggressive"])));

    [Fact]
    public void The_mysql_jail_reads_mysqls_own_log_on_its_port()
    {
        var c = Config(jails: ["mysqld-auth"]) with { DbPorts = [3307] };
        var text = Fail2banHandler.RenderJails(c, authLog: true, mysqlLog: "/var/log/mysql/error.log");
        Assert.Contains("[mysqld-auth]\nenabled  = true\nbackend  = auto\nlogpath  = /var/log/mysql/error.log\nport     = 3307\n", text);
    }

    [Theory]
    [InlineData("nginx-bad-request")]
    [InlineData("php-url-fopen")]
    public void The_website_jails_read_nginxs_logs_on_its_ports(string jail) =>
        Assert.Contains($"[{jail}]\nenabled  = true\nbackend  = auto\nport     = 80,443\n",
            Fail2banHandler.RenderJails(Config(jails: [jail]), authLog: true));

    [Fact]
    public void A_config_saved_before_mysql_ports_existed_still_reads() =>
        Assert.Null(Fail2banHandler.ValidateConfig(Config() with { DbPorts = null }));

    [Fact]
    public void Sshd_reads_its_log_file_when_there_is_one() =>
        Assert.DoesNotContain("backend  = systemd", Fail2banHandler.RenderJails(Config(jails: ["sshd"]), authLog: true));

    [Fact]
    public void The_signin_filter_puts_the_address_before_the_name()
    {
        // The line SignInGuard writes; the name is cut down so it cannot read as an address
        var line = Trion.Core.Auth.SignInGuard.FormatLine(new DateTime(2026, 10, 31, 14, 5, 9), "203.0.113.7", "x from 1.2.3.4 \"y");
        Assert.Equal("2026-10-31 14:05:09 Trion sign-in failed from 203.0.113.7 user \"x?from?1.2.3.4??y\"", line);
        Assert.Contains(@"failregex   = ^\s*Trion sign-in failed from <ADDR> user """, Fail2banHandler.SigninFilterText);
    }
}

/// <summary>fail2ban's bans (its nftables table) are not another firewall for the Firewall module.</summary>
public sealed class Fail2banNextToFirewallTests
{
    [Fact]
    public void Fail2bans_table_does_not_count_as_a_firewall()
    {
        const string ruleset = "table inet f2b-table {\n\tchain f2b-chain {\n\t\ttype filter hook input priority filter - 1; policy accept;\n\t\ttcp dport { 22 } ip saddr @addr-set-sshd reject\n\t}\n}\n";
        Assert.Null(FirewallHandler.BlockingNftTable(ruleset));
    }
}
