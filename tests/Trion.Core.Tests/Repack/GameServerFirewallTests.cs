using System.Net;
using Trion.Core.Services.Repack;

namespace Trion.Core.Tests.Repack;

public class GameServerFirewallTests
{
    [Theory]
    [InlineData("192.168.1.170", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.4.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("203.0.113.9", false)]
    public void Only_private_addresses_keep_the_rule_to_local_networks(string address, bool isPrivate) =>
        Assert.Equal(isPrivate, GameServerFirewall.IsPrivate(IPAddress.Parse(address)));

    [Fact]
    public void A_rule_name_takes_nothing_but_the_slugs_plain_characters() =>
        Assert.Equal("Trion game servers (ac-plain)", GameServerFirewall.RuleName("ac-plain\" & "));
}
