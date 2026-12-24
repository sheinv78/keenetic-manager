using System.Net;

namespace KeeneticManager.Core.Router;

// A null assignment drops only this service's recorded ranges. It never means "use the ISP".
public sealed record ServiceSelection(string Name, AssignedProfile? Assignment);

public sealed partial class RouteDraft
{
    // Without a local list, only the ranges explicitly recorded on the router can move.
    public ServiceProfile? AssignedProfileFor(string name)
    {
        var ranges = Report.Routes.SelectMany(ServiceOwnership.Read)
            .Where(part => part.Owner == name).Select(part => part.Network).ToHashSet();
        return ranges.Count == 0 ? null : ServiceProfile.FromAssignedNetworks(name, ranges);
    }

    public ServicePlanResult StageServiceDestination(ServiceProfile profile, string target, IReadOnlyList<ActiveRoute> active) =>
        PlanCount != 0 ? new(0, target) : StageServiceSelections([new(profile.Name, new(profile, target))], active);

    // Always start from the saved snapshot. An incompatible edit must leave the previous plan intact.
    public ServicePlanResult StageServiceSelections(IReadOnlyList<ServiceSelection> selections, IReadOnlyList<ActiveRoute> active)
    {
        if (DnsRoutes != null || PlanCount != 0 && Rebuild is not { Selections.Count: > 0, GroupName: null } || Report.Skipped != 0 ||
            selections.Count == 0 || selections.DistinctBy(s => s.Name).Count() != selections.Count)
            return new(0, "");
        var requested = selections.Select(s => s.Name).ToHashSet();
        foreach (var choice in selections)
            if (choice.Assignment is { } a && (a.Name != choice.Name || !OutboundInterfaces.Contains(a.Exit)))
                return new(0, a.Exit);
        var assignments = selections.Select(s => s.Assignment).OfType<AssignedProfile>().ToArray();
        var conflict = ProfileRouteComparison.Compare(new RouteReport([], 0), assignments)
            .FirstOrDefault(range => range.Difference == CoverageDifference.ProfileConflict);
        if (conflict != null) return new(0, conflict.Network)
        {
            ConflictingServices = conflict.Desired.Select(a => (a.Name, a.Exit)).ToArray()
        };

        var paths = active.ToLookup(path => path.Network);
        var occupied = existingNetworks.Concat(active.Select(path => path.Network)).Select(IPNetwork.Parse).ToHashSet();
        var originals = new Dictionary<string, StaticRoute>();
        var byExit = new Dictionary<string, Dictionary<IPNetwork, Block>>();
        Dictionary<IPNetwork, Block> Blocks(string exit)
        {
            if (!byExit.TryGetValue(exit, out var result)) byExit.Add(exit, result = []);
            return result;
        }

        var desired = assignments.SelectMany(a => a.Profile.Networks.Select(n => (Network: n, Assignment: a)))
            .ToLookup(pair => pair.Network, pair => pair.Assignment);
        var missing = desired.Select(g => g.Key).ToHashSet();
        var manual = new HashSet<IPNetwork>();
        var options = new Dictionary<IPNetwork, string>();
        var targets = assignments.Select(a => a.Exit).ToHashSet();
        foreach (var route in Report.Routes)
        {
            var fields = route.Fields;
            var network = IPNetwork.Parse(route.Network);
            var parts = ServiceOwnership.Read(route);
            bool owned = parts.Any(part => requested.Contains(part.Owner));
            if (network.PrefixLength == 0)
            {
                if (owned) return new(0, route.Network);
                continue;
            }
            var overlaps = assignments.Where(a => a.Profile.Overlaps(network)).ToArray();
            if (!owned && overlaps.Length == 0 && (!targets.Contains(fields.Exit) || parts.Count == 0)) continue;
            var matches = paths[route.Network];
            if (ambiguous.Contains(route.Network) || fields.Options is not ("" or "auto") ||
                !Interfaces.Contains(fields.Exit) || matches.Count() != 1 ||
                matches.First().Exit != fields.Exit || matches.First().Metric == null)
            {
                if (owned || overlaps.Length > 0) return new(0, route.Network);
                continue;
            }

            // An exact legacy label and exact network are required to adopt an old catalog route.
            bool legacy = desired[network].Any(a => a.Exit != fields.Exit && a.Profile.IsCatalog && fields.Comment == a.Profile.DisplayName);
            if (parts.Count == 0 && !legacy)
            {
                if (ServiceOwnership.IsManaged(fields.Comment) || overlaps.Any(a => a.Exit != fields.Exit))
                    return new(0, route.Network);
                manual.Add(network);
                continue;
            }

            var remaining = parts.Where(part => !requested.Contains(part.Owner)).ToList();
            foreach (var other in remaining)
            {
                var demand = overlaps.FirstOrDefault(a => a.Exit != fields.Exit && a.Profile.Overlaps(other.Network));
                if (demand == null) continue;
                var shared = demand.Profile.Networks.First(n => Overlaps(n, other.Network));
                return new(0, (shared.PrefixLength > other.Network.PrefixLength ? shared : other.Network).ToString())
                {
                    ConflictingServices = [(other.Owner, fields.Exit), (demand.Name, demand.Exit)]
                };
            }
            originals.Add(route.Network, route);
            if (legacy) options[network] = fields.Options;
            foreach (var part in parts.Where(part => requested.Contains(part.Owner)))
                options[part.Network] = fields.Options;
            var path = matches.First();
            var keep = remaining.ToList();
            foreach (var range in parts.Select(p => p.Network).Append(network).Distinct())
                if (missing.Contains(range))
                    keep.AddRange(desired[range].Where(a => a.Exit == fields.Exit).Select(a => new ServiceRange(a.Name, range)));
            if (ServiceOwnership.Format(network, keep) != null)
            {
                foreach (var part in keep) missing.Remove(part.Network);
                var unchanged = parts.ToHashSet().SetEquals(keep);
                Blocks(fields.Exit).Add(network, new(fields.Options, unchanged ? parts : keep, path));
            }
            else if (RestoreRanges(network, remaining, fields.Options, path, occupied, Blocks(fields.Exit)) is { } split)
                return new(0, split);
        }

        foreach (var path in active)
            if (path.Network != "0.0.0.0/0" && !originals.ContainsKey(path.Network) &&
                assignments.Any(a => path.Exit != a.Exit && a.Profile.Overlaps(IPNetwork.Parse(path.Network))))
                return new(0, path.Network);

        // A manual route already on the right exit must survive a later switch back to Automatic.
        foreach (var network in missing)
        {
            if (manual.Any(m => m.PrefixLength <= network.PrefixLength && m.Contains(network.BaseAddress))) continue;
            var prefix = network.ToString();
            if (occupied.Contains(network) && !originals.ContainsKey(prefix)) return new(0, prefix);
            var exit = desired[network].First().Exit;
            var parts = desired[network].Select(a => new ServiceRange(a.Name, network)).ToArray();
            var ranges = Blocks(exit);
            if (ranges.TryGetValue(network, out var existing))
                ranges[network] = existing with { Parts = [.. existing.Parts, .. parts] };
            else ranges.Add(network, new(options.GetValueOrDefault(network, ""), parts, null));
        }
        var blocks = new Dictionary<IPNetwork, Block>();
        foreach (var (exit, ranges) in byExit)
        {
            Combine(ranges, occupied, requested);
            foreach (var (network, block) in ranges)
                if (!blocks.TryAdd(network, block with { Destination = exit })) return new(0, network.ToString());
        }
        // Don't present a manual match as an explicit selection when no range can be assigned.
        var recorded = blocks.Values.SelectMany(b => b.Parts).Select(p => p.Owner).ToHashSet();
        var effective = selections.Where(s => s.Assignment == null || recorded.Contains(s.Name)).ToArray();
        var single = effective.Length == 1 ? effective[0] : null;
        var result = FinishRebuild(single?.Assignment?.Exit ?? "", active, paths, originals, blocks, originals.Count,
            single?.Name, single?.Assignment?.Profile, Array.AsReadOnly(effective));
        if (result is { Added: 0, Conflict: null }) Rebuild = null;
        return result;
    }
}
