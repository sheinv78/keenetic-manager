using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace KeeneticManager.Core.Discovery;

public sealed record GatewayAddress(IPAddress Address, string InterfaceName);

public interface IRouterDiscoveryEnvironment
{
    IReadOnlyList<GatewayAddress> GetGateways();

    Task<IPAddress[]> ResolveAsync(string hostname, CancellationToken cancellationToken);

    Task<bool> RespondsToRouterLoginAsync(Uri address, CancellationToken cancellationToken);
}

public sealed class RouterDiscovery
{
    private static readonly string[] LocalHostnames = ["my.keenetic.net", "my.netcraze.net"];
    private readonly IRouterDiscoveryEnvironment environment;
    private readonly TimeSpan timeout;

    public RouterDiscovery() : this(new SystemRouterDiscoveryEnvironment(), TimeSpan.FromSeconds(3))
    {
    }

    public RouterDiscovery(IRouterDiscoveryEnvironment environment, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        this.environment = environment;
        this.timeout = timeout;
    }

    public async Task<IReadOnlyList<RouterCandidate>> FindAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var gateway in environment.GetGateways())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IPAddress.Any.Equals(gateway.Address) || IPAddress.IPv6Any.Equals(gateway.Address))
                continue;
            var uri = new UriBuilder(Uri.UriSchemeHttps, gateway.Address.ToString()).Uri;
            AddCandidate(candidates, uri, gateway.InterfaceName);
        }

        using var searchTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        searchTimeout.CancelAfter(timeout);
        var searches = LocalHostnames.Select(hostname => ResolveCandidateAsync(hostname, searchTimeout.Token)).ToArray();
        try
        {
            var resolved = await Task.WhenAll(searches).WaitAsync(searchTimeout.Token).ConfigureAwait(false);
            foreach (var hostname in resolved.Where(name => name is not null))
                AddCandidate(candidates, new UriBuilder(Uri.UriSchemeHttps, hostname!).Uri, hostname!);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            foreach (var search in searches)
            {
                if (search.IsCompletedSuccessfully && search.Result is { } hostname)
                    AddCandidate(candidates, new UriBuilder(Uri.UriSchemeHttps, hostname).Uri, hostname);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var probes = candidates.Select(pair => FindEndpointAsync(new Uri(pair.Key), pair.Value, cancellationToken));
        var endpoints = await Task.WhenAll(probes).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return endpoints.OfType<RouterCandidate>().OrderBy(candidate => candidate.Address.Scheme != Uri.UriSchemeHttps).ToArray();
    }

    private async Task<RouterCandidate?> FindEndpointAsync(Uri httpsAddress, List<string> sources, CancellationToken cancellationToken)
    {
        if (await environment.RespondsToRouterLoginAsync(httpsAddress, cancellationToken).ConfigureAwait(false))
            return new RouterCandidate(httpsAddress, sources.ToArray());

        var httpAddress = new UriBuilder(httpsAddress) { Scheme = Uri.UriSchemeHttp, Port = -1 }.Uri;
        if (await environment.RespondsToRouterLoginAsync(httpAddress, cancellationToken).ConfigureAwait(false))
            return new RouterCandidate(httpAddress, sources.ToArray());
        return null;
    }

    private async Task<string?> ResolveCandidateAsync(string hostname, CancellationToken cancellationToken)
    {
        try
        {
            var addresses = await environment.ResolveAsync(hostname, cancellationToken).ConfigureAwait(false);
            return addresses.Any(address => !IPAddress.Any.Equals(address) && !IPAddress.IPv6Any.Equals(address))
                ? hostname
                : null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static void AddCandidate(Dictionary<string, List<string>> candidates, Uri address, string source)
    {
        if (!candidates.TryGetValue(address.OriginalString, out var sources))
        {
            sources = [];
            candidates.Add(address.OriginalString, sources);
        }
        if (!sources.Contains(source, StringComparer.Ordinal))
            sources.Add(source);
    }
}

internal sealed class SystemRouterDiscoveryEnvironment : IRouterDiscoveryEnvironment
{
    private static readonly HttpClient ProbeClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    }) { Timeout = TimeSpan.FromSeconds(3) };

    public async Task<bool> RespondsToRouterLoginAsync(Uri address, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await ProbeClient.GetAsync(new Uri(address, "/auth"),
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.Unauthorized &&
                response.Headers.Contains("X-NDM-Realm") && response.Headers.Contains("X-NDM-Challenge");
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public IReadOnlyList<GatewayAddress> GetGateways()
    {
        var gateways = new List<GatewayAddress>();
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return gateways;
        }
        foreach (var network in interfaces)
        {
            if (network.OperationalStatus != OperationalStatus.Up ||
                network.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            try
            {
                var properties = network.GetIPProperties();
                foreach (var gateway in properties.GatewayAddresses)
                {
                    if (gateway.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    {
                        var address = gateway.Address;
                        if (address.IsIPv6LinkLocal && address.ScopeId == 0 &&
                            properties.GetIPv6Properties() is { } ipv6Properties)
                            address = new IPAddress(address.GetAddressBytes(), ipv6Properties.Index);
                        gateways.Add(new GatewayAddress(address, network.Name));
                    }
                }
            }
            catch (NetworkInformationException)
            {
                // Сетевой интерфейс мог исчезнуть во время поиска.
            }
        }
        return gateways;
    }

    public Task<IPAddress[]> ResolveAsync(string hostname, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(hostname, cancellationToken);
}
