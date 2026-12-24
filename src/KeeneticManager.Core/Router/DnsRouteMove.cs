using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;

namespace KeeneticManager.Core.Router;

internal sealed record DnsRouteMove(ImmutableArray<RouterClient.TransferStep> Steps)
{
    internal bool ToDns => !Steps[0].Adding;

    internal DnsRouteMove? Reverse(int count) => count == 0 ? null :
        new([.. Steps.Take(count).Reverse().Select(step => step.Reverse())]);

    // Только явно настроенные IPv4. Числовые доменные зоны и адреса из кэша сюда не попадают.
    internal static bool TryNetwork(string entry, out IPNetwork network)
    {
        network = default;
        return entry.Count(c => c == '.') == 3 && !entry.Contains(':') &&
            IPNetwork.TryParse(entry.Contains('/') ? entry : entry + "/32", out network) &&
            network.BaseAddress.AddressFamily == AddressFamily.InterNetwork;
    }

    internal static bool IsIPv4(string entry) => TryNetwork(entry, out _);

    internal static IEnumerable<IPNetwork> Networks(IEnumerable<string> entries)
    {
        foreach (var entry in entries)
            if (TryNetwork(entry, out var network)) yield return network;
    }
}

public sealed partial class RouteDraft
{
    internal string? CheckDnsSource(IReadOnlyCollection<StaticRoute> selected, out DnsRouteBinding? binding)
    {
        binding = null;
        if (PlanCount != 0 || Address == null) return "ServicePendingPlan";
        if (selected.Count == 0 || selected.DistinctBy(r => r.Line).Count() != selected.Count)
            return "DnsMoveUnsupported";
        foreach (var route in selected)
        {
            var fields = route.Fields;
            if (ServiceOwnership.IsManaged(fields.DisplayComment)) return "DnsMoveManaged";
            if (!CanStage(route, null) || route.Network == "0.0.0.0/0" ||
                fields.Options is not ("" or "auto" or "auto reject") ||
                !new RouterClient.TransferStep(route, false).Reversible) return "DnsMoveUnsupported";
            var current = new DnsRouteBinding(fields.Exit, fields.Options != "", fields.Options == "auto reject");
            if (binding != null && binding != current) return "DnsMoveDifferent";
            binding = current;
        }
        return CheckMoveNetworks(selected.Select(r => IPNetwork.Parse(r.Network)).ToArray(), null);
    }

    internal string? StageRoutesToDns(IReadOnlyCollection<StaticRoute> selected, string name, string? id = null)
    {
        var issue = CheckDnsSource(selected, out var binding);
        if (issue != null) return issue;
        var list = id == null ? null : DnsLists.Find(id);
        if (id != null && (list == null || list.Route != binding)) return "DnsMoveDifferent";
        if (list?.Unsupported != null) return list.Unsupported;
        var entries = selected.Select(r => r.Network.EndsWith("/32", StringComparison.Ordinal)
            ? r.Network[..^3] : r.Network).ToArray();
        if (list != null && IntersectsExclusion(list, selected.Select(r => IPNetwork.Parse(r.Network)).ToArray()))
            return "DnsMoveExcluded";
        var move = new DnsRouteMove([.. selected.OrderBy(r => r.Line).Select(r => new RouterClient.TransferStep(r, false))]);
        issue = DnsRoutePlan.Prepare(this, id, list?.Name ?? name,
            string.Join('\n', list == null ? entries : list.Includes.Concat(entries)),
            list == null ? "" : string.Join('\n', list.Excludes), binding, false, out var plan, move);
        if (issue == null) DnsRoutes = plan;
        return issue;
    }

    internal string? StageDnsToRoutes(string id)
    {
        if (PlanCount != 0 || Address == null) return "ServicePendingPlan";
        var list = DnsLists.Find(id);
        if (list == null || list.Id != id) return "DnsListUnknown";
        if (list.Unsupported != null) return list.Unsupported;
        if (list.Route is not { } binding) return "DnsMoveNoExit";
        var networks = DnsRouteMove.Networks(list.Includes).ToArray();
        if (networks.Length == 0) return "DnsMoveNoIPv4";
        if (networks.Any(n => n.PrefixLength == 0)) return "DnsMoveDefault";
        var delete = networks.Length == list.Includes.Count;
        if (delete && list.Excludes.Count != 0 || IntersectsExclusion(list, networks)) return "DnsMoveExcluded";
        if (networks.Any(n => existingNetworks.Contains(n.ToString())) || networks.Distinct().Count() != networks.Length)
            return "DnsMoveConflict";
        var issue = CheckMoveNetworks(networks, id);
        if (issue != null) return issue;

        var parameters = binding + (IsValidComment(list.Name) ? " !" + list.Name : "");
        var move = new DnsRouteMove([.. networks.Select(n => new RouterClient.TransferStep(
            new StaticRoute(0, n.ToString(), parameters, null), true))]);
        var remaining = list.Includes.Where(entry => !DnsRouteMove.IsIPv4(entry));
        issue = DnsRoutePlan.Prepare(this, id, list.Name, string.Join('\n', remaining),
            string.Join('\n', list.Excludes), binding, delete, out var plan, move);
        if (issue == null) DnsRoutes = plan;
        return issue;
    }

    private string? CheckMoveNetworks(IPNetwork[] networks, string? sourceId)
    {
        if (IPAddress.TryParse(Address?.Host, out var router) && networks.Any(n => n.Contains(router)))
            return "DnsMoveRouter";
        var selected = networks.ToHashSet();
        foreach (var list in DnsLists.Lists)
            if (list.Id != sourceId && (list.Route != null || list.Unsupported != null) &&
                DnsRouteMove.Networks(list.Includes).Any(selected.Contains)) return "DnsMoveConflict";
        return null;
    }

    private static bool IntersectsExclusion(DnsRouteList list, IPNetwork[] networks) =>
        DnsRouteMove.Networks(list.Excludes).Any(excluded => networks.Any(n => Overlaps(n, excluded)));
}
