namespace KeeneticManager.Core.Router;

internal sealed record ServiceDnsMatch(DnsRouteList List, int Matched, int Total);

// Сопоставляем только глобальные маршруты DNS. Адреса из кэша не определяют выход для домена.
internal sealed class ServiceDnsIndex
{
    private readonly Dictionary<string, List<DnsRouteList>> bySuffix = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DnsRouteList>> byName = new(StringComparer.OrdinalIgnoreCase);

    internal ServiceDnsIndex(DnsRouteTable table)
    {
        foreach (var list in table.Lists)
        {
            if (list.Unsupported != null || list.Route == null) continue;
            bool hasDomains = false;
            foreach (var entry in list.Includes)
            {
                if (entry.Contains(':') || DnsRouteMove.IsIPv4(entry) || Suffixes(entry).Any(list.Excludes.Contains)) continue;
                if (!bySuffix.TryGetValue(entry, out var lists)) bySuffix[entry] = lists = [];
                lists.Add(list);
                hasDomains = true;
            }
            if (!hasDomains) continue;
            if (!byName.TryGetValue(list.Name, out var names)) byName[list.Name] = names = [];
            names.Add(list);
        }
    }

    internal ServiceDnsMatch[] Match(string name, IReadOnlyList<string> domains)
    {
        // Совпадение названий без списка доменов показываем отдельно, без утверждения о покрытии.
        if (domains.Count == 0)
            return byName.TryGetValue(ServiceProfile.DisplayLabel(name), out var named)
                ? named.Select(list => new ServiceDnsMatch(list, 0, 0)).ToArray() : [];
        var counts = new Dictionary<string, ServiceDnsMatch>();
        foreach (var domain in domains)
        {
            var suffixes = Suffixes(domain.Trim('.').ToLowerInvariant()).ToArray();
            var matched = new HashSet<string>();
            foreach (var suffix in suffixes)
            {
                if (!bySuffix.TryGetValue(suffix, out var lists)) continue;
                foreach (var list in lists)
                {
                    if (!matched.Add(list.Id) || suffixes.Any(list.Excludes.Contains)) continue;
                    int count = counts.GetValueOrDefault(list.Id)?.Matched ?? 0;
                    counts[list.Id] = new(list, count + 1, domains.Count);
                }
            }
        }
        return counts.Values.OrderBy(match => match.List.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static IEnumerable<string> Suffixes(string domain)
    {
        yield return domain;
        for (int i = 0; i < domain.Length; i++)
            if (domain[i] == '.') yield return domain[(i + 1)..];
    }
}
