using System.Net;
using KeeneticManager.Core;
using Xunit;

namespace KeeneticManager.Tests;

public class NetworkRegistryTests
{
    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("10.0.0.1/32")]
    [InlineData("192.0.2.0/24")]
    [InlineData("100.64.0.0/10")]
    [InlineData("172.0.0.0/8")]
    [InlineData("127.0.0.1/32")]
    [InlineData("169.254.0.0/16")]
    [InlineData("192.168.1.0/24")]
    [InlineData("224.0.0.0/4")]
    [InlineData("::1/128")]
    public async Task Non_public_or_mixed_ranges_never_leave_the_client(string prefix)
    {
        var handler = new RegistryHandler();
        using var http = new HttpClient(handler);
        var registry = new NetworkRegistry(http);
        await Assert.ThrowsAsync<ArgumentException>(() => registry.LookupAsync(IPNetwork.Parse(prefix), default));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Partial_registration_and_multiple_origins_keep_their_own_boundaries()
    {
        var handler = new RegistryHandler();
        using var http = new HttpClient(handler);
        var registry = new NetworkRegistry(http);
        var network = IPNetwork.Parse("9.9.9.0/24");
        var result = await registry.LookupAsync(network, default);
        Assert.Equal("Example", result.Block!.Name);
        Assert.False(result.Block.CoversRoute);
        Assert.Equal("9.9.9.127", result.Block.Last.ToString());
        Assert.True(result.Bgp!.CoversRoute);
        Assert.Equal("AS123, AS456", result.Bgp.Origins);
        Assert.Same(result, await registry.LookupAsync(network, default));
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, url => Assert.EndsWith("9.9.9.0", url));
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("invalid")]
    [InlineData("foreign")]
    [InlineData("redirect")]
    public async Task Failed_registry_does_not_hide_bgp_or_cache_an_incomplete_result(string fault)
    {
        var handler = new RegistryHandler(fault);
        using var http = new HttpClient(handler);
        var registry = new NetworkRegistry(http);
        var network = IPNetwork.Parse("9.9.9.0/24");
        var result = await registry.LookupAsync(network, default);
        Assert.Null(result.Block);
        Assert.NotNull(result.Bgp);
        await registry.LookupAsync(network, default);
        Assert.Equal(4, handler.Requests.Count);
    }

    private sealed class RegistryHandler(string? fault = null) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            if (request.RequestUri.Host == "stat.ripe.net")
                return Reply("""{"data":{"prefix":"9.9.9.0/24","asns":[123,"456"]}}""");
            Assert.Equal("rdap.arin.net", request.RequestUri.Host);
            return fault switch
            {
                "offline" => throw new HttpRequestException(),
                "invalid" => Reply("not json"),
                "foreign" => Reply("""{"startAddress":"1.1.1.0","endAddress":"1.1.1.255","name":"Foreign"}"""),
                "redirect" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
                    { Headers = { Location = new Uri("https://example.org/") } }),
                _ => Reply("""{"startAddress":"9.9.9.0","endAddress":"9.9.9.127","name":"Block","entities":[{"roles":["registrant"],"vcardArray":["vcard",[["fn",{},"text","Example"]]]}]}""")
            };
        }

        private static Task<HttpResponseMessage> Reply(string json) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}
