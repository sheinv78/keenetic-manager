using System.Net;

namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    private sealed record ServiceEntry(StaticRoute Original, StaticRoute? Current, RouteChange? Change);

    private IEnumerable<ServiceEntry> ServiceEntries()
    {
        foreach (var original in Report.Routes)
        {
            changes.TryGetValue(original.Line, out var change);
            var current = change == null ? original : change.Replacement == null ? null :
                new StaticRoute(original.Line, original.Network, change.Replacement, null);
            yield return new(original, current, change);
            if (change != null)
                foreach (var addition in change.SplitAdditions)
                    yield return new(addition.Route, addition.Route, addition);
        }
        foreach (var change in changes.Values.Where(c => c.IsAddition))
            yield return new(change.Route, change.Route, change);
    }

    private static string[] Owners(StaticRoute? route) => route?.Fields.ServiceOwners() ?? [];

    public int CountServiceRoutes(string name, string target, bool includeDraft) => includeDraft
        ? ServiceEntries().Count(e => e.Current?.Fields.Exit == target && Owners(e.Current).Contains(name))
        : Report.Routes.Count(r => r.Fields.Exit == target && Owners(r).Contains(name));

    public IEnumerable<string> ConfiguredServiceNames => Report.Routes.SelectMany(Owners).Distinct();

    public IEnumerable<string> ServicesOnTunnel(string source) => Report.Routes.Where(r => r.Fields.Exit == source)
        .SelectMany(Owners).Distinct().Order(StringComparer.OrdinalIgnoreCase);

    public bool HasLegacyLabels(string name, string target) => ServiceProfile.Catalog.Contains(name) &&
        Report.Routes.Any(r => r.Fields.Exit == target && r.Fields.Comment == name);

    public ServicePlanResult StageLegacyServiceLabels(ServiceProfile profile, string target)
    {
        if (Import != null) return new(0, Import.Name);
        if (!Interfaces.Contains(target) || !ServiceProfile.Catalog.Contains(profile.Name))
            throw new ArgumentException("Unknown catalog service or interface.");
        var networks = profile.Networks.Select(n => n.ToString()).ToHashSet();
        var selected = Report.Routes.Where(r => r.Fields.Exit == target && r.Fields.Comment == profile.Name &&
            networks.Contains(r.Network)).ToArray();
        foreach (var row in selected)
            if (OverlapsSplit(row.Network) || ambiguous.Contains(row.Network) || row.Fields.Options is not ("" or "auto") || changes.ContainsKey(row.Line))
                return new(0, row.Network);
        foreach (var row in selected)
            SetOwners(new(row, row, null), [profile.Name], profile.Name, profile.Fingerprint);
        return new(selected.Length, null);
    }

    public ServicePlanResult StageService(ServiceProfile profile, string target)
    {
        if (Import != null) return new(0, Import.Name);
        if (!Interfaces.Contains(target)) throw new ArgumentException("Unknown interface.", nameof(target));
        foreach (var split in splitNetworks.Values)
            if (profile.Overlaps(split)) return new(0, split.ToString());
        var covered = new HashSet<(uint Start, int Prefix)>();
        var exact = new Dictionary<string, ServiceEntry>();
        foreach (var entry in ServiceEntries())
        {
            var row = entry.Current ?? entry.Original;
            if (row.Network == "0.0.0.0/0") continue;
            var network = IPNetwork.Parse(row.Network);
            if (!profile.Overlaps(network)) continue;
            if (row.Fields.Exit != target || ambiguous.Contains(row.Network) ||
                row.Fields.Options is not ("" or "auto") || entry.Change is { Sources: null })
                return new(0, row.Network);
            exact[row.Network] = entry;
            var owners = Owners(entry.Current);
            if (entry.Current != null && (owners.Length == 0 || owners.Contains(profile.Name)))
                covered.Add((ServiceProfile.Start(network), network.PrefixLength));
        }

        int changed = 0;
        foreach (var network in profile.Networks)
        {
            uint start = ServiceProfile.Start(network);
            bool alreadyCovered = false;
            for (int prefix = network.PrefixLength; prefix > 0 && !alreadyCovered; prefix--)
                alreadyCovered = covered.Contains((start & (uint.MaxValue << (32 - prefix)), prefix));
            var cidr = network.ToString();
            exact.TryGetValue(cidr, out var entry);
            // Даже под покрывающей сетью сохраняем второго владельца существующего управляемого маршрута.
            var owners = Owners(entry?.Current);
            if (owners.Contains(profile.Name) || alreadyCovered && owners.Length == 0) continue;
            entry ??= new ServiceEntry(new StaticRoute(--nextDraftLine, cidr, target, null), null, null);
            SetOwners(entry, owners.Append(profile.Name), profile.Name, profile.Fingerprint);
            changed++;
        }
        return new(changed, null);
    }

    public ServicePlanResult StageProfileRanges(IReadOnlyCollection<AssignedProfile> assignments,
        IReadOnlyCollection<string> selectedNetworks)
    {
        if (selectedNetworks.Count == 0) return new(0, null);
        if (Import != null) return new(0, Import.Name);
        var selected = selectedNetworks.ToHashSet(StringComparer.Ordinal);
        // Recompute from this draft's baseline; display rows may belong to an older comparison.
        var candidates = ProfileRouteComparison.Compare(Report, assignments)
            .Where(r => selected.Contains(r.Network)).ToArray();
        var prepared = new List<(IPNetwork Network, string Target, string Parameters, Dictionary<string, string> Sources)>();
        foreach (var row in candidates)
        {
            selected.Remove(row.Network);
            string target = row.Desired[0].Exit;
            if (!row.NeedsDedicatedRoute || !IsInterface(target) || Address != null && !Interfaces.Contains(target) ||
                row.Desired.DistinctBy(a => a.Name).Count() != row.Desired.Count)
                return new(0, row.Network);
            var sources = row.Desired.ToDictionary(a => a.Name, a => a.Profile.Fingerprint);
            var label = string.Join('+', sources.Keys.Order(StringComparer.Ordinal));
            prepared.Add((IPNetwork.Parse(row.Network), target, target + " !" + RouteFields.OwnerPrefix + label, sources));
        }
        if (selected.Count > 0) return new(0, selected.First());

        // The comparison returns disjoint ranges in address order. Reject the entire selection
        // if a pending edit overlaps it, including a broader route awaiting removal.
        foreach (var change in changes.Values)
        {
            var pending = IPNetwork.Parse(change.Route.Network);
            ulong start = ServiceProfile.Start(pending);
            ulong end = start + (1UL << (32 - pending.PrefixLength));
            int low = 0, high = prepared.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (ServiceProfile.Start(prepared[mid].Network) < end) low = mid + 1;
                else high = mid;
            }
            if (low > 0)
            {
                var last = prepared[low - 1].Network;
                if (pending.Contains(last.BaseAddress) || last.Contains(pending.BaseAddress))
                    return new(0, change.Route.Network);
            }
        }
        foreach (var item in prepared)
        {
            var route = new StaticRoute(--nextDraftLine, item.Network.ToString(), item.Parameters, null);
            changes.Add(route.Line, new RouteChange(route, item.Target, isAddition: true,
                serviceParameters: item.Parameters, sources: item.Sources));
        }
        return new(prepared.Count, null);
    }

    public ServicePlanResult StagePartialRoute(int line, IReadOnlyList<AssignedProfile> assignments)
    {
        if (!rows.TryGetValue(line, out var route)) return new(0, $"#{line}");
        var network = IPNetwork.Parse(route.Network);
        if (Import != null || Address != null && !Interfaces.Contains(route.Fields.Exit) ||
            changes.Values.Any(change => Overlaps(network, IPNetwork.Parse(change.Route.Network))))
            return new(0, route.Network);

        var preview = PartialRoutePreview.Calculate(Report, line, assignments);
        if (preview.Issue != null || preview.Parts.Count < 2) return new(0, route.Network);

        var additions = new List<RouteChange>();
        foreach (var part in preview.Parts.Where(p => p.Owners.Length > 0))
        {
            var parameters = preview.ParametersFor(part);
            var child = new StaticRoute(--nextDraftLine, part.Network.ToString(), parameters, null);
            additions.Add(new RouteChange(child, route.Fields.Exit, isAddition: true, serviceParameters: parameters));
        }
        var owners = Owners(route);
        var revisions = assignments.Where(a => owners.Contains(a.Name)).ToDictionary(a => a.Name, a => a.Profile.Fingerprint);
        changes.Add(line, new RouteChange(route, null, sources: revisions, splitAdditions: additions.AsReadOnly()));
        splitNetworks.Add(line, network);
        return new(1, null);
    }

    public bool CanDropBinding(int line, ServiceProfile profile) =>
        Import == null && !changes.ContainsKey(line) && rows.TryGetValue(line, out var route) &&
        route.Network != "0.0.0.0/0" && !OverlapsSplit(route.Network) && !ambiguous.Contains(route.Network) &&
        IsInterface(route.Fields.Exit) && route.Fields.Exit != "reject" &&
        (Address == null || Interfaces.Contains(route.Fields.Exit)) && route.Fields.Options is "" or "auto" &&
        Owners(route).Contains(profile.Name) && !profile.Overlaps(IPNetwork.Parse(route.Network));

    public ServicePlanResult StageDroppedBindings(IReadOnlyCollection<AssignedProfile> assignments,
        IReadOnlyCollection<(int Line, string Owner)> selected)
    {
        var profiles = assignments.ToDictionary(a => a.Name, a => a.Profile, StringComparer.Ordinal);
        var prepared = new List<RouteChange>();
        var pending = changes.Values.Select(c => IPNetwork.Parse(c.Route.Network)).ToArray();
        foreach (var group in selected.Distinct().GroupBy(item => item.Line))
        {
            if (!rows.TryGetValue(group.Key, out var route)) return new(0, $"#{group.Key}");
            var removed = group.Select(item => item.Owner).ToHashSet(StringComparer.Ordinal);
            if (removed.Any(owner => !profiles.TryGetValue(owner, out var profile) || !CanDropBinding(route.Line, profile)))
                return new(0, route.Network);
            var network = IPNetwork.Parse(route.Network);
            if (pending.Any(other => network.Contains(other.BaseAddress) || other.Contains(network.BaseAddress)))
                return new(0, route.Network);
            var remaining = Owners(route).Except(removed).Order(StringComparer.Ordinal).ToArray();
            if (remaining.Length == 0 && profiles.Values.Any(profile => profile.Overlaps(network)))
                return new(0, route.Network);

            var parameters = remaining.Length == 0 ? null : route.Fields.Exit +
                (route.Fields.Options.Length == 0 ? "" : " " + route.Fields.Options) +
                " !" + RouteFields.OwnerPrefix + string.Join('+', remaining);
            var revisions = removed.ToDictionary(owner => owner, owner => profiles[owner].Fingerprint);
            prepared.Add(new RouteChange(route, parameters == null ? null : route.Fields.Exit,
                serviceParameters: parameters, sources: revisions));
        }
        foreach (var change in prepared) changes.Add(change.Route.Line, change);
        return new(prepared.Count, null);
    }

    public ServicePlanResult StageServiceRemoval(string name, string target)
    {
        if (Import != null) return new(0, Import.Name);
        if (!ServiceProfile.IsValidName(name) || !Interfaces.Contains(target))
            throw new ArgumentException("Unknown service or interface.");
        var selected = new List<ServiceEntry>();
        foreach (var entry in ServiceEntries())
        {
            if (entry.Original.Fields.Exit == target && Owners(entry.Original).Contains(name) &&
                (entry.Change is { Sources: null } || OverlapsSplit(entry.Original.Network)))
                return new(0, entry.Original.Network);
            if (entry.Current?.Fields.Exit != target || !Owners(entry.Current).Contains(name)) continue;
            if (ambiguous.Contains(entry.Original.Network) || entry.Current.Fields.Options is not ("" or "auto") ||
                entry.Original.Network == "0.0.0.0/0" || entry.Change is { Sources: null })
                return new(0, entry.Original.Network);
            selected.Add(entry);
        }
        foreach (var entry in selected)
            SetOwners(entry, Owners(entry.Current).Where(owner => owner != name), name, null);
        return new(selected.Count, null);
    }

    private void SetOwners(ServiceEntry entry, IEnumerable<string> names, string service, string? fingerprint)
    {
        var original = entry.Original;
        var owners = string.Join('+', names.Distinct().Order(StringComparer.Ordinal));
        var fields = original.Fields;
        var parameters = owners.Length == 0 ? null : fields.Exit +
            (fields.Options.Length == 0 ? "" : " " + fields.Options) + " !" + RouteFields.OwnerPrefix + owners;
        bool addition = original.Line < 0;
        if (addition ? parameters == null : parameters == original.Parameters)
        {
            changes.Remove(original.Line);
            return;
        }
        var sources = new Dictionary<string, string>(entry.Change?.Sources ?? new Dictionary<string, string>());
        if (fingerprint == null) sources.Remove(service);
        else sources[service] = fingerprint;
        var route = addition ? new StaticRoute(original.Line, original.Network, parameters!, null) : original;
        changes[original.Line] = new RouteChange(route, parameters == null ? null : fields.Exit, addition, parameters, sources);
    }
}
