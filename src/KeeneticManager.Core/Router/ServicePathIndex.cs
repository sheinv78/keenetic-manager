using System.Net;

namespace KeeneticManager.Core.Router;

public sealed record ServicePaths(ulong Total, IReadOnlyDictionary<string, ulong> ByExit, ulong Unknown);

// Split the main IPv4 table once. The longest matching prefix wins throughout each interval.
public sealed class ServicePathIndex
{
    private readonly record struct Span(ulong Start, ulong End, string Exit);
    private readonly List<Span> spans = [];

    public ServicePathIndex(IEnumerable<ActiveRoute> active)
    {
        var events = new List<(ulong Position, int Prefix, string? Exit)>();
        foreach (var group in active.GroupBy(r => r.Network))
        {
            var network = IPNetwork.Parse(group.Key);
            ulong start = ServiceProfile.Start(network);
            events.Add((start, network.PrefixLength, Resolve(group)));
            events.Add((start + (1UL << (32 - network.PrefixLength)), network.PrefixLength, null));
        }

        var levels = new string?[33];
        ulong previous = 0;
        string? winner = null;
        foreach (var point in events.OrderBy(e => e.Position).GroupBy(e => e.Position))
        {
            if (!string.IsNullOrEmpty(winner) && previous < point.Key)
                spans.Add(new(previous, point.Key, winner));
            // Adjacent prefixes of the same length end and start at the same address.
            foreach (var item in point)
                if (item.Exit == null) levels[item.Prefix] = null;
            foreach (var item in point)
                if (item.Exit != null) levels[item.Prefix] = item.Exit;
            winner = Array.FindLast(levels, exit => exit != null);
            previous = point.Key;
        }
    }

    private static string Resolve(IEnumerable<ActiveRoute> routes)
    {
        // An unresolved more-specific path must not silently fall through to the default route.
        var metric = routes.All(r => r.Metric.HasValue) ? routes.Min(r => r.Metric) : null;
        var exits = routes.Where(r => metric == null || r.Metric == metric).Select(r => r.Exit).Distinct().ToArray();
        return exits.Length == 1 && exits[0] is not ("reject" or "blackhole" or "unreachable") ? exits[0] : "";
    }

    public ServicePaths Measure(ServiceProfile profile)
    {
        var byExit = new Dictionary<string, ulong>();
        ulong total = 0, known = 0;
        int first = 0;
        foreach (var network in profile.Networks)
        {
            ulong start = ServiceProfile.Start(network);
            ulong size = 1UL << (32 - network.PrefixLength);
            ulong end = start + size;
            total += size;
            while (first < spans.Count && spans[first].End <= start) first++;
            for (int i = first; i < spans.Count && spans[i].Start < end; i++)
            {
                var span = spans[i];
                var count = Math.Min(end, span.End) - Math.Max(start, span.Start);
                byExit[span.Exit] = byExit.GetValueOrDefault(span.Exit) + count;
                known += count;
            }
        }
        return new(total, byExit, total - known);
    }
}
