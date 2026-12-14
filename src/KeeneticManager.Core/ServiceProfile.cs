using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace KeeneticManager.Core;

public sealed class ServiceProfile
{
    public static IReadOnlyList<string> LegacyCatalogNames { get; } = Array.AsReadOnly(new[] { "Google", "Telegram", "YouTube" });
    public string Name { get; }
    public string DisplayName => DisplayLabel(Name);
    public IReadOnlyList<string> Domains { get; private init; } = [];
    public CustomServiceSnapshot? Snapshot { get; private init; }
    public bool IsCatalog { get; private init; }

    // Точка запрещена в пользовательских именах. Экранируем также разделитель владельцев «+».
    internal static string CatalogId(string folder)
    {
        if (LegacyCatalogNames.Contains(folder)) return folder;
        if (folder.Length == 0 || !folder.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ' ' or '+' or '(' or ')' or '.'))
            throw new InvalidDataException("Unexpected service folder.");
        var key = "RB." + string.Concat(folder.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c.ToString() : $".{(int)c:X2}"));
        if (key.Length > 48) throw new InvalidDataException("Service identifier too long.");
        return key;
    }

    public static bool IsCatalogId(string name) => LegacyCatalogNames.Contains(name) ||
        name.StartsWith("RB.", StringComparison.Ordinal) && name.Length is > 3 and <= 48 &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public static string DisplayLabel(string name) => IsCatalogId(name) && name.StartsWith("RB.", StringComparison.Ordinal)
        ? name[3..].Replace(".20", " ").Replace(".2B", "+").Replace(".28", "(").Replace(".29", ")").Replace(".2E", ".")
        : name;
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

    internal static ServiceProfile Parse(string name, string content, string[]? domains = null)
    {
        if (!IsCatalogId(name)) throw new ArgumentOutOfRangeException(nameof(name));
        var networks = new HashSet<IPNetwork>();
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("REM ", StringComparison.OrdinalIgnoreCase)) continue;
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
        return Create(name, content, networks, domains, isCatalog: true);
    }

    internal static ServiceProfile FromAssignedNetworks(string name, HashSet<IPNetwork> networks) =>
        Create(name, string.Join('\n', networks.OrderBy(Start).ThenBy(n => n.PrefixLength)), networks);

    public static ServiceProfile FromSavedProfile(string name, string content)
    {
        var snapshot = CustomServiceSnapshot.Read(content);
        var addresses = snapshot.Answers.SelectMany(answer => answer.Addresses);
        var profile = FromNetworks(name, snapshot.Networks + "\n" + string.Join('\n', addresses));
        return new ServiceProfile(name, content, profile.Networks)
        {
            Snapshot = snapshot,
            Domains = Array.AsReadOnly(snapshot.Answers.Select(answer => answer.Domain).ToArray())
        };
    }

    public static bool ValidCustomName(string name) =>
        IsValidName(name) && !LegacyCatalogNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    public static ServiceProfile FromNetworks(string name, string content)
    {
        if (!ValidCustomName(name))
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

    private static ServiceProfile Create(string name, string content, HashSet<IPNetwork> networks, string[]? domains = null, bool isCatalog = false)
    {
        if (networks.Count == 0) throw new InvalidDataException("Empty service profile.");
        var ordered = networks.OrderBy(n => Start(n)).ThenBy(n => n.PrefixLength);
        var distinct = new List<IPNetwork>();
        foreach (var network in ordered)
            if (distinct.Count == 0 || !distinct[^1].Contains(network.BaseAddress))
                distinct.Add(network);
        return new ServiceProfile(name, content, distinct.AsReadOnly()) { Domains = Array.AsReadOnly(domains ?? []), IsCatalog = isCatalog };
    }

    internal static uint Start(IPNetwork network)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!network.BaseAddress.TryWriteBytes(bytes, out _)) throw new ArgumentException("Expected IPv4.", nameof(network));
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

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
