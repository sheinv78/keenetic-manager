namespace KeeneticManager.Core.Router;

public sealed record ConfiguredRouteGroup(string Key, bool Managed, IReadOnlyList<StaticRoute> Routes)
{
    public string Name => Managed ? ServiceProfile.DisplayLabel(Key) : RouterText.ForDisplay(Key);

    // У объединённого маршрута владельцу может принадлежать только часть сети.
    internal IReadOnlyList<(string Network, string Exit)> Members { get; } = Managed
        ? Routes.SelectMany(route => ServiceOwnership.Read(route).Where(part => part.Owner == Key)
            .Select(part => (part.Network.ToString(), route.Fields.Exit))).Distinct().ToArray()
        : Routes.Select(route => (route.Network, route.Fields.Exit)).ToArray();
}

public sealed partial class RouteDraft
{
    private IReadOnlyList<ConfiguredRouteGroup>? configuredGroups;

    // A catalog match is not an instruction to move a route. Group only what is in the configuration.
    public IReadOnlyList<ConfiguredRouteGroup> ConfiguredGroups => configuredGroups ??= BuildConfiguredGroups();

    private IReadOnlyList<ConfiguredRouteGroup> BuildConfiguredGroups()
    {
        var groups = new Dictionary<(string Name, bool Managed), List<StaticRoute>>();
        foreach (var route in Report.Routes)
        {
            if (route.Network == "0.0.0.0/0") continue;
            var label = route.Fields.Comment;
            if (ServiceOwnership.IsManaged(label))
            {
                foreach (var owner in Owners(route)) Add(owner, true, route);
            }
            else if (label.Length != 0 && !label.All(char.IsAsciiDigit))
            {
                // A plain A+B comment describes one shared rule, not two independent destinations.
                Add(label, false, route);
            }
        }
        return groups.Select(pair => new ConfiguredRouteGroup(pair.Key.Name, pair.Key.Managed, pair.Value.AsReadOnly()))
            .OrderBy(group => !group.Managed && group.Key.Contains('+'))
            .ThenBy(group => group.Name, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly();

        void Add(string name, bool managed, StaticRoute route)
        {
            if (!groups.TryGetValue((name, managed), out var list)) groups.Add((name, managed), list = []);
            list.Add(route);
        }
    }

    public ServicePlanResult StageGroupDestination(ConfiguredRouteGroup group, string target, IReadOnlyList<ActiveRoute> active)
    {
        if (PlanCount != 0 || Report.Skipped != 0 || !OutboundInterfaces.Contains(target) ||
            !ConfiguredGroups.Contains(group)) return new(0, target);
        if (group.Routes.All(route => route.Fields.Exit == target)) return new(0, null);

        if (group.Managed)
        {
            // Use only the recorded ranges, including the original parts of combined networks.
            var profile = AssignedProfileFor(group.Key);
            if (profile == null) return new(0, group.Name);
            var result = StageServiceDestination(profile, target, active);
            if (Rebuild != null) Rebuild = Rebuild with { GroupName = group.Name };
            return result;
        }

        var paths = active.ToLookup(path => path.Network);
        var steps = new List<RouteChange>();
        foreach (var route in group.Routes)
        {
            if (route.Fields.Exit == target) continue;
            var matches = paths[route.Network];
            if (!CanStage(route, target) || route.Fields.Options is not ("" or "auto") ||
                matches.Count() != 1 || matches.First().Exit != route.Fields.Exit || matches.First().Metric == null)
                return new(0, route.Network);
            steps.Add(new RouteChange(route, target));
        }

        // The whole group is reviewed and undone together. Preserve each original comment and options.
        Rebuild = new ServiceRebuild(target, null, group.Routes.Count, group.Routes.Count, steps.AsReadOnly(),
            Array.AsReadOnly(active.ToArray()), new Dictionary<string, ActiveRoute>()) { GroupName = group.Name };
        return new(steps.Count, null);
    }
}
