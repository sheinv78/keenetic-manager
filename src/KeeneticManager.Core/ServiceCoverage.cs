using System.Net;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Core;

public sealed record CoverageSource(int Line, string Network, string Owners);
public sealed record CoverageRule(string Network, string Parameters, IReadOnlyList<CoverageSource> Sources);

public static class ServiceCoverage
{
    // One trie per calculation: discarding an owner always starts from the original ranges.
    private sealed class Node
    {
        public Node? Left, Right;
        public List<Rule> Rules { get; } = [];
    }

    private sealed record Rule(string Parameters, bool CanMerge, int OriginalPrefix, List<CoverageSource> Sources);

    private static Node Find(Node node, IPNetwork network)
    {
        uint start = ServiceProfile.Start(network);
        for (int i = 0; i < network.PrefixLength; i++)
            node = (start & (1u << (31 - i))) == 0 ? node.Left ??= new() : node.Right ??= new();
        return node;
    }

    public static IReadOnlyList<CoverageRule> Calculate(RouteReport snapshot, string? excluded = null)
    {
        var root = new Node();
        foreach (var group in snapshot.Routes.GroupBy(r => r.Network))
        {
            var network = IPNetwork.Parse(group.Key);
            var sharedPrefix = group.Skip(1).Any();
            foreach (var route in group)
            {
                var fields = route.Fields;
                var parts = ServiceOwnership.Read(route);
                bool managed = parts.Count > 0;
                // Keep ambiguous and option-sensitive rules intact, even in the exclusion scenario.
                bool canMerge = managed && !sharedPrefix && network.PrefixLength > 0 &&
                    fields.Options is "" or "auto" && fields.Exit.Length > 0 &&
                    fields.Exit.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
                    !IPAddress.TryParse(fields.Exit, out _);
                var parameters = canMerge ? (fields.Exit + " " + fields.Options).TrimEnd() : route.Parameters;
                var sources = parts.Where(part => !canMerge || part.Owner != excluded)
                    .GroupBy(part => part.Network)
                    .Select(part => new CoverageSource(route.Line, part.Key.ToString(),
                        string.Join('+', part.Select(item => item.Owner).Distinct()))).ToList();
                if (!managed) sources.Add(new(route.Line, route.Network, ""));
                if (canMerge && parts.Any(part => part.Owner == excluded))
                {
                    // Для KM2 возвращаем только участки оставшихся владельцев.
                    foreach (var source in sources)
                        Find(root, IPNetwork.Parse(source.Network)).Rules.Add(new(parameters, true, network.PrefixLength, [source]));
                }
                else Find(root, network).Rules.Add(new(parameters, canMerge, network.PrefixLength, sources));
            }
        }

        MergeSiblings(root, 0);
        var results = new List<CoverageRule>();
        Collect(root, 0, 0, null, results);
        return results;
    }

    private static Rule? Mergeable(Node? node) =>
        node?.Rules is [ { CanMerge: true } rule ] ? rule : null;

    private static void MergeSiblings(Node node, int depth, int priority = 0)
    {
        // Разделение KM2 не должно повышать приоритет маршрута над вложенным исключением.
        if (node.Rules.Count > 0)
        {
            priority = Math.Max(priority, node.Rules.Max(rule => rule.OriginalPrefix));
            node.Rules.RemoveAll(rule => rule.OriginalPrefix < priority);
        }
        if (node.Left != null) MergeSiblings(node.Left, depth + 1, priority);
        if (node.Right != null) MergeSiblings(node.Right, depth + 1, priority);
        var left = Mergeable(node.Left);
        var right = Mergeable(node.Right);
        if (depth == 0 || node.Rules.Count != 0 || left == null || right == null ||
            left.Parameters != right.Parameters) return;
        left.Sources.AddRange(right.Sources);
        node.Rules.Add(left);
        node.Left!.Rules.Clear();
        node.Right!.Rules.Clear();
    }

    private static void Collect(Node node, uint start, int depth, Rule? ancestor, List<CoverageRule> results)
    {
        var candidate = Mergeable(node);
        if (candidate != null && ancestor != null && candidate.Parameters == ancestor.Parameters)
            ancestor.Sources.AddRange(candidate.Sources);
        else if (node.Rules.Count > 0)
        {
            // A manual route or competing exits interrupt inheritance at this prefix.
            ancestor = candidate;
            string cidr = $"{start >> 24}.{(start >> 16) & 255}.{(start >> 8) & 255}.{start & 255}/{depth}";
            foreach (var rule in node.Rules)
                results.Add(new(cidr, rule.Parameters, rule.Sources.AsReadOnly()));
        }
        if (node.Left != null) Collect(node.Left, start, depth + 1, ancestor, results);
        if (node.Right != null) Collect(node.Right, start | (1u << (31 - depth)), depth + 1, ancestor, results);
    }
}
