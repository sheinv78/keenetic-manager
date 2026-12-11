using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using KeeneticManager.Core;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class RipeNetworkInfoTests
{
    [Theory]
    [InlineData("10.2.0.0/16")]
    [InlineData("100.64.0.0/10")]
    [InlineData("0.0.0.0/0")]
    [InlineData("8.0.0.0/6")] // Contains private 10/8 even though its base address is public.
    [InlineData("203.0.113.0/24")]
    [InlineData("224.0.0.1/32")]
    [InlineData("::1/128")]
    public void Excludes_nonpublic_or_mixed_routes(string cidr) =>
        Assert.False(RipeNetworkInfo.CanQuery(IPNetwork.Parse(cidr)));

    [Fact]
    public void Parses_observation_for_selected_address_without_extending_coverage()
    {
        var address = IPAddress.Parse("1.1.1.0");
        var result = RipeNetworkInfo.Parse("""{"status":"ok","data":{"prefix":"1.1.1.0/25","asns":["13335",15169]}}"""u8.ToArray(), address);
        Assert.Equal("1.1.1.0/25", result.Prefix.ToString());
        Assert.Equal(new uint[] { 13335, 15169 }, result.Asns);
        Assert.Throws<InvalidDataException>(() => RipeNetworkInfo.Parse(
            """{"status":"ok","data":{"prefix":"8.8.8.0/24","asns":[15169]}}"""u8.ToArray(), address));
        Assert.Null(RipeNetworkInfo.Parse("""{"status":"ok","data":{"prefix":null,"asns":[]}}"""u8.ToArray(), address).Prefix);
    }

    [AvaloniaFact]
    public async Task Lookup_is_explicit_retriable_and_scoped_to_unknown_public_rows_in_current_snapshot()
    {
        var calls = new List<string>();
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            downloadService: (name, _) => Task.FromResult(ServiceProfile.Parse(name,
                "route add 8.8.8.0 mask 255.255.255.0 0.0.0.0")),
            lookupNetwork: (network, _) =>
            {
                calls.Add(network.ToString());
                if (calls.Count == 1) throw new HttpRequestException();
                return Task.FromResult(new RipeNetworkInfo(network.BaseAddress, IPNetwork.Parse("1.1.1.0/25"),
                    [13335u], DateTimeOffset.UtcNow));
            });
        window.Show();
        try
        {
            using var config = new MemoryStream(Encoding.UTF8.GetBytes(
                "ip route 1.1.1.0/24 ISP\nip route 192.168.1.0/24 ISP\nip route 8.8.8.0/24 ISP\nip route 9.9.9.0/24 ISP !Manual"));
            await window.ReadConfigurationAsync("example.txt", config);
            await window.AnalyzeRoutesAsync();
            var items = window.FindControl<ItemsControl>("AnalysisRows")!;
            RouteAnalysisRow Row(int i) => (RouteAnalysisRow)items.Items[i]!;
            Assert.False(Row(0).CanLookup);
            await window.MatchRoutesAsync();
            Assert.True(Row(0).CanLookup);
            for (int i = 1; i < 4; i++)
            {
                Assert.False(Row(i).CanLookup);
                await window.LookupRegistryAsync(Row(i).Line, Row(i).Network);
            }
            Assert.Empty(calls);
            await window.LookupRegistryAsync(1, "1.1.1.0/24");
            Assert.True(Row(0).CanLookup);
            await window.LookupRegistryAsync(1, "1.1.1.0/24");
            Assert.Contains("1.1.1.0/25", Row(0).RegistryText);
            Assert.Contains("AS13335", Row(0).RegistryText);
            await window.LookupRegistryAsync(1, "1.1.1.0/24");
            Assert.Equal(2, calls.Count);
            config.Position = 0;
            await window.ReadConfigurationAsync("second.txt", config);
            await window.AnalyzeRoutesAsync();
            Assert.Null(Row(0).RegistryText);
        }
        finally { window.Close(); }
    }
}
