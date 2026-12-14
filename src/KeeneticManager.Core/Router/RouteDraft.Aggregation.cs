using System.Net;

namespace KeeneticManager.Core.Router;

public sealed record ServiceRebuild(string Target, string? DisabledService, int Before, int After,
    IReadOnlyList<RouteChange> Steps, IReadOnlyList<ActiveRoute> Active,
    IReadOnlyDictionary<string, ActiveRoute> ExpectedPaths, string? UpdatedService = null)
{
    public IReadOnlyList<IPNetwork> ChangedNetworks { get; internal init; } = [];
    public IReadOnlyList<ServiceSelection> Selections { get; internal init; } = [];
    public string? GroupName { get; internal init; }
    public int VerifiedIntervals { get; internal init; }
}

public sealed partial class RouteDraft
{
    private sealed record Block(string Options, IReadOnlyList<ServiceRange> Parts, ActiveRoute? Path, string? ManualParameters = null, string? Destination = null);

    public ServiceRebuild? Rebuild { get; private set; }

    public ServicePlanResult StageServiceOptimization(string target, IReadOnlyList<ActiveRoute> active) =>
        RebuildServices(target, active, null);

    public bool RequiresSplit(string name, string target) => Report.Routes.Any(route =>
        route.Fields.Exit == target && ServiceOwnership.IsSplit(route.Fields.Comment) && Owners(route).Contains(name));

    public ServicePlanResult StageServiceUpdate(ServiceProfile profile, string target, IReadOnlyList<ActiveRoute> active)
    {
        if (PlanCount != 0 || CountServiceRoutes(profile.Name, target, false) == 0)
            return new(0, target);
        foreach (var path in active)
            if (path.Network != "0.0.0.0/0" && path.Exit != target && profile.Overlaps(IPNetwork.Parse(path.Network)))
                return new(0, path.Network);
        return RebuildServices(target, active, profile.Name, profile);
    }

