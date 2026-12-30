using Trion.Agent.Handlers;
using Trion.Core.Agent;
using Xunit;

namespace Trion.Agent.Tests.Handlers;

/// <summary>The firewall requests the agent accepts, and how it reads ufw's rules back.</summary>
public sealed class FirewallHandlerTests
{
    private static string? Open(string ports, string protocol = "tcp", string? source = null, string? comment = null) =>
        FirewallHandler.Validate(new FirewallCommand("open", Ports: ports, Protocol: protocol, Source: source, Comment: comment), out _);

    [Theory]
    [InlineData("22")]
    [InlineData("57010")]
    [InlineData("65535")]
    [InlineData("8000-8010")]
    public void Ports_and_ranges_are_accepted(string ports) => Assert.Null(Open(ports));

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("8010-8000")]
    [InlineData("80,443")]
    [InlineData("80/tcp")]
    [InlineData("80 --reload")]
    [InlineData("-1")]
    [InlineData("")]
    public void Other_ports_are_refused(string ports) => Assert.NotNull(Open(ports));

    [Theory]
    [InlineData("sctp")]
    [InlineData("tcp;id")]
    [InlineData("")]
    public void Only_tcp_and_udp(string protocol) => Assert.NotNull(Open("80", protocol));

    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20")]
    [InlineData("192.168.198.0/24", "192.168.198.0/24")]
    [InlineData(" 10.0.0.0/8 ", "10.0.0.0/8")]
    [InlineData("2001:db8::/32", "2001:db8::/32")]
    [InlineData("fe80::1", "fe80::1")]
    public void Sources_are_accepted_and_normalised(string given, string expected)
    {
        Assert.Null(FirewallHandler.Validate(new FirewallCommand("open", Ports: "80", Protocol: "tcp", Source: given), out var source));
        Assert.Equal(expected, source);
    }

    [Theory]
    [InlineData("10")]
    [InlineData("192.168.1.5/24")]          // not the network's first address
    [InlineData("192.168.1.0/33")]
    [InlineData("example.com")]
    [InlineData("1.2.3.4 port 22")]
    [InlineData("1.2.3.4\" accept")]
    public void Other_sources_are_refused(string source) => Assert.NotNull(Open("80", source: source));

    [Theory]
    [InlineData("Trion test")]
    [InlineData("Web (HTTPS), port 443")]
    public void Plain_comments_are_accepted(string comment) => Assert.Null(Open("80", comment: comment));

    [Theory]
    [InlineData("it's")]
    [InlineData("a\nb")]
    [InlineData("$(id)")]
    public void Other_comments_are_refused(string comment) => Assert.NotNull(Open("80", comment: comment));

    [Fact]
    public void Ports_to_keep_open_are_checked()
    {
        Assert.Null(FirewallHandler.Validate(new FirewallCommand("enable", KeepOpen: [22, 57001]), out _));
        Assert.NotNull(FirewallHandler.Validate(new FirewallCommand("enable", KeepOpen: [0]), out _));
        Assert.NotNull(FirewallHandler.Validate(new FirewallCommand("enable", KeepOpen: [.. Enumerable.Range(1, 11)]), out _));
    }

    [Theory]
    [InlineData("firewalld", true)]
    [InlineData("ufw", true)]
    [InlineData("iptables", false)]
    [InlineData(null, false)]
    public void Only_firewalld_and_ufw_are_installed(string? backend, bool ok) =>
        Assert.Equal(ok, FirewallHandler.Validate(new FirewallCommand("install", Backend: backend), out _) is null);

    [Theory]
    [InlineData("status")]
    [InlineData("enable")]
    [InlineData("disable")]
    [InlineData("restart")]
    public void Actions_without_arguments(string action) =>
        Assert.Null(FirewallHandler.Validate(new FirewallCommand(action), out _));

    [Fact]
    public void Unknown_actions_are_refused() =>
        Assert.NotNull(FirewallHandler.Validate(new FirewallCommand("flush"), out _));

    [Fact]
    public void A_rule_to_close_is_one_line() =>
        Assert.NotNull(FirewallHandler.Validate(new FirewallCommand("close", Rule: "ufw allow 22/tcp\nufw disable"), out _));

    [Fact]
    public void Ufw_port_rule()
    {
        var r = FirewallHandler.ParseUfwRule("ufw allow 57010/tcp comment 'Trion test'");
        Assert.Equal(("allow", "57010", "tcp", (string?)null, "Trion test"), (r.Action, r.Ports, r.Protocol, r.Source, r.Comment));
    }

    [Fact]
    public void Ufw_range_without_protocol()
    {
        var r = FirewallHandler.ParseUfwRule("ufw deny 8000:8010");
        Assert.Equal(("deny", "8000-8010", (string?)null), (r.Action, r.Ports, r.Protocol));
    }

    [Fact]
    public void Ufw_rule_from_a_network()
    {
        var r = FirewallHandler.ParseUfwRule("ufw allow from 192.168.198.0/24 to any port 57010 proto tcp comment 'Trion test container'");
        Assert.Equal(("57010", "tcp", "192.168.198.0/24", "Trion test container"), (r.Ports, r.Protocol, r.Source, r.Comment));
    }

    [Fact]
    public void Ufw_app_profile()
    {
        Assert.Equal("OpenSSH", FirewallHandler.ParseUfwRule("ufw allow OpenSSH").Service);
        Assert.Equal("Nginx Full", FirewallHandler.ParseUfwRule("ufw allow 'Nginx Full'").Service);
    }

    [Fact]
    public void Other_ufw_rules_are_kept_as_text()
    {
        var r = FirewallHandler.ParseUfwRule("ufw allow in on lxdbr0");
        Assert.Equal(("allow", (string?)null, (string?)null), (r.Action, r.Ports, r.Service));
    }

    [Theory]
    [InlineData("ufw allow 22/tcp", new[] { "delete", "allow", "22/tcp" })]
    [InlineData("ufw allow from 192.168.198.0/24 to any port 57010 proto tcp comment 'Trion test'",
                new[] { "delete", "allow", "from", "192.168.198.0/24", "to", "any", "port", "57010", "proto", "tcp" })]
    [InlineData("ufw allow 'Nginx Full'", new[] { "delete", "allow", "Nginx Full" })]
    [InlineData("ufw route allow in on lxdbr0", new[] { "route", "delete", "allow", "in", "on", "lxdbr0" })]
    public void Ufw_rules_are_deleted_with_the_same_words(string line, string[] expected) =>
        Assert.Equal(expected, FirewallHandler.UfwDeleteArgs(line));

    // What a purged ufw leaves behind: empty chains and jumps into them, nothing that blocks
    private const string UfwLeftovers = """
        table ip filter {
        	chain ufw-reject-input {
        	}

        	chain INPUT {
        		type filter hook input priority filter; policy accept;
        		counter packets 0 bytes 0 jump ufw-before-input
        		counter packets 0 bytes 0 jump ufw-reject-input
        	}
        }
        """;

    private const string LxdTable = """
        table inet lxd {
        	chain in.lxdbr0 {
        		type filter hook input priority filter; policy accept;
        		iifname "lxdbr0" tcp dport 53 accept
        		iifname "lxdbr0" icmp type { destination-unreachable } drop
        	}
        }
        """;

    private const string OwnRules = """
        table inet filter {
        	chain input {
        		type filter hook input priority filter; policy drop;
        		ct state established,related accept
        		tcp dport 22 accept
        	}
        }
        """;

    [Fact]
    public void An_own_nftables_ruleset_is_found() =>
        Assert.Equal("inet filter", FirewallHandler.BlockingNftTable(UfwLeftovers + "\n" + LxdTable + "\n" + OwnRules));

    [Fact]
    public void A_single_drop_rule_counts() =>
        Assert.Equal("inet test", FirewallHandler.BlockingNftTable(
            "table inet test {\n\tchain input {\n\t\ttype filter hook input priority 0; policy accept;\n\t\ttcp dport 9999 drop\n\t}\n}\n"));

    [Theory]
    [InlineData("")]
    [InlineData(UfwLeftovers)]
    [InlineData(LxdTable)]
    [InlineData("table inet nat {\n\tchain postrouting {\n\t\ttype nat hook postrouting priority 100; policy accept;\n\t}\n}\n")]
    public void Leftovers_and_other_tools_tables_are_not_a_firewall(string ruleset) =>
        Assert.Null(FirewallHandler.BlockingNftTable(ruleset));

    [Theory]
    [InlineData("-P INPUT DROP", true)]
    [InlineData("-P INPUT ACCEPT\n-A INPUT -p tcp -m tcp --dport 23 -j DROP", true)]
    [InlineData("-P INPUT ACCEPT\n-A INPUT -s 10.0.0.0/8 -j REJECT --reject-with icmp-port-unreachable", true)]
    [InlineData("-P INPUT ACCEPT\n-A INPUT -j ufw-before-input\n-A INPUT -j ufw-reject-input", false)]
    [InlineData("-P INPUT ACCEPT", false)]
    public void Iptables_rules_that_block(string rules, bool blocks) =>
        Assert.Equal(blocks, FirewallHandler.BlocksIncoming(rules));

    [Fact]
    public void Firewalld_rule_for_a_source()
    {
        Assert.Equal("rule family=\"ipv4\" source address=\"192.168.198.0/24\" port port=\"57010\" protocol=\"tcp\" accept",
            FirewallHandler.RichRule("192.168.198.0/24", "57010", "tcp"));
        Assert.StartsWith("rule family=\"ipv6\"", FirewallHandler.RichRule("2001:db8::/32", "80", "tcp"));
    }
}
