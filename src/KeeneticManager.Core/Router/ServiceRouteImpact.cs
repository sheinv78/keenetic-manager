using System.Net;

namespace KeeneticManager.Core.Router;

// Compare the effective exits, not the list of commands. A merge or a new owner alone changes no path.
internal sealed class ServiceRouteImpact
{
    private ServiceRouteImpact? left, right;
    private string? before, after, requested;
    private bool inScope;

    internal static string? Verify(IReadOnlyList<ActiveRoute> active, IReadOnlyList<RouteChange> steps,
        IReadOnlyList<ServiceSelection> selections, out IReadOnlyList<IPNetwork> changed)
    {
        var root = new ServiceRouteImpact();
        var replaced = steps.Where(s => !s.IsAddition).Select(s => s.Route.Network).ToHashSet();
        foreach (var path in active)
        {
            var node = root.Find(IPNetwork.Parse(path.Network));
            // Multiple active exits cannot be treated as a known single path.
            node.before = node.before == null || node.before == path.Exit ? path.Exit : "";
            if (!replaced.Contains(path.Network)) node.after = node.before;
        }
        var names = selections.Select(s => s.Name).ToHashSet();
        foreach (var step in steps)
        {
            if (step.Target != null) root.Find(IPNetwork.Parse(step.Route.Network)).after = step.Target;
            if (!step.IsAddition)
                foreach (var part in ServiceOwnership.Read(step.Route))
                    if (names.Contains(part.Owner)) root.Find(part.Network).inScope = true;
        }
        foreach (var selection in selections)
            if (selection.Assignment is { } assignment)
                foreach (var network in assignment.Profile.Networks)
                {
                    var node = root.Find(network);
                    node.inScope = true;
                    node.requested = assignment.Exit;
                }
        var ranges = new List<IPNetwork>();
        changed = ranges.AsReadOnly();
        return Visit(root, 0, 0, null, null, null, false);

        string? Visit(ServiceRouteImpact? node, uint start, int length, string? oldExit, string? newExit,
            string? required, bool allowed)
        {
            oldExit = node?.before ?? oldExit;
            newExit = node?.after ?? newExit;
            required = node?.requested ?? required;
            allowed |= node?.inScope == true;
            if (node?.left != null || node?.right != null)
                return Visit(node.left, start, length + 1, oldExit, newExit, required, allowed) ??
                    Visit(node.right, start | (1u << (31 - length)), length + 1, oldExit, newExit, required, allowed);
            if (required != null && newExit != required || oldExit != newExit && (!allowed || oldExit == "" || newExit == ""))
                return ServiceOwnership.Network(start, length).ToString();
            if (oldExit != newExit) ranges.Add(ServiceOwnership.Network(start, length));
            return null;
        }
    }

    private ServiceRouteImpact Find(IPNetwork prefix)
    {
        var node = this;
        var start = ServiceProfile.Start(prefix);
        for (int bit = 31; bit >= 32 - prefix.PrefixLength; bit--)
            node = (start & (1u << bit)) == 0 ? node.left ??= new() : node.right ??= new();
        return node;
    }
}