    private ServicePlanResult RebuildServices(string target, IReadOnlyList<ActiveRoute> active, string? owner,
        ServiceProfile? update = null)
    {
        if (HasExclusivePlan || !Interfaces.Contains(target) || Report.Skipped != 0 ||
            changes.Values.Any(change => change.Sources == null || !change.IsAddition || change.Target != target))
            return new(0, target);
        var paths = active.ToLookup(path => path.Network);
        var occupied = existingNetworks.Concat(active.Select(path => path.Network)).Select(IPNetwork.Parse).ToHashSet();
        var originals = new Dictionary<string, StaticRoute>();
        var blocks = new Dictionary<IPNetwork, Block>();
        var desired = update?.Networks.ToHashSet() ?? [];
        var missing = desired.ToHashSet();
        int before = 0;
        foreach (var entry in ServiceEntries())
        {
            var route = entry.Current;
            if (route == null || update == null && route.Fields.Exit != target) continue;
            var network = IPNetwork.Parse(route.Network);
            var overlaps = network.PrefixLength > 0 && update?.Overlaps(network) == true;
            if (overlaps && (route.Fields.Exit != target || ambiguous.Contains(route.Network) ||
                route.Fields.Options is not ("" or "auto"))) return new(0, route.Network);
            if (route.Fields.Exit != target) continue;
            if (!ServiceOwnership.IsManaged(route.Fields.Comment))
            {
                // Ручные маршруты оставляем нетронутыми. Покрытие учитываем только для действующего пути.
                if (overlaps)
                {
                    if (paths[route.Network].Count() != 1 || paths[route.Network].First().Metric == null)
                        return new(0, route.Network);
                    missing.RemoveWhere(item => network.PrefixLength <= item.PrefixLength && network.Contains(item.BaseAddress));
                }
                continue;
            }
            var parts = ServiceOwnership.Read(route);
            if (parts.Count == 0) return new(0, route.Network);
            var owned = parts.Any(part => part.Owner == owner);
            if (owner != null && !owned && !(overlaps && (desired.Contains(network) ||
                parts.Any(part => desired.Contains(part.Network))))) continue;
            var path = paths[route.Network];
            var existing = entry.Original.Line > 0;
            if (network.PrefixLength == 0 || ambiguous.Contains(route.Network) ||
                route.Fields.Options is not ("" or "auto") ||
                (existing ? path.Count() != 1 || path.First().Exit != target || path.First().Metric == null : path.Any()))
            {
                if (owner != null || !existing) return new(0, route.Network);
                continue;
            }
            before++;
            if (existing) originals.Add(route.Network, route);
            var actual = path.FirstOrDefault();
            if (owner == null)
            {
                blocks.Add(network, new(route.Fields.Options, parts, actual));
                occupied.Add(network);
                continue;
            }

            // Возвращаем исходные части оставшихся сервисов, не расширяя их до всей общей сети.
            var remaining = parts.Where(part => part.Owner != owner).ToArray();
            if (update != null)
            {
                // Сохраняем границы владельцев, даже если несколько адресов объединены в одну сеть.
                var keep = parts.Select(part => part.Network).Append(network).Distinct()
                    .Where(desired.Contains).Select(item => new ServiceRange(update.Name, item)).ToArray();
                foreach (var part in keep) missing.Remove(part.Network);
                remaining = [.. remaining, .. keep];
                if (ServiceOwnership.Format(network, remaining) != null)
                {
                    var unchanged = parts.ToHashSet().SetEquals(remaining);
                    blocks.Add(network, new(route.Fields.Options, unchanged ? parts : remaining, actual));
                    continue;
                }
            }
            if (RestoreRanges(network, remaining, route.Fields.Options, actual, occupied, blocks) is { } conflict)
                return new(0, conflict);
        }

        if (owner == null)
        {
            Combine(blocks, occupied);
            if (blocks.Count == before) return new(0, null);
        }
        if (update != null)
            foreach (var network in update.Networks.Where(missing.Contains))
            {
                if (occupied.Contains(network) || blocks.ContainsKey(network)) return new(0, network.ToString());
                blocks.Add(network, new("", [new(update.Name, network)], null));
            }
        return FinishRebuild(target, active, paths, originals, blocks, before, owner, update);
    }

    private static string? RestoreRanges(IPNetwork network, IReadOnlyList<ServiceRange> remaining, string options,
        ActiveRoute? path, HashSet<IPNetwork> occupied, Dictionary<IPNetwork, Block> blocks)
    {
        foreach (var range in remaining.Select(part => part.Network).Distinct())
        {
            if (remaining.Any(part => part.Network.PrefixLength < range.PrefixLength &&
                part.Network.Contains(range.BaseAddress))) continue;
            if ((!range.Equals(network) && occupied.Contains(range)) || blocks.ContainsKey(range))
                return range.ToString();
            for (int depth = range.PrefixLength - 1; depth > network.PrefixLength; depth--)
            {
                uint start = ServiceProfile.Start(range) & (uint.MaxValue << (32 - depth));
                if (occupied.Contains(ServiceOwnership.Network(start, depth))) return range.ToString();
            }
            var slice = remaining.Where(part => range.Contains(part.Network.BaseAddress)).ToArray();
            blocks.Add(range, new(options, slice, path));
        }
        return null;
    }

