using System.Net;
using System.Net.Sockets;
using KeeneticManager.Core.Discovery;
using Xunit;

namespace KeeneticManager.Tests;

public class DiscoveryTests
{
    [Fact]
    public async Task Discovery_returns_distinct_https_candidates_with_sources()
    {
        var environment = new FakeEnvironment
        {
            Gateways =
            [
                new(IPAddress.Parse("192.168.10.1"), "Ethernet"),
                new(IPAddress.Parse("192.168.10.1"), "Wi-Fi"),
                new(IPAddress.Any, "Empty")
            ],
            Resolve = (hostname, _) => hostname == "my.keenetic.net"
                ? Task.FromResult(new[] { IPAddress.Parse("192.168.10.1") })
                : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound))
        };
        var discovery = new RouterDiscovery(environment, TimeSpan.FromSeconds(1));

        var candidates = await discovery.FindAsync();

        Assert.Equal(2, candidates.Count);
        var gateway = Assert.Single(candidates, candidate => candidate.Address.Host == "192.168.10.1");
        Assert.Equal("https", gateway.Address.Scheme);
        Assert.Equal(new[] { "Ethernet", "Wi-Fi" }, gateway.Sources);
        Assert.Contains(candidates, candidate => candidate.Address.Host == "my.keenetic.net");
        Assert.DoesNotContain(candidates, candidate => candidate.Address.Host == "my.netcraze.net");
    }

    [Fact]
    public async Task Discovery_returns_gateway_and_completed_name_when_dns_times_out()
    {
        var never = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var environment = new FakeEnvironment
        {
            Gateways = [new(IPAddress.Parse("192.168.1.1"), "Wi-Fi")],
            Resolve = (hostname, _) => hostname == "my.keenetic.net"
                ? Task.FromResult(new[] { IPAddress.Parse("192.168.1.1") })
                : never.Task
        };
        var discovery = new RouterDiscovery(environment, TimeSpan.FromMilliseconds(50));

        var candidates = await discovery.FindAsync();

        Assert.Equal(2, candidates.Count);
        Assert.Contains(candidates, candidate => candidate.Address.Host == "192.168.1.1");
        Assert.Contains(candidates, candidate => candidate.Address.Host == "my.keenetic.net");
    }

    [Fact]
    public async Task Cancelling_discovery_stops_waiting_for_names()
    {
        var never = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var environment = new FakeEnvironment { Resolve = (_, _) => never.Task };
        var discovery = new RouterDiscovery(environment, TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();

        var search = discovery.FindAsync(cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
    }

    [Fact]
    public async Task Discovery_returns_ipv6_gateway()
    {
        var environment = new FakeEnvironment
        {
            Gateways = [new(IPAddress.Parse("2001:db8::1"), "IPv6")],
            Resolve = (_, _) => Task.FromResult(Array.Empty<IPAddress>())
        };

        var candidate = Assert.Single(await new RouterDiscovery(environment, TimeSpan.FromSeconds(1)).FindAsync());

        Assert.Equal("https://[2001:db8::1]/", candidate.Address.AbsoluteUri);
    }

    [Fact]
    public async Task Discovery_preserves_ipv6_gateway_scope()
    {
        var environment = new FakeEnvironment
        {
            Gateways =
            [
                new(IPAddress.Parse("fe80::1%12"), "Ethernet"),
                new(IPAddress.Parse("fe80::1%13"), "Wi-Fi")
            ]
        };

        var candidates = await new RouterDiscovery(environment, TimeSpan.FromSeconds(1)).FindAsync();

        Assert.Equal(2, candidates.Count);
        Assert.Contains(candidates, candidate => candidate.Address.DnsSafeHost == "fe80::1%12");
        Assert.Contains(candidates, candidate => candidate.Address.DnsSafeHost == "fe80::1%13");
    }

    [Theory]
    [InlineData(true, true, "https")]
    [InlineData(false, true, "http")]
    [InlineData(false, false, null)]
    public async Task Discovery_offers_a_responding_endpoint(bool httpsAvailable, bool httpAvailable, string? expectedScheme)
    {
        var attempted = new List<string>();
        var environment = new FakeEnvironment
        {
            Gateways = [new(IPAddress.Parse("192.168.2.1"), "Wi-Fi")],
            Probe = (address, _) =>
            {
                attempted.Add(address.Scheme);
                return Task.FromResult(address.Scheme == "https" ? httpsAvailable : httpAvailable);
            }
        };
        var candidates = await new RouterDiscovery(environment, TimeSpan.FromSeconds(1)).FindAsync();
        Assert.Equal(httpsAvailable ? new[] { "https" } : new[] { "https", "http" }, attempted);
        if (expectedScheme == null)
            Assert.Empty(candidates);
        else
            Assert.Equal(expectedScheme + "://192.168.2.1/", Assert.Single(candidates).Address.AbsoluteUri);
    }

    private sealed class FakeEnvironment : IRouterDiscoveryEnvironment
    {
        public IReadOnlyList<GatewayAddress> Gateways { get; init; } = [];

        public Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; init; } =
            (_, _) => Task.FromResult(Array.Empty<IPAddress>());

        public IReadOnlyList<GatewayAddress> GetGateways() => Gateways;

        public Func<Uri, CancellationToken, Task<bool>> Probe { get; init; } = (_, _) => Task.FromResult(true);

        public Task<bool> RespondsToRouterLoginAsync(Uri address, CancellationToken cancellationToken) =>
            Probe(address, cancellationToken);

        public Task<IPAddress[]> ResolveAsync(string hostname, CancellationToken cancellationToken) =>
            Resolve(hostname, cancellationToken);
    }
}
