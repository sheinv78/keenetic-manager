using System.Net;

namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    internal bool IsProtectedHost(IPAddress ip) => !NetworkRegistry.IsPublic(new IPNetwork(ip, 32)) ||
        IsLocalAddress(ip) || Tunnels.Any(tunnel => tunnel.Endpoints.Contains(ip));

    internal string? StageHostAddress(HostPath path, string provider)
    {
        if (Address == null || PlanCount != 0) return "ServicePendingPlan";
        if (!ServiceProviders.Contains(provider) || !IsTunnelInterface(path.Exit)) return "HostConflict";
        if (IsProtectedHost(path.Address)) return "HostProtected";
        var host = $"{path.Address}/32";
        var exact = Report.Routes.Where(rule => rule.Network == host).ToArray();
        // Если сам роутер создал /32, дублирующий маршрут не гарантирует выбор провайдера.
        if (exact.Length == 0)
            return path.Routes.All(route => route.Network != host) && StageAddition(host, provider) ? null : "HostConflict";
        if (exact is not [var rule] || rule.Fields.Exit != path.Exit ||
            path.Routes.Count(route => route.Network == host) != 1) return "HostConflict";
        return Stage([rule], provider) ? null : "HostConflict";
    }

    internal string? StageHostDomain(HostRouteCheck check, string provider)
    {
        if (Address == null || PlanCount != 0) return "ServicePendingPlan";
        if (!ServiceProviders.Contains(provider) || check.Paths.Length == 0 || IPAddress.TryParse(check.Host, out _))
            return "HostConflict";
        if (check.Paths.Any(path => IsProtectedHost(path.Address))) return "HostProtected";
        // Не меняем выход всего списка из-за одного имени и не дублируем родительскую зону.
        var related = DnsLists.Lists.Where(list => list.Includes.Any(entry => entry == check.Host ||
            check.Host.EndsWith("." + entry, StringComparison.Ordinal) ||
            entry.EndsWith("." + check.Host, StringComparison.Ordinal))).ToArray();
        if (related.Length == 0)
            return StageDnsList(null, check.Host, check.Host, "", new(provider, true, false));
        if (related is not [{ Unsupported: null, Includes.Count: 1 } match] || !match.Includes.Contains(check.Host))
            return "ServiceSharedDns";
        return StageDnsList(match.Id, match.Name, check.Host, string.Join('\n', match.Excludes),
            new(provider, match.Route?.Auto ?? true, match.Route?.Reject ?? false));
    }

    internal bool CanExcludeFromDns(HostDnsMatch match, string value)
    {
        var list = match.List;
        if (match.Cached || match.Exclusion != null || list.Unsupported != null ||
            list.Route == null || !IsTunnelInterface(list.Route.Interface) || DnsLists.Find(list.Id) != list ||
            !list.Includes.Contains(match.Entry)) return false;
        if (IPAddress.TryParse(value, out var ip))
            return !IsProtectedHost(ip) && DnsRouteMove.TryNetwork(match.Entry, out var network) && network.Contains(ip);
        return ServiceDnsIndex.Suffixes(value).Contains(match.Entry);
    }

    internal string? StageHostDnsExclusion(HostDnsMatch match, string value)
    {
        if (Address == null || PlanCount != 0) return "ServicePendingPlan";
        if (!CanExcludeFromDns(match, value)) return "HostConflict";
        var list = match.List;
        var includes = list.Includes.Remove(value);
        var excludes = list.Excludes;
        var route = list.Route;
        // Если список опустел бы, оставляем его и отключаем только маршрут.
        if (includes.Count == 0)
        {
            includes = list.Includes;
            route = null;
        }
        else if (IPAddress.TryParse(value, out var ip)
            ? DnsRouteMove.Networks(includes).Any(network => network.Contains(ip))
            : ServiceDnsIndex.Suffixes(value).Any(includes.Contains))
            excludes = excludes.Add(value);
        return StageDnsList(list.Id, list.Name, string.Join('\n', includes), string.Join('\n', excludes), route);
    }

    internal static bool IsIsolatedHostRule(StaticRoute rule, IReadOnlyList<ActiveRoute> active)
    {
        var network = IPNetwork.Parse(rule.Network);
        bool found = false;
        foreach (var route in active)
        {
            var other = IPNetwork.Parse(route.Network);
            if (other.PrefixLength < network.PrefixLength || !network.Contains(other.BaseAddress)) continue;
            if (found || route.Network != rule.Network || route.Exit != rule.Fields.Exit) return false;
            found = true;
        }
        return found;
    }

    internal StaticRoute? HostRule(HostPath path, IReadOnlyList<ActiveRoute> active)
    {
        if (!IsTunnelInterface(path.Exit) || IsProtectedHost(path.Address) ||
            path.Routes.FirstOrDefault() is not { Network: not "0.0.0.0/0" } winner) return null;
        var rule = Report.Routes.FirstOrDefault(saved => saved.Network == winner.Network);
        if (rule == null || rule.Fields.Exit != path.Exit || !CanStage(rule, null) ||
            !IsIsolatedHostRule(rule, active)) return null;
        var network = IPNetwork.Parse(rule.Network);
        if (!network.Contains(path.Address)) return null;
        if (network.PrefixLength == 32) return rule;
        // Более узкие замены не должны перехватить трафик вложенных сетей, даже временно неактивных.
        if (ServiceOwnership.IsSplit(rule.Fields.Comment) || rule.Fields.Options is not ("" or "auto") ||
            !RouterText.CanPreserveRouteComment(rule.Fields.Comment) || !NetworkRegistry.IsPublic(network)) return null;
        foreach (var saved in Report.Routes)
        {
            var other = IPNetwork.Parse(saved.Network);
            if (other.PrefixLength > network.PrefixLength && network.Contains(other.BaseAddress)) return null;
        }
        return rule;
    }

    internal string? StageHostExclusion(HostPath path, IReadOnlyList<ActiveRoute> active)
    {
        if (Address == null || PlanCount != 0) return "ServicePendingPlan";
        if (HostRule(path, active) is not { } rule) return "HostConflict";
        var network = IPNetwork.Parse(rule.Network);
        var additions = new List<RouteChange>();
        uint address = ServiceProfile.Start(new IPNetwork(path.Address, 32));
        // На каждом уровне оставляем соседнюю половину. В конце останется только исключаемый адрес.
        for (int length = network.PrefixLength + 1; length <= 32; length++)
        {
            uint bit = 1u << (32 - length);
            var sibling = ServiceOwnership.Network((address & ~(bit - 1)) ^ bit, length);
            var child = new StaticRoute(--nextDraftLine, sibling.ToString(), rule.Parameters, null);
            additions.Add(new(child, rule.Fields.Exit, isAddition: true, serviceParameters: rule.Parameters));
        }
        changes.Add(rule.Line, new RouteChange(rule, null, splitAdditions: additions) { ExcludedHost = path.Address });
        return null;
    }
}