    private ServicePlanResult FinishRebuild(string target, IReadOnlyList<ActiveRoute> active,
        ILookup<string, ActiveRoute> paths, Dictionary<string, StaticRoute> originals,
        Dictionary<IPNetwork, Block> blocks, int before, string? owner, ServiceProfile? update,
        IReadOnlyList<ServiceSelection>? selections = null)
    {
        var steps = new List<RouteChange>();
        var expectedPaths = new Dictionary<string, ActiveRoute>();
        var versions = changes.Values.SelectMany(change => change.Sources!).Distinct().GroupBy(source => source.Key).ToArray();
        if (versions.Any(group => group.Count() > 1)) return new(0, target);
        var sources = versions.ToDictionary(group => group.Key, group => group.Single().Value);
        if (update != null) sources[update.Name] = update.Fingerprint;
        if (selections != null)
            foreach (var selection in selections)
                if (selection.Assignment is { } assignment) sources[selection.Name] = assignment.Profile.Fingerprint;
        int line = nextDraftLine;
        foreach (var (network, block) in blocks)
        {
            var prefix = network.ToString();
            // A split can leave another service on its original interface.
            var exit = block.Destination ?? block.Path?.Exit ?? target;
            var parameters = block.ManualParameters;
            if (parameters == null)
            {
                var label = ServiceOwnership.Format(network, block.Parts);
                if (label == null) return new(0, prefix);
                parameters = exit + (block.Options == "" ? "" : " " + block.Options) + " !" + label;
            }
            if (originals.Remove(prefix, out var original))
            {
                if (original.Parameters == parameters || original.Fields.Exit == exit && (owner == null || update != null) &&
                    ServiceOwnership.Read(original).SequenceEqual(block.Parts)) continue;
                steps.Add(new RouteChange(original, exit, serviceParameters: parameters, sources: sources));
            }
            else
            {
                if (!existingNetworks.Contains(prefix) && !paths.Contains(prefix))
                    steps.Add(new RouteChange(new StaticRoute(--line, prefix, parameters, null), exit, true, parameters, sources));
                else return new(0, prefix);
            }
            if (block.Path != null) expectedPaths.Add(prefix, block.Path with { Network = prefix });
        }
        // Сначала поднимаем новые пути. Замену комментария и снятие старых путей делаем после проверки.
        var ordered = steps.OrderByDescending(step => step.IsAddition)
            .Concat(originals.Values.Select(route => new RouteChange(route, null, sources: sources))).ToArray();
        if (ordered.Length == 0) return new(0, null);
        IReadOnlyList<IPNetwork> changed = [];
        if (selections != null && ServiceRouteImpact.Verify(active, ordered, selections, out changed) is { } conflict)
            return new(0, conflict);
        Rebuild = new(target, update == null ? owner : null, before, blocks.Count, Array.AsReadOnly(ordered), Array.AsReadOnly(active.ToArray()),
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, ActiveRoute>(expectedPaths), update?.Name)
            { Selections = selections ?? [], ChangedNetworks = changed };
        return new(ordered.Length, null);
    }

    private static void Combine(Dictionary<IPNetwork, Block> blocks, HashSet<IPNetwork> occupied, IReadOnlySet<string>? services = null)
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
                    TryCombine(parent, block, other, services, out var pair))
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
                        if (TryCombine(ancestor, enclosing, block, services, out var nested, nestedChild: true))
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

    private static bool TryCombine(IPNetwork network, Block first, Block second, IReadOnlySet<string>? services, out Block combined, bool nestedChild = false)
    {
        combined = first;
        if (services != null && !first.Parts.Any(p => services.Contains(p.Owner)) &&
            !second.Parts.Any(p => services.Contains(p.Owner))) return false;
        if (first.Options != second.Options || first.Path is { } a && second.Path is { } b &&
            (a.Exit != b.Exit || a.Metric != b.Metric || a.Gateway != b.Gateway)) return false;
        if (first.ManualParameters != null || second.ManualParameters != null)
        {
            if (first.ManualParameters == null || second.ManualParameters == null) return false;
            // A surviving parent keeps its original comment. Never extend it to a sibling
            // or discard a distinct comment on the child.
            return first.ManualParameters == second.ManualParameters ||
                nestedChild && RouteFields.Read(second.ManualParameters).Comment.Length == 0;
        }
        ServiceRange[] parts = [.. first.Parts, .. second.Parts];
        if (ServiceOwnership.Format(network, parts) == null) return false;
        combined = new(first.Options, parts, first.Path ?? second.Path);
        return true;
    }
}
