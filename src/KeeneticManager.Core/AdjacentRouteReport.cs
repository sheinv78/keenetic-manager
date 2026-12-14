using System.Net;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Core;

public enum MergeReason
{
    MergeCandidate, ParentOccupied, MultiplePaths, ExitMismatch, OptionMismatch, ManagedRoute,
    MergeLabelMismatch, UnsupportedPath, PolicyScope, IncompleteSnapshot, NeedsActiveTable, ActiveMismatch
}

public sealed record RouteMerge(string Network, string? Policy, IReadOnlyList<StaticRoute> Sources,
    MergeReason Reason, int? Metric, string? Gateway = null);

public sealed record AdjacentRouteReport(IReadOnlyList<RouteMerge> Rows, int Skipped)
{
    public int Savings => Rows.Where(row => row.Reason == MergeReason.MergeCandidate).Sum(row => row.Sources.Count - 1);

    private sealed record Block(StaticRoute[] Sources, ActiveRoute? Path, bool Ambiguous = false);

    public static AdjacentRouteReport Read(TextReader reader, IReadOnlyList<ActiveRoute>? active = null)
    {
        var (entries, skipped) = RouteAnalysis.ReadEntries(reader);
        var paths = active?.ToLookup(row => row.Network);
        var result = new List<RouteMerge>();
        foreach (var table in entries.GroupBy(entry => entry.Policy))
        {
            var levels = Enumerable.Range(0, 33).Select(_ => new Dictionary<uint, Block>()).ToArray();
            foreach (var group in table.GroupBy(entry => entry.Route.Network))
            {
                var network = IPNetwork.Parse(group.Key);
                var routes = group.Select(entry => entry.Route).ToArray();
                var current = paths?[group.Key];
                var path = current?.Count() == 1 ? current.First() : null;
                levels[network.PrefixLength].Add(ServiceProfile.Start(network), new(routes, path, routes.Length != 1));
            }

            // Объединяем только две половины одного префикса. /0 создавать нельзя.
            for (int length = 32; length >= 2; length--)
            {
                uint bit = 1u << (32 - length);
                var level = levels[length];
                var parents = levels[length - 1];
                var combined = new HashSet<uint>();
                foreach (var (start, left) in level)
                {
                    if ((start & bit) != 0 || !level.TryGetValue(start | bit, out var right)) continue;
                    var target = Network(start, length - 1);
                    var reason = parents.ContainsKey(start) || paths?.Contains(target) == true
                        ? MergeReason.ParentOccupied
                        : Compare(left, right, table.Key, skipped, paths != null);
                    StaticRoute[] sources = [.. left.Sources, .. right.Sources];
                    if (reason is MergeReason.MergeCandidate or MergeReason.NeedsActiveTable)
                    {
                        parents.Add(start, new(sources, left.Path));
                        combined.Add(start);
                        combined.Add(start | bit);
                        continue;
                    }
                    result.Add(new(target, table.Key, sources, reason, null));
                }

                // Если следующий уровень недоступен, сохраняем уже найденные меньшие объединения.
                foreach (var (start, block) in level)
                    if (!block.Ambiguous && block.Sources.Length > 1 && !combined.Contains(start))
                        AddResult(start, length, block);
            }
            foreach (var (start, block) in levels[1])
                if (!block.Ambiguous && block.Sources.Length > 1) AddResult(start, 1, block);

            void AddResult(uint start, int length, Block block) =>
                result.Add(new(Network(start, length), table.Key, block.Sources,
                    paths == null ? MergeReason.NeedsActiveTable : MergeReason.MergeCandidate, block.Path?.Metric, block.Path?.Gateway));
        }
        return new(result.OrderBy(row => row.Sources[0].Line).ToArray(), skipped);
    }

    private static string Network(uint start, int length) =>
        $"{start >> 24}.{(start >> 16) & 255}.{(start >> 8) & 255}.{start & 255}/{length}";

    private static MergeReason Compare(Block left, Block right, string? policy, int skipped, bool connected)
    {
        if (left.Ambiguous || right.Ambiguous) return MergeReason.MultiplePaths;
        var a = left.Sources[0].Fields;
        var b = right.Sources[0].Fields;
        if (a.Exit != b.Exit) return MergeReason.ExitMismatch;
        if (a.Options != b.Options) return MergeReason.OptionMismatch;
        if (a.Comment.StartsWith("KM:", StringComparison.Ordinal) || b.Comment.StartsWith("KM:", StringComparison.Ordinal))
            return MergeReason.ManagedRoute;
        if (a.Comment != b.Comment) return MergeReason.MergeLabelMismatch;
        if (policy != null) return MergeReason.PolicyScope;
        if (left.Sources[0].Parameters != right.Sources[0].Parameters ||
            !a.Exit.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ||
            !left.Sources[0].Parameters.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '!' or '+' or ':' or '(' or ')') ||
            a.Options is not ("" or "auto") || a.Exit.Contains(' ') || IPAddress.TryParse(a.Exit, out _))
            return MergeReason.UnsupportedPath;
        if (skipped != 0) return MergeReason.IncompleteSnapshot;
        if (!connected) return MergeReason.NeedsActiveTable;
        if (left.Path is not { Metric: not null } first || right.Path is not { } second ||
            first.Exit != a.Exit || second.Exit != a.Exit || first.Metric != second.Metric ||
            first.Gateway != second.Gateway) return MergeReason.ActiveMismatch;
        return MergeReason.MergeCandidate;
    }
}
