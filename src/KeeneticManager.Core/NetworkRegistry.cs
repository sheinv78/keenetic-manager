using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace KeeneticManager.Core;

public sealed record Registration(string Registry, string Name, IPAddress First, IPAddress Last, bool CoversRoute);
public sealed record Announcement(IPNetwork Prefix, string Origins, bool CoversRoute);
public sealed record RegistryResult(DateTimeOffset CheckedAt, Registration? Block, Announcement? Bgp);

public sealed class NetworkRegistry
{
    private static readonly HttpClient Shared = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 1024 * 1024
    };
    private static readonly IPNetwork[] Excluded = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
        "192.0.0.0/24", "192.0.2.0/24", "192.31.196.0/24", "192.52.193.0/24", "192.88.99.0/24",
        "192.168.0.0/16", "192.175.48.0/24", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24",
        "224.0.0.0/4", "240.0.0.0/4"
    }.Select(IPNetwork.Parse).ToArray();

    private readonly HttpClient http;
    private readonly Dictionary<IPNetwork, RegistryResult> cache = [];

    public NetworkRegistry() : this(Shared) { }
    internal NetworkRegistry(HttpClient client) => http = client;

    public static bool IsPublic(IPNetwork network) =>
        network.BaseAddress.AddressFamily == AddressFamily.InterNetwork &&
        !Excluded.Any(block => block.Contains(network.BaseAddress) || network.Contains(block.BaseAddress));

    public async Task<RegistryResult> LookupAsync(IPNetwork network, CancellationToken token)
    {
        if (!IsPublic(network)) throw new ArgumentException("Expected a public IPv4 network.", nameof(network));
        token.ThrowIfCancellationRequested();
        lock (cache)
            if (cache.TryGetValue(network, out var hit) && DateTimeOffset.UtcNow - hit.CheckedAt < TimeSpan.FromMinutes(30))
                return hit;

        var rdap = TryReadAsync(() => ReadBlockAsync(network, token), token);
        var bgp = TryReadAsync(() => ReadBgpAsync(network, token), token);
        await Task.WhenAll(rdap, bgp).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var result = new RegistryResult(DateTimeOffset.UtcNow, await rdap, await bgp);
        if (result is { Block: not null, Bgp: not null })
            lock (cache) cache[network] = result;
        return result;
    }

    private static async Task<T?> TryReadAsync<T>(Func<Task<T?>> read, CancellationToken token) where T : class
    {
        try { return await read().ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException
            or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    private async Task<Registration?> ReadBlockAsync(IPNetwork network, CancellationToken token)
    {
        var address = network.BaseAddress;
        var url = new Uri($"https://rdap.arin.net/registry/ip/{address}");
        for (int i = 0; i < 3; i++)
        {
            using var response = await http.GetAsync(url, token).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                if (response.Headers.Location is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } next ||
                    next.Host is not ("rdap.arin.net" or "rdap.db.ripe.net" or "rdap.apnic.net" or "rdap.lacnic.net" or "rdap.afrinic.net"))
                    return null;
                url = next;
                continue;
            }
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            var root = json.RootElement;
            if (!IPAddress.TryParse(root.GetProperty("startAddress").GetString(), out var first) ||
                !IPAddress.TryParse(root.GetProperty("endAddress").GetString(), out var last) ||
                first.AddressFamily != address.AddressFamily || last.AddressFamily != address.AddressFamily ||
                first.GetAddressBytes().AsSpan().SequenceCompareTo(address.GetAddressBytes()) > 0 ||
                last.GetAddressBytes().AsSpan().SequenceCompareTo(address.GetAddressBytes()) < 0) return null;

            var name = Registrant(root) ?? (root.TryGetProperty("name", out var label) ? label.GetString() : null);
            if (string.IsNullOrWhiteSpace(name) || name.Length > 160 || name.Any(char.IsControl)) return null;
            var end = ServiceProfile.Start(network) + (1UL << (32 - network.PrefixLength)) - 1;
            return new(url.Host, name, first, last, ServiceProfile.Start(new IPNetwork(last, 32)) >= end);
        }
        return null;
    }

    private static string? Registrant(JsonElement root)
    {
        if (!root.TryGetProperty("entities", out var entities)) return null;
        foreach (var entity in entities.EnumerateArray())
        {
            if (!entity.TryGetProperty("roles", out var roles) || !roles.EnumerateArray().Any(role => role.GetString() == "registrant") ||
                !entity.TryGetProperty("vcardArray", out var card) || card.GetArrayLength() < 2) continue;
            foreach (var field in card[1].EnumerateArray())
                if (field.GetArrayLength() >= 4 && field[0].GetString() == "fn") return field[3].GetString();
        }
        return null;
    }

    private async Task<Announcement?> ReadBgpAsync(IPNetwork network, CancellationToken token)
    {
        var url = $"https://stat.ripe.net/data/network-info/data.json?resource={network.BaseAddress}";
        using var json = JsonDocument.Parse(await http.GetByteArrayAsync(url, token).ConfigureAwait(false));
        var data = json.RootElement.GetProperty("data");
        if (!IPNetwork.TryParse(data.GetProperty("prefix").GetString(), out var prefix) ||
            !prefix.Contains(network.BaseAddress)) return null;
        var origins = data.GetProperty("asns").EnumerateArray().Select(item => item.ToString())
            .Where(value => uint.TryParse(value, out _)).Select(value => "AS" + value).Distinct().ToArray();
        return origins.Length == 0 ? null : new(prefix, string.Join(", ", origins), prefix.PrefixLength <= network.PrefixLength);
    }
}
