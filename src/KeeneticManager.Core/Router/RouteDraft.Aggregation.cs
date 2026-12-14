using System.Net;

namespace KeeneticManager.Core.Router;

public sealed record ServiceRebuild(string Target, string? DisabledService, int Before, int After,
    IReadOnlyList<RouteChange> Steps, IReadOnlyList<ActiveRoute> Active,
    IReadOnlyDictionary<string, ActiveRoute> ExpectedPaths);

public sealed partial class RouteDraft
{
    private sealed record Block(string Options, IReadOnlyList<ServiceRange> Parts, ActiveRoute? Path);

    public ServiceRebuild? Rebuild { get; private set; }

    public ServicePlanResult StageServiceOptimization(string target, IReadOnlyList<ActiveRoute> active) =>
        RebuildServices(target, active, null);

    public bool RequiresSplit(string name, string target) => Report.Routes.Any(route =>
        route.Fields.Exit == target && ServiceOwnership.IsSplit(route.Fields.Comment) && Owners(route).Contains(name));

    private ServicePlanResult RebuildServices(string target, IReadOnlyList<ActiveRoute> active, string? disable)
    {
        if (HasExclusivePlan || !Interfaces.Contains(target) || Report.Skipped != 0 ||
            changes.Values.Any(change => change.Sources == null || !change.IsAddition || change.Target != target))
            return new(0, target);
        var paths = active.ToLookup(path => path.Network);
        var occupied = existingNetworks.Concat(active.Select(path => path.Network)).Select(IPNetwork.Parse).ToHashSet();
        var originals = new Dictionary<string, StaticRoute>();
        var blocks = new Dictionary<IPNetwork, Block>();
        int before = 0;
        foreach (var entry in ServiceEntries())
        {
            var route = entry.Current;
            if (route == null || route.Fields.Exit != target || !ServiceOwnership.IsManaged(route.Fields.Comment)) continue;
            var network = IPNetwork.Parse(route.Network);
            var parts = ServiceOwnership.Read(route);
            if (parts.Count == 0) return new(0, route.Network);
            if (disable != null && !parts.Any(part => part.Owner == disable)) continue;
            var path = paths[route.Network];
            var existing = entry.Original.Line > 0;
            if (network.PrefixLength == 0 || ambiguous.Contains(route.Network) ||
                route.Fields.Options is not ("" or "auto") ||
                (existing ? path.Count() != 1 || path.First().Exit != target || path.First().Metric == null : path.Any()))
            {
                if (disable != null || !existing) return new(0, route.Network);
                continue;
            }
            before++;
            if (existing) originals.Add(route.Network, route);
            var actual = path.FirstOrDefault();
            if (disable == null)
            {
                blocks.Add(network, new(route.Fields.Options, parts, actual));
                occupied.Add(network);
                continue;
            }

            // Возвращаем исходные части оставшихся сервисов, не расширяя их до всей общей сети.
            var remaining = parts.Where(part => part.Owner != disable).ToArray();
            foreach (var range in remaining.Select(part => part.Network).Distinct())
            {
                if (remaining.Any(part => part.Network.PrefixLength < range.PrefixLength &&
                    part.Network.Contains(range.BaseAddress))) continue;
                if ((!range.Equals(network) && occupied.Contains(range)) || blocks.ContainsKey(range))
                    return new(0, range.ToString());
                for (int depth = range.PrefixLength - 1; depth > network.PrefixLength; depth--)
                {
                    uint start = ServiceProfile.Start(range) & (uint.MaxValue << (32 - depth));
                    if (occupied.Contains(ServiceOwnership.Network(start, depth))) return new(0, range.ToString());
                }
                var slice = remaining.Where(part => range.Contains(part.Network.BaseAddress)).ToArray();
                blocks.Add(range, new(route.Fields.Options, slice, actual));
            }
        }

        if (disable == null)
        {
            Combine(blocks, occupied);
            if (blocks.Count == before) return new(0, null);
        }
        var steps = new List<RouteChange>();
        var expectedPaths = new Dictionary<string, ActiveRoute>();
        var versions = changes.Values.SelectMany(change => change.Sources!).Distinct().GroupBy(source => source.Key).ToArray();
        if (versions.Any(group => group.Count() > 1)) return new(0, target);
        var sources = versions.ToDictionary(group => group.Key, group => group.Single().Value);
        int line = nextDraftLine;
        foreach (var (network, block) in blocks)
        {
            var prefix = network.ToString();
            var label = ServiceOwnership.Format(network, block.Parts);
            if (label == null) return new(0, prefix);
            var parameters = target + (block.Options == "" ? "" : " " + block.Options) + " !" + label;
            if (originals.Remove(prefix, out var original))
            {
                if (original.Parameters == parameters || disable == null &&
                    ServiceOwnership.Read(original).SequenceEqual(block.Parts)) continue;
                steps.Add(new RouteChange(original, target, serviceParameters: parameters, sources: sources));
            }
            else
            {
                if (!existingNetworks.Contains(prefix) && !paths.Contains(prefix))
                    steps.Add(new RouteChange(new StaticRoute(--line, prefix, parameters, null), target, true, parameters, sources));
                else return new(0, prefix);
            }
            if (block.Path != null) expectedPaths.Add(prefix, block.Path with { Network = prefix });
        }
        // Сначала поднимаем новые пути. Замену комментария и снятие старых путей делаем после проверки.
        var ordered = steps.OrderByDescending(step => step.IsAddition)
            .Concat(originals.Values.Select(route => new RouteChange(route, null, sources: sources))).ToArray();
        if (ordered.Length == 0) return new(0, null);
        Rebuild = new(target, disable, before, blocks.Count, Array.AsReadOnly(ordered), Array.AsReadOnly(active.ToArray()),
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, ActiveRoute>(expectedPaths));
        return new(ordered.Length, null);
    }

