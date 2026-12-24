using System.Net;
using System.Numerics;

namespace KeeneticManager.Core.Router;

public sealed record ServicePaths(ulong Total, IReadOnlyDictionary<string, ulong> ByExit, ulong Unknown)
{
    internal readonly record struct Range(ulong Start, ulong End, string Exit);
    internal IReadOnlyList<Range> Ranges { get; init; } = [];

    public IEnumerable<(IPNetwork Network, string Exit)> Networks()
    {
        foreach (var range in Ranges)
        {
            // Take the largest aligned CIDR that fits before the next path change.
            for (var start = range.Start; start < range.End;)
            {
                int power = Math.Min(BitOperations.TrailingZeroCount(start), BitOperations.Log2(range.End - start));
                yield return (ServiceOwnership.Network((uint)start, 32 - power), range.Exit);
                start += 1UL << power;
            }
        }
    }
}

// Split the main IPv4 table once. The longest matching prefix wins throughout each interval.
public sealed class ServicePathIndex
{
    private readonly List<ServicePaths.Range> spans = [];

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
            {
                if (spans.Count > 0 && spans[^1].End == previous && spans[^1].Exit == winner)
                    spans[^1] = spans[^1] with { End = point.Key };
                else
                    spans.Add(new(previous, point.Key, winner));
            }
            // Adjacent prefixes of the same length end and start at the same address.
            foreach (var item in point)
                if (item.Exit == null) levels[item.Prefix] = null;
            foreach (var item in point)
                if (item.Exit != null) levels[item.Prefix] = item.Exit;
            winner = Array.FindLast(levels, exit => exit != null);
            previous = point.Key;
        }
    }

    internal static string Resolve(IEnumerable<ActiveRoute> routes)
    {
        // An unresolved more-specific path must not silently fall through to the default route.
        var metric = routes.All(r => r.Metric.HasValue) ? routes.Min(r => r.Metric) : null;
        var exits = routes.Where(r => metric == null || r.Metric == metric).Select(r => r.Exit).Distinct().ToArray();
        return exits.Length == 1 && exits[0] is not ("reject" or "blackhole" or "unreachable") ? exits[0] : "";
    }

    public ServicePaths Measure(ServiceProfile profile)
    {
        var ranges = new List<ServicePaths.Range>();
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
                var range = new ServicePaths.Range(Math.Max(start, span.Start), Math.Min(end, span.End), span.Exit);
                ranges.Add(range);
                var count = range.End - range.Start;
                byExit[span.Exit] = byExit.GetValueOrDefault(span.Exit) + count;
                known += count;
            }
        }
        return new(total, byExit, total - known) { Ranges = ranges };
    }
}
