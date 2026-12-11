using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace KeeneticManager.Core;

public sealed class ServiceProfile
{
    public static IReadOnlyList<string> Catalog { get; } = Array.AsReadOnly(new[] { "Google", "Telegram", "YouTube" });
    private static readonly HttpClient CatalogClient = new() { MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    public string Name { get; }
    public string Fingerprint { get; }
    public IReadOnlyList<IPNetwork> Networks { get; }
    internal static bool IsValidName(string name) => name.Length is > 0 and <= 48 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private ServiceProfile(string name, string content, IReadOnlyList<IPNetwork> networks)
    {
        Name = name;
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        Networks = networks;
    }

    public static async Task<ServiceProfile> DownloadAsync(string name, CancellationToken token)
    {
        if (!Catalog.Contains(name)) throw new ArgumentOutOfRangeException(nameof(name));
        var path = name switch
        {
            "Google" => "Google/All_Google.bat",
            "Telegram" => "Telegram/telegram.bat",
            "YouTube" => "Youtube/Youtube.bat",
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        var url = $"https://raw.githubusercontent.com/RockBlack-VPN/ip-address/main/Global/{path}";
        var content = await CatalogClient.GetStringAsync(url, token).ConfigureAwait(false);
        return Parse(name, content);
    }

    internal static ServiceProfile Parse(string name, string content)
    {
        if (!Catalog.Contains(name)) throw new ArgumentOutOfRangeException(nameof(name));
        var networks = new HashSet<IPNetwork>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length != 6 || !words[0].Equals("route", StringComparison.OrdinalIgnoreCase) ||
                !words[1].Equals("add", StringComparison.OrdinalIgnoreCase) ||
                !words[3].Equals("mask", StringComparison.OrdinalIgnoreCase) || words[5] != "0.0.0.0")
                throw new InvalidDataException("Unexpected service route format.");
            var row = RouteReport.Read(new StringReader($"ip route {words[2]} {words[4]} ISP")).Routes.SingleOrDefault();
            if (row == null || row.Parameters != "ISP" || row.Network == "0.0.0.0/0")
                throw new InvalidDataException("Invalid service network.");
            networks.Add(IPNetwork.Parse(row.Network));
        }
        return Create(name, content, networks);
    }

    public static ServiceProfile FromNetworks(string name, string content)
    {
        if (!IsValidName(name) || Catalog.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid custom service name.");
        var networks = new HashSet<IPNetwork>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line.Any(char.IsWhiteSpace)) throw new InvalidDataException("Expected one IPv4 network per line.");
            var row = RouteReport.Read(new StringReader($"ip route {line} ISP")).Routes.SingleOrDefault();
            if (row == null || row.Network == "0.0.0.0/0") throw new InvalidDataException("Invalid IPv4 network.");
            networks.Add(IPNetwork.Parse(row.Network));
        }
        return Create(name, content, networks);
    }

    private static ServiceProfile Create(string name, string content, HashSet<IPNetwork> networks)
    {
        if (networks.Count == 0) throw new InvalidDataException("Empty service profile.");
        var ordered = networks.OrderBy(n => Start(n)).ThenBy(n => n.PrefixLength);
        var distinct = new List<IPNetwork>();
        foreach (var network in ordered)
            if (distinct.Count == 0 || !distinct[^1].Contains(network.BaseAddress))
                distinct.Add(network);
        return new ServiceProfile(name, content, distinct.AsReadOnly());
    }

    internal static uint Start(IPNetwork network) => BinaryPrimitives.ReadUInt32BigEndian(network.BaseAddress.GetAddressBytes());

    // Networks is sorted by start address; Create removes duplicates and nested ranges.
    public ulong CoveredAddresses(IPNetwork network)
    {
        if (network.BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("Expected an IPv4 network.", nameof(network));
        ulong start = Start(network);
        ulong end = start + (1UL << (32 - network.PrefixLength));
        int low = 0, high = Networks.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (Start(Networks[mid]) < start) low = mid + 1;
            else high = mid;
        }

        ulong covered = 0;
        for (int i = Math.Max(0, low - 1); i < Networks.Count; i++)
        {
            ulong from = Start(Networks[i]);
            if (from >= end) break;
            ulong to = from + (1UL << (32 - Networks[i].PrefixLength));
            if (to > start)
                covered += Math.Min(end, to) - Math.Max(start, from);
        }
        return covered;
    }

    internal bool Overlaps(IPNetwork network)
    {
        var end = Start(network) | (uint)((ulong)uint.MaxValue >> network.PrefixLength);
        int low = 0, high = Networks.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (Start(Networks[middle]) <= end) low = middle + 1;
            else high = middle;
        }
        return low > 0 && (network.Contains(Networks[low - 1].BaseAddress) || Networks[low - 1].Contains(network.BaseAddress));
    }
}