    private static void Combine(Dictionary<IPNetwork, Block> blocks, HashSet<IPNetwork> occupied)
    {
        for (int length = 32; length >= 2; length--)
        {
            uint bit = 1u << (32 - length);
            foreach (var child in blocks.Keys.Where(key => key.PrefixLength == length).ToArray())
            {
                if (!blocks.TryGetValue(child, out var block)) continue;
                uint start = ServiceProfile.Start(child);
                var sibling = ServiceOwnership.Network(start ^ bit, length);
                var parent = ServiceOwnership.Network(start & ~bit, length - 1);
                if (!occupied.Contains(parent) && !blocks.ContainsKey(parent) && blocks.TryGetValue(sibling, out var other) &&
                    TryCombine(parent, block, other, out var pair))
                {
                    blocks.Remove(child);
                    blocks.Remove(sibling);
                    blocks.Add(parent, pair);
                    continue;
                }
                // Не перепрыгиваем через промежуточный ручной, резервный или динамический путь.
                for (int depth = length - 1; depth > 0; depth--)
                {
                    var ancestor = ServiceOwnership.Network(start & (uint.MaxValue << (32 - depth)), depth);
                    if (blocks.TryGetValue(ancestor, out var enclosing))
                    {
                        if (TryCombine(ancestor, enclosing, block, out var nested))
                        {
                            blocks[ancestor] = nested;
                            blocks.Remove(child);
                        }
                        break;
                    }
                    if (occupied.Contains(ancestor)) break;
                }
            }
        }
    }

    private static bool TryCombine(IPNetwork network, Block first, Block second, out Block combined)
    {
        combined = first;
        if (first.Options != second.Options || first.Path is { } a && second.Path is { } b &&
            (a.Metric != b.Metric || a.Gateway != b.Gateway)) return false;
        ServiceRange[] parts = [.. first.Parts, .. second.Parts];
        if (ServiceOwnership.Format(network, parts) == null) return false;
        combined = new(first.Options, parts, first.Path ?? second.Path);
        return true;
    }
}
