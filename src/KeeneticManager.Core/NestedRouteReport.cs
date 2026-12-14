using System.Net;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Core;

public enum NestingReason
{
    MultiplePaths, ExitMismatch, OptionMismatch, ManagedRoute, LabelMismatch, UnsupportedPath,
    PolicyScope, IncompleteSnapshot, NeedsActiveTable, ActiveMismatch, IntermediatePath, ParentLabelOnly, RemovalCandidate
}

public sealed record NestedRoute(StaticRoute Route, string Source, string? Policy, int? Metric,
    StaticRoute Parent, int CoveringCount, NestingReason Reason);

public sealed record NestedRouteReport(IReadOnlyList<NestedRoute> Rows, int Skipped)
{
    public int PairCount => Rows.Sum(row => row.CoveringCount);
    public int CandidateCount => Rows.Count(row => row.Reason == NestingReason.RemovalCandidate);

    private readonly record struct Prefix(uint Start, int Length)
    {
        public static Prefix Parse(string value)
        {
            var network = IPNetwork.Parse(value);
            return new(ServiceProfile.Start(network), network.PrefixLength);
        }

        public Prefix Ancestor(int length) => new(Start & (uint.MaxValue << (32 - length)), length);
    }

    public static NestedRouteReport Read(TextReader reader, IReadOnlyList<ActiveRoute>? active = null)
    {
        var (entries, skipped) = RouteAnalysis.ReadEntries(reader);
        var current = active?.ToLookup(route => Prefix.Parse(route.Network));
        var rows = new List<NestedRoute>();
        foreach (var table in entries.GroupBy(entry => entry.Policy))
        {
            var index = table.ToLookup(entry => Prefix.Parse(entry.Route.Network));
            foreach (var group in index)
            {
                var child = group.Key;
                Prefix? nearest = null;
                int count = 0;
                // Выход по умолчанию не заменяет явное назначение сети.
                for (int length = child.Length - 1; length > 0; length--)
                {
                    var parent = child.Ancestor(length);
                    if (!index.Contains(parent)) continue;
                    nearest ??= parent;
                    count += index[parent].Count();
                }
                if (nearest is not { } key) continue;
                var covering = index[key].First().Route;
                var ambiguous = group.Count() > 1 || index[key].Count() > 1;
                foreach (var entry in group)
                {
                    var reason = ambiguous ? NestingReason.MultiplePaths :
                        Compare(entry, covering, child, key, current, skipped);
                    rows.Add(new(entry.Route, entry.Source, entry.Policy, entry.Metric, covering, count, reason));
                }
            }
        }
        return new(rows.OrderBy(row => row.Route.Line).ToArray(), skipped);
    }

    private static NestingReason Compare(RouteAnalysis.Entry entry, StaticRoute parent, Prefix child, Prefix key,
        ILookup<Prefix, ActiveRoute>? current, int skipped)
    {
        var path = entry.Route.Fields;
        if (path.Exit != parent.Fields.Exit) return NestingReason.ExitMismatch;
        if (path.Options != parent.Fields.Options) return NestingReason.OptionMismatch;
        if (path.Comment.StartsWith("KM:", StringComparison.Ordinal) ||
            parent.Fields.Comment.StartsWith("KM:", StringComparison.Ordinal)) return NestingReason.ManagedRoute;
        if (path.Comment.Length > 0 && path.Comment != parent.Fields.Comment) return NestingReason.LabelMismatch;
        if (entry.Policy != null) return NestingReason.PolicyScope;
        if (path.Options is not ("" or "auto") || path.Exit.Contains(' ') || IPAddress.TryParse(path.Exit, out _))
            return NestingReason.UnsupportedPath;
        if (skipped != 0) return NestingReason.IncompleteSnapshot;
        if (current == null) return NestingReason.NeedsActiveTable;
        if (current[child].Count() != 1 || current[key].Count() != 1) return NestingReason.ActiveMismatch;
        var actual = current[child].First();
        var fallback = current[key].First();
        if (actual.Exit != path.Exit || fallback.Exit != path.Exit || actual.Gateway != fallback.Gateway ||
            actual.Metric == null || actual.Metric != fallback.Metric) return NestingReason.ActiveMismatch;
        // После удаления более длинного префикса может победить динамический маршрут.
        for (int length = child.Length - 1; length > key.Length; length--)
            if (current.Contains(child.Ancestor(length))) return NestingReason.IntermediatePath;
        return path.Comment.Length == 0 && parent.Fields.Comment.Length > 0
            ? NestingReason.ParentLabelOnly : NestingReason.RemovalCandidate;
    }
}
