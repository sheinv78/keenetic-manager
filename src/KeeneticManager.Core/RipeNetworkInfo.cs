using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace KeeneticManager.Core;

public sealed record RipeNetworkInfo(IPAddress Address, IPNetwork? Prefix, IReadOnlyList<uint> Asns, DateTimeOffset Retrieved)
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 64 * 1024 };

    // Exclude special-purpose IPv4 blocks, multicast and reserved space, including
    // routes that contain any of them. Only the base address is sent to RIPEstat.
    private static readonly IPNetwork[] Excluded = (
        "0.0.0.0/8 10.0.0.0/8 100.64.0.0/10 127.0.0.0/8 169.254.0.0/16 172.16.0.0/12 " +
        "192.0.0.0/24 192.0.2.0/24 192.31.196.0/24 192.52.193.0/24 192.88.99.0/24 " +
        "192.168.0.0/16 192.175.48.0/24 198.18.0.0/15 198.51.100.0/24 203.0.113.0/24 " +
        "224.0.0.0/4 240.0.0.0/4").Split(' ').Select(s => IPNetwork.Parse(s)).ToArray();

    public static bool CanQuery(IPNetwork route) => route.BaseAddress.AddressFamily == AddressFamily.InterNetwork &&
        !Excluded.Any(block => block.Contains(route.BaseAddress) || route.Contains(block.BaseAddress));

    public static async Task<RipeNetworkInfo> LookupAsync(IPNetwork route, CancellationToken token)
    {
        if (!CanQuery(route)) throw new ArgumentException("Expected a public IPv4 network.", nameof(route));
        var uri = new Uri($"https://stat.ripe.net/data/network-info/data.json?resource={route.BaseAddress}");
        var bytes = await Client.GetByteArrayAsync(uri, token);
        return Parse(bytes, route.BaseAddress);
    }

    internal static RipeNetworkInfo Parse(byte[] bytes, IPAddress address)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var status) ||
            status.ValueKind != JsonValueKind.String || !status.ValueEquals("ok") || !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("prefix", out var prefix) ||
            !data.TryGetProperty("asns", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid RIPEstat response.");

        if ((prefix.ValueKind == JsonValueKind.Null || prefix.ValueKind == JsonValueKind.String && prefix.GetString() == "")
            && values.GetArrayLength() == 0) return new(address, null, [], DateTimeOffset.UtcNow);
        if (prefix.ValueKind != JsonValueKind.String || !IPNetwork.TryParse(prefix.GetString(), out var network) ||
            !network.Contains(address))
            throw new InvalidDataException("Unexpected RIPEstat prefix.");
        var asns = new List<uint>();
        foreach (var value in values.EnumerateArray())
        {
            if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                !uint.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var asn) || asn == 0)
                throw new InvalidDataException("Invalid announcing ASN.");
            asns.Add(asn);
        }
        return new(address, network, asns.Distinct().ToArray(), DateTimeOffset.UtcNow);
    }
}
