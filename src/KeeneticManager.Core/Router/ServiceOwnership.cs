using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace KeeneticManager.Core.Router;

public sealed record ServiceRange(string Owner, IPNetwork Network);

public static class ServiceOwnership
{
    private const string Marker = "KM2:";
    private const int MaxLength = 96;

    public static bool IsSplit(string comment) => comment.StartsWith(Marker, StringComparison.Ordinal);
    public static bool IsManaged(string comment) => IsSplit(comment) || comment.StartsWith("KM:", StringComparison.Ordinal);

    private static bool Valid(string owner) => ServiceProfile.IsValidName(owner) || ServiceProfile.IsCatalogId(owner);

    public static IReadOnlyList<ServiceRange> Read(StaticRoute route)
    {
        var comment = route.Fields.Comment;
        if (!IsManaged(comment)) return [];
        var root = IPNetwork.Parse(route.Network);
        if (!IsSplit(comment))
        {
            var owners = comment[3..].Split('+');
            return owners.All(Valid) ? owners.Distinct().Select(owner => new ServiceRange(owner, root)).ToArray() : [];
        }

        if (comment.Length > MaxLength || comment.Length < 16 || comment[12] != ':') return [];
        var body = comment[13..];
        if (Checksum(root, body) != comment[4..12]) return [];
        var parts = new List<ServiceRange>();
        foreach (var item in body.Split('+'))
        {
            var pair = item.Split(':');
            if (pair.Length != 2 || !Valid(pair[0]) || !pair[1].StartsWith('r')) return [];
            var prefix = root.PrefixLength;
            uint start = ServiceProfile.Start(root);
            foreach (var bit in pair[1].AsSpan(1))
            {
                if (bit is not ('0' or '1') || prefix == 32) return [];
                if (bit == '1') start |= 1u << (31 - prefix);
                prefix++;
            }
            parts.Add(new(pair[0], Network(start, prefix)));
        }
        return Covers(root, parts) ? parts : [];
    }

    public static string[] OwnersAt(StaticRoute route, IPAddress address) =>
        Read(route).Where(part => part.Network.Contains(address)).Select(part => part.Owner).Distinct().ToArray();

    internal static IPNetwork Network(uint start, int length) =>
        new(new IPAddress(new byte[] { (byte)(start >> 24), (byte)(start >> 16), (byte)(start >> 8), (byte)start }), length);

    // После обрезки или переноса подписи на другую сеть нельзя считать её картой владельцев.
    private static string Checksum(IPNetwork root, string body) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{root}:{body}")))[..8];

    private static bool Covers(IPNetwork root, IEnumerable<ServiceRange> parts)
    {
        ulong cursor = ServiceProfile.Start(root);
        foreach (var part in parts.OrderBy(part => ServiceProfile.Start(part.Network)))
        {
            var range = part.Network;
            ulong start = ServiceProfile.Start(range);
            if (range.PrefixLength < root.PrefixLength || !root.Contains(range.BaseAddress) || start > cursor) return false;
            cursor = Math.Max(cursor, start + (1UL << (32 - range.PrefixLength)));
        }
        return cursor == ServiceProfile.Start(root) + (1UL << (32 - root.PrefixLength));
    }

    internal static string? Format(IPNetwork root, IReadOnlyList<ServiceRange> parts)
    {
        if (!Covers(root, parts)) return null;
        var sorted = parts.Distinct().OrderBy(part => part.Owner, StringComparer.Ordinal)
            .ThenBy(part => ServiceProfile.Start(part.Network)).ThenBy(part => part.Network.PrefixLength).ToArray();
        if (sorted.All(part => part.Network.Equals(root)))
            return "KM:" + string.Join('+', sorted.Select(part => part.Owner));

        // Относительный путь от корня: r — вся сеть, r0 и r1 — её половины.
        var fields = new List<string>();
        foreach (var part in sorted)
        {
            var bits = new StringBuilder("r");
            var start = ServiceProfile.Start(part.Network);
            for (int bit = root.PrefixLength; bit < part.Network.PrefixLength; bit++)
                bits.Append((start >> (31 - bit)) & 1);
            fields.Add(part.Owner + ":" + bits);
        }
        var body = string.Join('+', fields);
        var comment = Marker + Checksum(root, body) + ":" + body;
        return comment.Length <= MaxLength ? comment : null;
    }
}
