using System.Net;

namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    private const string OwnerPrefix = "KM:";
    private sealed record ServiceEntry(StaticRoute Original, StaticRoute? Current, RouteChange? Change);

    private IEnumerable<ServiceEntry> ServiceEntries()
    {
        var planned = Rebuild?.Steps.ToDictionary(step => step.Route.Line) ?? changes;
        foreach (var original in Report.Routes)
        {
            planned.TryGetValue(original.Line, out var change);
            var current = change == null ? original : change.Replacement == null ? null :
                new StaticRoute(original.Line, original.Network, change.Replacement, null);
            yield return new(original, current, change);
        }
        foreach (var change in planned.Values.Where(c => c.IsAddition))
            yield return new(change.Route, change.Route, change);
    }

    public static string[] Owners(StaticRoute? route) => route == null ? [] :
        ServiceOwnership.Read(route).Select(part => part.Owner).Distinct().ToArray();
    public int CountServiceRoutes(string name, string target, bool includeDraft) => includeDraft
        ? ServiceEntries().Count(e => e.Current?.Fields.Exit == target && Owners(e.Current).Contains(name))
        : Report.Routes.Count(r => r.Fields.Exit == target && Owners(r).Contains(name));

    public IEnumerable<string> ConfiguredServiceNames => Report.Routes.SelectMany(Owners).Distinct();

    public IEnumerable<string> ServicesOnTunnel(string source) => Report.Routes.Where(r => r.Fields.Exit == source)
        .SelectMany(Owners).Distinct().Order(StringComparer.OrdinalIgnoreCase);

    public bool HasLegacyLabels(string name, string target) => ServiceProfile.IsCatalogId(name) &&
        Report.Routes.Any(r => r.Fields.Exit == target && r.Fields.Comment == ServiceProfile.DisplayLabel(name));

    public ServicePlanResult StageLegacyServiceLabels(ServiceProfile profile, string target)
    {
        if (Resolver != null || Zone != null || IsTunnelTransfer) return new(0, target);
        if (Rebuild != null) return new(0, Rebuild.Target);
        if (Cleanup != null) return new(0, Cleanup.Items[0].Route.Network);
        if (Merge != null) return new(0, Merge.Network);
        if (Import != null) return new(0, Import.Name);
        if (!Interfaces.Contains(target) || !profile.IsCatalog)
            throw new ArgumentException("Unknown catalog service or interface.");
        var networks = profile.Networks.Select(n => n.ToString()).ToHashSet();
        var selected = Report.Routes.Where(r => r.Fields.Exit == target && r.Fields.Comment == profile.DisplayName &&
            networks.Contains(r.Network)).ToArray();
        foreach (var row in selected)
            if (ambiguous.Contains(row.Network) || row.Fields.Options is not ("" or "auto") || changes.ContainsKey(row.Line))
                return new(0, row.Network);
        foreach (var row in selected)
            SetOwners(new(row, row, null), [profile.Name], profile.Name, profile.Fingerprint);
        return new(selected.Length, null);
    }

    public ServicePlanResult StageService(ServiceProfile profile, string target)
    {
        if (Resolver != null || Zone != null || IsTunnelTransfer) return new(0, target);
        if (Rebuild != null) return new(0, Rebuild.Target);
        if (Cleanup != null) return new(0, Cleanup.Items[0].Route.Network);
        if (Merge != null) return new(0, Merge.Network);
        if (Import != null) return new(0, Import.Name);
        if (!Interfaces.Contains(target)) throw new ArgumentException("Unknown interface.", nameof(target));
        var covered = new HashSet<(uint Start, int Prefix)>();
        var exact = new Dictionary<string, ServiceEntry>();
        var shared = new List<(ServiceEntry Entry, string Label)>();
        foreach (var entry in ServiceEntries())
        {
            var row = entry.Current ?? entry.Original;
            if (row.Network == "0.0.0.0/0") continue;
            var network = IPNetwork.Parse(row.Network);
            if (!profile.Overlaps(network)) continue;
            if (row.Fields.Exit != target || ambiguous.Contains(row.Network) ||
                row.Fields.Options is not ("" or "auto") || entry.Change is { Sources: null })
                return new(0, row.Network);
            if (ServiceOwnership.IsSplit(row.Fields.Comment))
            {
                var ranges = ServiceOwnership.Read(row);
                if (ranges.Count == 0) return new(0, row.Network);
                foreach (var part in ranges.Where(part => part.Owner == profile.Name))
                    covered.Add((ServiceProfile.Start(part.Network), part.Network.PrefixLength));
                // Добавляем владельца всей сети или известной части, сохраняя границы остальных.
                var additions = profile.Networks.Where(candidate =>
                    (candidate.Equals(network) || ranges.Any(part => part.Network.Equals(candidate))) &&
                    !ranges.Any(part => part.Owner == profile.Name && part.Network.PrefixLength <= candidate.PrefixLength &&
                        part.Network.Contains(candidate.BaseAddress))).ToArray();
                if (additions.Length > 0)
                {
                    var label = ServiceOwnership.Format(network,
                        [.. ranges, .. additions.Select(candidate => new ServiceRange(profile.Name, candidate))]);
                    if (label == null) return new(0, row.Network);
                    shared.Add((entry, label));
                    foreach (var candidate in additions)
                        covered.Add((ServiceProfile.Start(candidate), candidate.PrefixLength));
                }
                continue;
            }
            exact[row.Network] = entry;
            var owners = Owners(entry.Current);
            if (entry.Current != null && (owners.Length == 0 || owners.Contains(profile.Name)))
                covered.Add((ServiceProfile.Start(network), network.PrefixLength));
        }

        foreach (var (entry, label) in shared)
            SetLabel(entry, label, profile.Name, profile.Fingerprint);
        int changed = shared.Count;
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

    public ServicePlanResult StageServiceRemoval(string name, string target, IReadOnlyList<ActiveRoute>? active = null)
    {
        if (Resolver != null || Zone != null || IsTunnelTransfer) return new(0, target);
        if (Rebuild != null) return new(0, Rebuild.Target);
        if (Cleanup != null) return new(0, Cleanup.Items[0].Route.Network);
        if (Merge != null) return new(0, Merge.Network);
        if (Import != null) return new(0, Import.Name);
        if (!(ServiceProfile.IsValidName(name) || ServiceProfile.IsCatalogId(name)) || !Interfaces.Contains(target))
            throw new ArgumentException("Unknown service or interface.");
        if (RequiresSplit(name, target))
            return active == null || PlanCount != 0 ? new(0, target) : RebuildServices(target, active, name);
        var selected = new List<ServiceEntry>();
        foreach (var entry in ServiceEntries())
        {
            if (entry.Change is { Sources: null } && entry.Original.Fields.Exit == target && Owners(entry.Original).Contains(name))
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
        var owners = string.Join('+', names.Distinct().Order(StringComparer.Ordinal));
        SetLabel(entry, owners.Length == 0 ? null : OwnerPrefix + owners, service, fingerprint);
    }

    private void SetLabel(ServiceEntry entry, string? label, string service, string? fingerprint)
    {
        var original = entry.Original;
        var fields = original.Fields;
        var parameters = label == null ? null : fields.Exit +
            (fields.Options.Length == 0 ? "" : " " + fields.Options) + " !" + label;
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
