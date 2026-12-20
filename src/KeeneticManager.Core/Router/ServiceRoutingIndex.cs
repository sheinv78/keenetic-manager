using System.Net;

namespace KeeneticManager.Core.Router;

public sealed record ServiceCoverage(ulong Covered, ulong Total, IReadOnlyList<string> Exits);

public sealed class ServiceRoutingIndex
{
    // Правая граница не входит в интервал и может быть равна 2^32.
    private readonly record struct Range(ulong Start, ulong End, string Exit);
    private readonly Range[] routes;
    private readonly Dictionary<string, (HashSet<string> Exits, HashSet<IPNetwork> Networks)> owners = [];

    public ServiceRoutingIndex(RouteReport report)
    {
        var ranges = new List<Range>();
        foreach (var route in report.Routes)
        {
            if (route.Network == "0.0.0.0/0" || route.Fields.Exit is "" or "reject" or "blackhole" or "unreachable")
                continue;
            var network = IPNetwork.Parse(route.Network);
            var start = ServiceProfile.Start(network);
            ranges.Add(new(start, start + (1UL << (32 - network.PrefixLength)), route.Fields.Exit));
            foreach (var (owner, range) in ServiceOwnership.Read(route))
            {
                if (!owners.TryGetValue(owner, out var binding)) owners[owner] = binding = ([], []);
                binding.Exits.Add(route.Fields.Exit);
                binding.Networks.Add(range);
            }
        }
        routes = ranges.OrderBy(range => range.Start).ToArray();
    }

    public IEnumerable<string> Owners => owners.Keys;
    internal int BoundNetworkCount(string name) => owners.TryGetValue(name, out var binding) ? binding.Networks.Count : 0;
    public string[] BoundExits(string name) => owners.TryGetValue(name, out var binding)
        ? binding.Exits.Order(StringComparer.Ordinal).ToArray() : [];
    public ServiceProfile AssignedProfile(string owner) => ServiceProfile.FromAssignedNetworks(owner, owners[owner].Networks);

    public ServiceCoverage Measure(ServiceProfile profile)
    {
        var networks = profile.Networks;
        ulong total = 0, covered = 0, countedUntil = 0;
        foreach (var network in networks) total += 1UL << (32 - network.PrefixLength);
        var exits = new HashSet<string>();
        int first = 0;
        // Сети профиля отсортированы и не пересекаются. Учитываем каждый адрес один раз,
        // но сохраняем все выходы, даже у дубликатов и более узких маршрутов.
        foreach (var route in routes)
        {
            while (first < networks.Count && End(networks[first]) <= route.Start) first++;
            if (first == networks.Count) break;
            if (ServiceProfile.Start(networks[first]) >= route.End) continue;
            exits.Add(route.Exit);
            if (route.End <= countedUntil) continue;
            for (int i = first; i < networks.Count; i++)
            {
                var start = ServiceProfile.Start(networks[i]);
                if (start >= route.End) break;
                var left = Math.Max(countedUntil, Math.Max(start, route.Start));
                var right = Math.Min(End(networks[i]), route.End);
                if (right <= left) continue;
                covered += right - left;
                countedUntil = right;
            }
        }
        return new(covered, total, exits.Order(StringComparer.Ordinal).ToArray());
    }

    private static ulong End(IPNetwork network) =>
        ServiceProfile.Start(network) + (1UL << (32 - network.PrefixLength));
}
