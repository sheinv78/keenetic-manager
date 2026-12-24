using KeeneticManager.Core.Router;
using Xunit;

namespace KeeneticManager.Tests;

public class InterfaceDnsComparisonTests
{
    [Theory]
    [InlineData("UsbQmi0", "mobile no name-servers", "no mobile name-servers")]
    [InlineData("PPPoE0", "ipcp no name-servers", "no ipcp name-servers")]
    [InlineData("GigabitEthernet0/Vlan2", "ip dhcp client no name-servers", "no ip dhcp client name-servers")]
    [InlineData("IKEv2Client0", "ipsec no name-servers", "no ipsec name-servers")]
    [InlineData("OpenVPN0", "openvpn no name-servers", "no openvpn name-servers")]
    [InlineData("GigabitEthernet0", "ip no name-servers", "no ip name-servers")]
    [InlineData("Wireguard1", "ip no name-servers", "no ip name-servers")]
    [InlineData("PPPoE0", "ipv6 no name-servers auto", "no ipv6 name-servers auto")]
    [InlineData("PPPoE0", "ipv6 no name-servers", "no ipv6 name-servers auto")]
    [InlineData("PPPoE0", "no ipv6 name-servers", "no ipv6 name-servers auto")]
    public void Equivalent_interface_dns_commands_match_without_changing_journal_fingerprints(
        string id, string savedCommand, string runningCommand)
    {
        var saved = new RouterClient.ConfigurationState($"interface {id}\n    {savedCommand}\nexit");
        var running = new RouterClient.ConfigurationState($"interface {id}\n    {runningCommand}\nexit");

        Assert.True(saved.Matches(running));
        Assert.True(running.Matches(saved));
        Assert.NotEqual(saved.Fingerprint(), running.Fingerprint());
    }

    [Theory]
    [InlineData("interface PPPoE0\n    ", "ipcp no name-servers", "ipcp name-servers")]
    [InlineData("interface PPPoE0\n    ", "ipcp no name-servers", "no ip name-servers")]
    [InlineData("interface PPPoE0\n    ", "ipv6 no name-servers", "ipv6 name-servers auto")]
    [InlineData("interface PPPoE0\n    ", "ipv6 no name-servers manual", "no ipv6 name-servers manual")]
    [InlineData("interface PPPoE0\n    ", "unknown no name-servers", "no unknown name-servers")]
    [InlineData("interface PPPoE0\n    ", "description ip no name-servers", "description no ip name-servers")]
    [InlineData("interface Wireguard1\n    wireguard peer example\n        ", "ip no name-servers", "no ip name-servers")]
    [InlineData("interface UsbQmi0 extra\n    ", "mobile no name-servers", "no mobile name-servers")]
    [InlineData("interface UsbQmi0\n  nested\n    ", "mobile no name-servers", "no mobile name-servers")]
    [InlineData("interface PPPoE0\nexit\n    ", "ipcp no name-servers", "no ipcp name-servers")]
    [InlineData("interface PPPoE0\ndns-proxy\n    ", "ipcp no name-servers", "no ipcp name-servers")]
    [InlineData("", "ip no name-servers", "no ip name-servers")]
    public void Only_known_commands_directly_in_an_interface_are_equivalent(string prefix, string saved, string running)
    {
        Assert.False(new RouterClient.ConfigurationState(prefix + saved).Matches(prefix + running));
    }

    [Fact]
    public void Equivalent_interface_address_preserves_host_prefix_and_scope()
    {
        const string saved = "interface Bridge0\n    ip address 192.0.2.1 255.255.255.0\nexit";
        const string running = "interface Bridge0\n    ip address 192.0.2.1/24\nexit";
        var state = new RouterClient.ConfigurationState(saved);
        Assert.True(state.Matches(running));
        Assert.False(state.Matches(running.Replace("/24", "/25")));
        Assert.False(state.Matches(running.Replace(".1/24", ".2/24")));
        Assert.False(state.Matches(running.Replace("/24", "/24 secondary")));
        Assert.False(new RouterClient.ConfigurationState(saved.Replace("interface Bridge0", "ip policy Home"))
            .Matches(running.Replace("interface Bridge0", "ip policy Home")));
    }
}
