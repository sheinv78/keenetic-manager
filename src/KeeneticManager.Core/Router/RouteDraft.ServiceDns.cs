namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    internal string? DnsServiceName { get; private set; }

    // Подсказка для профиля без доменов. Перед сменой выхода сверяем сам состав списка.
    internal DnsRouteList? NamedServiceList(string name)
    {
        var matches = DnsLists.Lists.Where(list =>
            string.Equals(list.Name, ServiceProfile.DisplayLabel(name), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches is [{ Unsupported: null, Includes.Count: > 0 } match] &&
            match.Includes.All(entry => !entry.Contains(':') && !DnsRouteMove.IsIPv4(entry)) ? match : null;
    }

    internal ServicePlanResult StageServiceWithDns(string name, string? target, string domains,
        ServiceSelection? addresses, IReadOnlyList<ActiveRoute> active, bool manualDomains = false)
    {
        static ServicePlanResult Error(string key) => new(0, null) { Issue = key };
        if (PlanCount != 0 || Address == null) return Error("ServicePendingPlan");
        if (target != null && !OutboundInterfaces.Contains(target)) return Error("DnsListInvalidExit");
        if (addresses != null && (addresses.Name != name || addresses.Assignment?.Exit != target))
            return Error("ServiceConflict");

        HashSet<string> entries;
        try
        {
            entries = domains.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(CustomServiceSnapshot.Normalize).ToHashSet(StringComparer.Ordinal);
        }
        catch (InvalidDataException) { return Error("ServiceInvalidDomains"); }
        if (entries.Count == 0) return Error("ServiceInvalidDomains");

        // Частичное совпадение не даёт права менять выход для остальных доменов или сетей.
        // Также не создаём вторую привязку поверх уже действующего правила для родительского домена.
        var suffixes = entries.SelectMany(ServiceDnsIndex.Suffixes).ToHashSet(StringComparer.Ordinal);
        DnsRouteList? existing = null;
        foreach (var list in DnsLists.Lists)
        {
            if (list.Includes.SetEquals(entries))
            {
                // У введённых вручную доменов нет связи с профилем, кроме имени списка.
                if (existing != null || list.Unsupported != null || manualDomains &&
                    !string.Equals(list.Name, ServiceProfile.DisplayLabel(name), StringComparison.OrdinalIgnoreCase))
                    return Error("ServiceSharedDns");
                existing = list;
            }
            else if ((list.Route != null || list.Unsupported != null) && list.Includes.Any(entry =>
                suffixes.Contains(entry) || ServiceDnsIndex.Suffixes(entry).Any(entries.Contains)))
                return Error("ServiceSharedDns");
        }

        if (target == null && existing?.Route == null) return Error("DnsListUnchanged");
        var route = target == null ? null : new DnsRouteBinding(target, existing?.Route?.Auto ?? true,
            existing?.Route?.Reject ?? false);
        var issue = DnsRoutePlan.Prepare(this, existing?.Id, existing?.Name ?? ServiceProfile.DisplayLabel(name),
            string.Join('\n', entries), existing == null ? "" : string.Join('\n', existing.Excludes), route, false, out var dns);
        if (issue != null && issue != "DnsListUnchanged") return Error(issue);

        // Обе части попадают в план только после проверки всех конфликтов.
        var result = addresses == null ? new ServicePlanResult(0, null) : StageServiceSelections([addresses], active);
        if (result.Conflict != null) return result;
        DnsRoutes = dns;
        if (dns != null) DnsServiceName = name;
        return result with { Added = result.Added + (dns == null ? 0 : 1) };
    }
}
