using System.Net;

namespace KeeneticManager.Core;

public enum CoverageKind { ExactPrefix, WiderPrefix, CombinedPrefixes, PartialCoverage }

public sealed record ServiceMatch(string Name, CoverageKind Kind, ulong Covered, ulong Total,
    IReadOnlyList<IPNetwork> Networks);

public sealed record CommentSuggestion(StaticRoute Route, string Source, string? Policy, int? Metric,
    IReadOnlyList<ServiceMatch> Matches);

public sealed record CommentReport(IReadOnlyList<CommentSuggestion> Rows, int Skipped)
{
    public static CommentReport Read(TextReader reader, IReadOnlyList<ServiceProfile> profiles,
        CancellationToken token = default)
    {
        var (entries, skipped) = RouteAnalysis.ReadEntries(reader);
        var results = new List<CommentSuggestion>();
        var cache = new Dictionary<string, IReadOnlyList<ServiceMatch>>();
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Route.Fields.Comment.Length != 0) continue;
            var prefix = entry.Route.Network;
            if (!cache.TryGetValue(prefix, out var matches))
            {
                var network = IPNetwork.Parse(prefix);
                matches = profiles.Select(profile => Match(profile, network)).OfType<ServiceMatch>().ToArray();
                cache.Add(prefix, matches);
            }
            results.Add(new(entry.Route, entry.Source, entry.Policy, entry.Metric, matches));
        }
        return new(results, skipped);
    }

    // Правая граница /0 равна 2^32 и не помещается в uint.
    private static ulong Size(IPNetwork network) => 1UL << (32 - network.PrefixLength);
    private static ulong End(IPNetwork network) => ServiceProfile.Start(network) + Size(network);

    internal static ServiceMatch? Match(ServiceProfile profile, IPNetwork route)
    {
        // Профиль уже отсортирован и очищен от вложенных сетей.
        var networks = profile.Networks;
        ulong start = ServiceProfile.Start(route), end = End(route);
        int low = 0, high = networks.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (End(networks[middle]) <= start) low = middle + 1;
            else high = middle;
        }

        if (low == networks.Count || ServiceProfile.Start(networks[low]) >= end) return null;
        ulong covered = 0;
        var hits = new List<IPNetwork>();
        for (int i = low; i < networks.Count; i++)
        {
            var candidate = networks[i];
            ulong left = ServiceProfile.Start(candidate);
            if (left >= end) break;
            covered += Math.Min(end, End(candidate)) - Math.Max(start, left);
            hits.Add(candidate);
        }
        if (covered == 0) return null;
        var kind = covered < Size(route) ? CoverageKind.PartialCoverage :
            hits.Count > 1 ? CoverageKind.CombinedPrefixes :
            hits[0].PrefixLength == route.PrefixLength ? CoverageKind.ExactPrefix : CoverageKind.WiderPrefix;
        return new(profile.DisplayName, kind, covered, Size(route), hits);
    }
}
