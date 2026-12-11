using System.Buffers.Binary;
using System.Net;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Core;

public enum SplitIssue { Source, MultipleExits, OtherDemand, Priority }
public sealed record ReplacementPrefix(IPNetwork Network, string[] Owners);
public sealed record PartialRoutePreview(StaticRoute Source, SplitIssue? Issue,
    IReadOnlyList<ReplacementPrefix> Parts, IReadOnlyList<StaticRoute> Related)
{
    public string ParametersFor(ReplacementPrefix part) =>
        (Source.Fields.Exit + " " + Source.Fields.Options).TrimEnd() + " !" + RouteFields.OwnerPrefix + string.Join('+', part.Owners);

    private static IPNetwork NetworkAt(uint start, int prefix)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, start);
        return new IPNetwork(new IPAddress(bytes), prefix);
    }

    public static PartialRoutePreview Calculate(RouteReport snapshot, int line, IReadOnlyList<AssignedProfile> profiles)
    {
        var source = snapshot.Routes.First(r => r.Line == line);
        var original = IPNetwork.Parse(source.Network);
        var fields = source.Fields;
        var owners = fields.ServiceOwners().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (owners.Length == 0 || original.PrefixLength == 0 || fields.Options is not ("" or "auto") ||
            !RouteDraft.IsInterface(fields.Exit) || fields.Exit == "reject")
            return new(source, SplitIssue.Source, [], [source]);

        var byName = profiles.ToDictionary(p => p.Name, StringComparer.Ordinal);
        // Keep unselected owners on their original coverage. New demand or a changed exit
        // belongs to the profile comparison and cannot be resolved by splitting this rule.
        foreach (var assignment in profiles.Where(p => p.Profile.Overlaps(original)))
        {
            if (!owners.Contains(assignment.Name) || assignment.Exit != fields.Exit)
                return new(source, SplitIssue.OtherDemand, [], []);
        }

        var nested = new Dictionary<IPNetwork, StaticRoute>();
        foreach (var route in snapshot.Routes)
        {
            if (route.Line == line) continue;
            var network = IPNetwork.Parse(route.Network);
            if (network.PrefixLength < original.PrefixLength || !original.Contains(network.BaseAddress)) continue;
            if (network == original || route.Fields.Options is not ("" or "auto") || !nested.TryAdd(network, route))
                return new(source, SplitIssue.MultipleExits, [], [route]);
        }

        var parts = new List<ReplacementPrefix>();
        void Split(IPNetwork block)
        {
            ulong size = 1UL << (32 - block.PrefixLength);
            var retained = new List<string>();
            foreach (var owner in owners)
            {
                ulong covered = byName.TryGetValue(owner, out var assignment) ? assignment.Profile.CoveredAddresses(block) : size;
                if (covered > 0 && covered < size)
                {
                    uint start = ServiceProfile.Start(block);
                    Split(new IPNetwork(block.BaseAddress, block.PrefixLength + 1));
                    Split(NetworkAt(start + (uint)(size / 2), block.PrefixLength + 1));
                    return;
                }
                if (covered == size) retained.Add(owner);
            }
            parts.Add(new(block, retained.ToArray()));
        }
        Split(original);

        // A replacement may cover an existing exception, but must never outrank or tie it.
        foreach (var part in parts.Where(p => p.Owners.Length > 0))
        {
            uint start = ServiceProfile.Start(part.Network);
            for (int length = part.Network.PrefixLength; length > original.PrefixLength; length--)
            {
                uint mask = uint.MaxValue << (32 - length);
                var ancestor = NetworkAt(start & mask, length);
                if (nested.TryGetValue(ancestor, out var exception))
                    return new(source, SplitIssue.Priority, [], [exception]);
            }
        }
        return new(source, null, parts, nested.Values.OrderBy(r => r.Line).ToArray());
    }
}
