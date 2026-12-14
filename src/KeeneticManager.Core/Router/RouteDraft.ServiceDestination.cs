using System.Net;

namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    // Without a local list, only the ranges explicitly recorded on the router can move.
    public ServiceProfile? AssignedProfileFor(string name)
    {
        var ranges = Report.Routes.SelectMany(ServiceOwnership.Read)
            .Where(part => part.Owner == name).Select(part => part.Network).ToHashSet();
        return ranges.Count == 0 ? null : ServiceProfile.FromAssignedNetworks(name, ranges);
    }

    public ServicePlanResult StageServiceDestination(ServiceProfile profile, string target, IReadOnlyList<ActiveRoute> active)
    {
        if (PlanCount != 0 || Report.Skipped != 0 || !OutboundInterfaces.Contains(target))
            return new(0, target);

        var paths = active.ToLookup(path => path.Network);
        var occupied = existingNetworks.Concat(active.Select(path => path.Network)).Select(IPNetwork.Parse).ToHashSet();
        var originals = new Dictionary<string, StaticRoute>();
        var blocks = new Dictionary<IPNetwork, Block>();
        var retained = new Dictionary<IPNetwork, Block>();
        var desired = profile.Networks.ToHashSet();
        var missing = desired.ToHashSet();
        var options = new Dictionary<IPNetwork, string>();

        foreach (var route in Report.Routes)
        {
            var fields = route.Fields;
            var network = IPNetwork.Parse(route.Network);
            var parts = ServiceOwnership.Read(route);
            bool owned = parts.Any(part => part.Owner == profile.Name);
            if (network.PrefixLength == 0)
            {
                if (owned) return new(0, route.Network);
                continue;
            }
            bool overlaps = profile.Overlaps(network);
            bool onTarget = fields.Exit == target;
            bool legacy = profile.IsCatalog && desired.Contains(network) && fields.Comment == profile.DisplayName;
            if (!owned && !overlaps && (!onTarget || parts.Count == 0)) continue;

            var matches = paths[route.Network];
            if (ambiguous.Contains(route.Network) || fields.Options is not ("" or "auto") ||
                !Interfaces.Contains(fields.Exit) || matches.Count() != 1 ||
                matches.First().Exit != fields.Exit || matches.First().Metric == null)
            {
                if (owned || overlaps) return new(0, route.Network);
                continue;
            }
            if (parts.Count == 0 && !legacy)
            {
                // A matching address alone never gives us permission to edit a manual route.
                if (!onTarget || ServiceOwnership.IsManaged(fields.Comment)) return new(0, route.Network);
                missing.RemoveWhere(item => network.PrefixLength <= item.PrefixLength && network.Contains(item.BaseAddress));
                continue;
            }

            var other = parts.Where(part => part.Owner != profile.Name).ToArray();
            if (!onTarget && other.Any(part => profile.Overlaps(part.Network))) return new(0, route.Network);
            originals.Add(route.Network, route);
            if (legacy) options[network] = fields.Options;
            foreach (var part in parts.Where(part => part.Owner == profile.Name))
                options[part.Network] = fields.Options;
            var path = matches.First();
            var remaining = other.ToList();
            if (onTarget)
            {
                foreach (var range in parts.Select(p => p.Network).Append(network).Distinct().Where(desired.Contains))
                {
                    remaining.Add(new(profile.Name, range));
                    missing.Remove(range);
                }
                if (ServiceOwnership.Format(network, remaining) != null)
                {
                    blocks.Add(network, new(fields.Options, remaining, path));
                    continue;
                }
            }

            // Restore the surviving pieces of an aggregate before removing its old prefix.
            if (RestoreRanges(network, remaining, fields.Options, path, occupied, onTarget ? blocks : retained) is { } conflict)
                return new(0, conflict);
        }

        foreach (var path in active)
            if (path.Network != "0.0.0.0/0" && path.Exit != target && !originals.ContainsKey(path.Network) &&
                profile.Overlaps(IPNetwork.Parse(path.Network))) return new(0, path.Network);

        foreach (var network in profile.Networks.Where(missing.Contains))
        {
            var prefix = network.ToString();
            if (occupied.Contains(network) && !originals.ContainsKey(prefix)) return new(0, prefix);
            if (!blocks.TryAdd(network, new(options.GetValueOrDefault(network, ""), [new(profile.Name, network)], null)))
                return new(0, prefix);
        }
        Combine(blocks, occupied, profile.Name);
        foreach (var (network, block) in retained)
            if (!blocks.TryAdd(network, block)) return new(0, network.ToString());
        return FinishRebuild(target, active, paths, originals, blocks, originals.Count, profile.Name, profile);
    }
}
