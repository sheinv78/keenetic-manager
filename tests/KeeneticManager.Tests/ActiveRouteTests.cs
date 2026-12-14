using System.Net;
using System.Text;
using KeeneticManager.Core.Router;
using Xunit;

namespace KeeneticManager.Tests;

public class ActiveRouteTests
{
    [Fact]
    public async Task Read_preserves_order_and_parallel_paths_in_the_active_table()
    {
        const string table = """
            [
              {"destination":"0.0.0.0/0","gateway":"192.0.2.1","interface":"ISP","metric":10},
              {"destination":"0.0.0.0","mask":"0.0.0.0","gateway":"198.51.100.1","interface":"Backup","metric":"20"},
              {"destination":"203.0.113.0","mask":"255.255.255.0","interface":"Wireguard0"},
              {"destination":"198.51.100.7","gateway":null,"interface":"Bridge0"}
            ]
            """;
        using var client = CreateClient(table);

        var routes = await client.ReadActiveRoutesAsync();

        Assert.Equal(new[]
        {
            new ActiveRoute("0.0.0.0/0", "ISP", "192.0.2.1", 10),
            new ActiveRoute("0.0.0.0/0", "Backup", "198.51.100.1", 20),
            new ActiveRoute("203.0.113.0/24", "Wireguard0", "", null),
            new ActiveRoute("198.51.100.7/32", "Bridge0", "", null)
        }, routes);
    }

    [Fact]
    public async Task Empty_routing_table_has_no_rows()
    {
        using var client = CreateClient("[]");
        Assert.Empty(await client.ReadActiveRoutesAsync());
    }

    [Theory]
    [InlineData("<html>sign in</html>")]
    [InlineData("""{"status":"error"}""")]
    [InlineData("""[{"interface":"ISP"}]""")]
    [InlineData("""[{"destination":"default","interface":"\uD800"}]""")]
    [InlineData("""[{"destination":"default","metric":"\uDC00"}]""")]
    [InlineData("""[{"destination":"2001:db8::/32"}]""")]
    [InlineData("""[{"destination":"192.0.2.0","mask":"255.0.255.0"}]""")]
    public async Task Malformed_routing_table_is_reported_as_invalid(string body)
    {
        using var client = CreateClient(body);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadActiveRoutesAsync());
        Assert.Equal(RouterError.InvalidResponse, error.Kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, RouterError.AuthenticationFailed)]
    [InlineData(HttpStatusCode.Forbidden, RouterError.AccessDenied)]
    [InlineData(HttpStatusCode.NotFound, RouterError.UnsupportedProtocol)]
    public async Task Http_failure_is_reported_before_reading_the_table(HttpStatusCode status, RouterError kind)
    {
        using var client = CreateClient("unrelated response body", status);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadActiveRoutesAsync());
        Assert.Equal(kind, error.Kind);
    }

    private static RouterClient CreateClient(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(new Uri("https://192.0.2.1:8443/"), new RoutingTableHandler(body, status));

    private sealed class RoutingTableHandler(string body, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(new Uri("https://192.0.2.1:8443/rci/show/ip/route"), request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
