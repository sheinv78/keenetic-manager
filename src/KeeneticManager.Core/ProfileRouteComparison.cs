using System.Net;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Core;

public sealed record AssignedProfile(ServiceProfile Profile, string Exit)
{
    public string Name => Profile.Name;
}

public enum CoverageDifference { Covered, Missing, OtherExit, DefaultOnly, ProfileConflict, Review }

public sealed record ProfileRange(string Network, IReadOnlyList<AssignedProfile> Desired,
    IReadOnlyList<StaticRoute> Saved, CoverageDifference Difference)
{
    public bool NeedsDedicatedRoute => Difference is CoverageDifference.Missing or CoverageDifference.DefaultOnly;
}

public sealed record DroppedProfileRange(string Network, string Exit, IReadOnlyList<string> DroppedOwners,
    IReadOnlyList<string> RetainedOwners, IReadOnlyList<AssignedProfile> Requested, IReadOnlyList<StaticRoute> Sources);

public static class ProfileRouteComparison
{
    private sealed record Binding(StaticRoute Route, string Owner);

    private sealed class Prefix<T>
    {
        public Prefix<T>? Left, Right;
        public List<AssignedProfile> Desired { get; } = [];
        public List<T> Saved { get; } = [];
    }

    public static IReadOnlyList<ProfileRange> Compare(RouteReport snapshot, IEnumerable<AssignedProfile> profiles)
    {
        var root = new Prefix<StaticRoute>();
        foreach (var assignment in profiles)
            foreach (var network in assignment.Profile.Networks)
                Find(root, network).Desired.Add(assignment);
        foreach (var route in snapshot.Routes)
            Find(root, IPNetwork.Parse(route.Network)).Saved.Add(route);
        var result = new List<ProfileRange>();
        Visit(root, 0, 0, [], [], result);
        return result;
    }

    public static IReadOnlyList<DroppedProfileRange> FindDroppedRanges(RouteReport snapshot, IReadOnlyList<AssignedProfile> profiles)
    {
        var selected = profiles.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        var root = new Prefix<Binding>();
        foreach (var route in snapshot.Routes)
            foreach (var part in ServiceOwnership.Read(route))
                Find(root, part.Network).Saved.Add(new(route, part.Owner));
        foreach (var profile in profiles)
            foreach (var network in profile.Profile.Networks)
                Find(root, network).Desired.Add(profile);

        var result = new List<DroppedProfileRange>();
        VisitOwnership(root, 0, 0, [], [], selected, result);
        return result;
    }

    private static void VisitOwnership(Prefix<Binding>? node, uint address, int depth, IReadOnlyList<AssignedProfile> desired,
        IReadOnlyList<Binding> bindings, HashSet<string> selected, List<DroppedProfileRange> result)
    {
        if (node?.Desired.Count > 0) desired = desired.Concat(node.Desired).ToArray();
        // Ownership from a broader managed prefix still matters beneath a more specific route.
        if (node?.Saved.Count > 0) bindings = bindings.Concat(node.Saved).ToArray();
        if (node?.Left != null || node?.Right != null)
        {
            VisitOwnership(node.Left, address, depth + 1, desired, bindings, selected, result);
            VisitOwnership(node.Right, address | (1u << (31 - depth)), depth + 1, desired, bindings, selected, result);
            return;
        }

        foreach (var group in bindings.GroupBy(binding => binding.Route.Fields.Exit))
        {
            var owners = group.Select(binding => binding.Owner).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal).ToArray();
            var dropped = owners.Where(o => selected.Contains(o) && !desired.Any(a => a.Name == o)).ToArray();
            if (dropped.Length == 0) continue;
            var retained = owners.Where(o => !selected.Contains(o) || desired.Any(a => a.Name == o && a.Exit == group.Key)).ToArray();
            result.Add(new(FormatPrefix(address, depth), group.Key, dropped, retained, desired,
                group.Select(binding => binding.Route).Distinct().ToArray()));
        }
    }

    private static string FormatPrefix(uint address, int depth) =>
        $"{address >> 24}.{address >> 16 & 255}.{address >> 8 & 255}.{address & 255}/{depth}";

    private static Prefix<T> Find<T>(Prefix<T> node, IPNetwork network)
    {
        uint address = ServiceProfile.Start(network);
        for (int i = 0; i < network.PrefixLength; i++)
            node = (address & (1u << (31 - i))) == 0 ? node.Left ??= new() : node.Right ??= new();
        return node;
    }

    private static void Visit(Prefix<StaticRoute>? node, uint address, int depth, IReadOnlyList<AssignedProfile> desired,
        IReadOnlyList<StaticRoute> saved, List<ProfileRange> result)
    {
        // All matching profiles apply, but only the most specific configured route group does.
        if (node?.Desired.Count > 0) desired = desired.Concat(node.Desired).OrderBy(a => a.Name, StringComparer.Ordinal).ToArray();
        if (node?.Saved.Count > 0) saved = node.Saved;
        if (node?.Left == null && node?.Right == null)
        {
            if (desired.Count == 0) return;
            var network = FormatPrefix(address, depth);
            result.Add(new(network, desired, saved, Classify(desired, saved)));
            return;
        }
        Visit(node.Left, address, depth + 1, desired, saved, result);
        Visit(node.Right, address | (1u << (31 - depth)), depth + 1, desired, saved, result);
    }

    private static CoverageDifference Classify(IReadOnlyList<AssignedProfile> desired, IReadOnlyList<StaticRoute> saved)
    {
        string exit = desired[0].Exit;
        if (desired.Any(profile => profile.Exit != exit)) return CoverageDifference.ProfileConflict;
        if (saved.Count == 0) return CoverageDifference.Missing;
        if (saved.Count != 1 || saved[0].Fields.Options is not ("" or "auto") ||
            !Router.RouteDraft.IsInterface(saved[0].Fields.Exit) || saved[0].Fields.Exit == "reject")
            return CoverageDifference.Review;
        if (saved[0].Network == "0.0.0.0/0") return CoverageDifference.DefaultOnly;
        return saved[0].Fields.Exit == exit ? CoverageDifference.Covered : CoverageDifference.OtherExit;
    }
}
