using System.Net;

namespace KeeneticManager.Core.Router;

public sealed record CleanupItem(StaticRoute Route, StaticRoute RemainingParent, ActiveRoute Path);

public sealed class RouteCleanup
{
    public IReadOnlyList<CleanupItem> Items { get; }
    public int Intervals { get; }
    internal IReadOnlyList<ActiveRoute> Active { get; }

    private RouteCleanup(CleanupItem[] items, int intervals, IReadOnlyList<ActiveRoute> active)
    {
        Items = Array.AsReadOnly(items);
        Intervals = intervals;
        Active = active;
    }

    internal static RouteCleanup? Simulate(string baseline, IReadOnlyCollection<int> lines,
        IReadOnlyList<ActiveRoute> active, bool includeParentLabels)
    {
        var selected = lines.ToHashSet();
        if (selected.Count == 0 || selected.Count != lines.Count) return null;
        var report = NestedRouteReport.Read(new StringReader(baseline), active);
        var rows = report.Rows.Where(row => selected.Contains(row.Route.Line)).ToDictionary(row => row.Route.Line);
        if (rows.Count != selected.Count || rows.Values.Any(row => row.Reason != NestingReason.RemovalCandidate &&
            !(includeParentLabels && row.Reason == NestingReason.ParentLabelOnly))) return null;

        var removed = rows.Values.Select(row => row.Route.Network).ToHashSet();
        var intervals = ComparePaths(active, removed);
        if (intervals == 0) return null;

        var paths = active.ToLookup(path => path.Network);
        var items = new List<CleanupItem>();
        foreach (var row in rows.Values)
        {
            // В цепочке вложенных сетей ближайший родитель тоже может быть выбран.
            var parent = row.Parent;
            while (rows.TryGetValue(parent.Line, out var ancestor)) parent = ancestor.Parent;
            items.Add(new(row.Route, parent, paths[row.Route.Network].Single()));
        }
        return new(items.OrderByDescending(item => IPNetwork.Parse(item.Route.Network).PrefixLength).ToArray(),
            intervals, Array.AsReadOnly(active.ToArray()));
    }

    private readonly record struct Boundary(ulong Position, int Length, ActiveRoute Route, bool Enter);

    private static int ComparePaths(IReadOnlyList<ActiveRoute> active, HashSet<string> removed)
    {
        // Между соседними границами выбор самого длинного префикса постоянен.
        var events = new List<Boundary>(active.Count * 2);
        foreach (var path in active)
        {
            var network = IPNetwork.Parse(path.Network);
            ulong start = ServiceProfile.Start(network);
            events.Add(new(start, network.PrefixLength, path, true));
            events.Add(new(start + (1UL << (32 - network.PrefixLength)), network.PrefixLength, path, false));
        }
        var levels = Enumerable.Range(0, 33).Select(_ => new List<ActiveRoute>()).ToArray();
        int intervals = 0;
        foreach (var point in events.OrderBy(item => item.Position).GroupBy(item => item.Position))
        {
            foreach (var item in point)
                if (item.Enter) levels[item.Length].Add(item.Route);
                else levels[item.Length].Remove(item.Route);

            int before = 32;
            while (before >= 0 && levels[before].Count == 0) before--;
            if (before < 0) continue;
            intervals++;
            int after = before;
            while (after >= 0 && (levels[after].Count == 0 || removed.Contains(levels[after][0].Network))) after--;
            if (after == before) continue;
            if (after < 0 || levels[before].Count != 1 || levels[after].Count != 1) return 0;
            var original = levels[before][0];
            var replacement = levels[after][0];
            if (original.Exit != replacement.Exit || original.Gateway != replacement.Gateway ||
                original.Metric != replacement.Metric) return 0;
        }
        return intervals;
    }
}
