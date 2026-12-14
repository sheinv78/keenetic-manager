using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Numerics;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Core;

public sealed record StaticRoute(int Line, string Network, string Parameters, int? FirstOccurrence)
{
    public RouteFields Fields { get; } = RouteFields.Read(Parameters);
}

public sealed record RouteFields(string Exit, string Options, string Comment)
{
    internal const string OwnerPrefix = "KM:";

    public string[] ServiceOwners()
    {
        if (!Comment.StartsWith(OwnerPrefix, StringComparison.Ordinal)) return [];
        var names = Comment[OwnerPrefix.Length..].Split('+');
        return names.All(name => ServiceProfile.IsValidName(name) || ServiceProfile.IsCatalogId(name)) ? names : [];
    }

    public string DisplayExit => RouterText.ForDisplay(Exit);
    public string DisplayOptions => RouterText.ForDisplay(Options);
    public string DisplayComment => RouterText.ForDisplay(Comment);

    internal static RouteFields Read(string tail)
    {
        var tokens = tail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var comment = Array.FindIndex(tokens, token => token.StartsWith('!'));
        var end = comment >= 0 ? comment : tokens.Length;
        var count = end == 0 ? 0 : 1;
        if (end > 1 && IPAddress.TryParse(tokens[0], out _) && tokens[1] is not ("auto" or "reject" or "metric") &&
            !int.TryParse(tokens[1], out _))
            count = 2;
        return new RouteFields(string.Join(' ', tokens, 0, count), string.Join(' ', tokens, count, end - count),
            comment < 0 ? "" : string.Join(' ', tokens[comment..])[1..].Trim());
    }
}

public sealed record SnapshotService(string Name, string Exit, int RouteCount, int CommentCount)
{
    public bool HasBinding => RouteCount > CommentCount;
}

public sealed record RouteReport(IReadOnlyList<StaticRoute> Routes, int Skipped)
{
    public IReadOnlyList<SnapshotService> ReadServices()
    {
        var counts = new Dictionary<(string Name, string Exit), (int Total, int Comments)>();
        foreach (var route in Routes)
        {
            var label = route.Fields.Comment;
            if (label.Length == 0) continue;
            // Ordinary comments are for display only. Only KM/KM2 carry ownership.
            var managed = ServiceOwnership.IsManaged(label);
            var names = managed ? RouteDraft.Owners(route) : label.Split('+', StringSplitOptions.TrimEntries);
            if (!managed && !names.All(ServiceProfile.IsValidName)) continue;
            foreach (var name in names.Distinct(StringComparer.Ordinal))
            {
                if (!managed && name.All(char.IsAsciiDigit)) continue;
                var key = (name, route.Fields.Exit);
                var (total, comments) = counts.GetValueOrDefault(key);
                counts[key] = (total + 1, managed ? comments : comments + 1);
            }
        }
        return counts.OrderBy(pair => pair.Key.Name, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.Exit, StringComparer.Ordinal)
            .Select(pair => new SnapshotService(pair.Key.Name, pair.Key.Exit, pair.Value.Total, pair.Value.Comments)).ToArray();
    }

    public static RouteReport Read(TextReader reader)
    {
        var routes = new List<StaticRoute>();
        var firstLines = new Dictionary<(string Network, string Parameters), int>();
        int skipped = 0;
        int lineNumber = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            var trimmed = line.TrimStart();
            if (!trimmed.StartsWith("ip", StringComparison.Ordinal) &&
                !trimmed.StartsWith("ipv6", StringComparison.Ordinal))
                continue;

            var words = trimmed.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 2 || words[1] != "route" || words[0] is not ("ip" or "ipv6"))
                continue;

            // Вложенные команды относятся к своему контексту.
            if (line.Length != trimmed.Length || words[0] != "ip" || words.Length < 4 ||
                !TryReadDestination(words[2], words[3], out var network, out var parameters))
            {
                skipped++;
                continue;
            }

            var key = (network, parameters);
            int? first = firstLines.TryAdd(key, lineNumber) ? null : firstLines[key];
            routes.Add(new StaticRoute(lineNumber, network, parameters, first));
        }
        return new RouteReport(routes, skipped);
    }

    internal static bool TryReadDestination(string destination, string tail, out string network, out string parameters)
    {
        network = "";
        parameters = tail.Trim();
        if (destination == "default")
        {
            network = "0.0.0.0/0";
            return parameters.Length > 0;
        }

        var parts = destination.Split('/');
        if (parts.Length > 2 || !TryReadAddress(parts[0], out var address))
            return false;

        int length = 32;
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out length) || length > 32)
                return false;
        }
        else
        {
            var fields = parameters.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 && TryReadAddress(fields[0], out var mask) &&
                (mask == 0 || (mask & 0x80000000u) != 0) && IsNetworkMask(mask))
            {
                length = BitOperations.PopCount(mask);
                parameters = fields[1].Trim();
            }
        }

        uint prefixMask = length == 0 ? 0u : uint.MaxValue << (32 - length);
        if ((address & prefixMask) != address)
            return false;
        network = $"{parts[0]}/{length}";
        return parameters.Length > 0;
    }

    private static bool IsNetworkMask(uint mask)
    {
        uint hostBits = ~mask;
        return (hostBits & unchecked(hostBits + 1)) == 0;
    }

    private static bool TryReadAddress(string value, out uint address)
    {
        address = 0;
        if (!IPAddress.TryParse(value, out var parsed) ||
            parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || parsed.ToString() != value)
            return false;
        address = BinaryPrimitives.ReadUInt32BigEndian(parsed.GetAddressBytes());
        return true;
    }
}
