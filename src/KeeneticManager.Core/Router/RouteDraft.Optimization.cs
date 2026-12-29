using System.Net;

namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    // Work on a separate draft. Opening the suggestions must not change the user's plan.
    public RouteDraft? PreviewOptimization(IReadOnlyList<ActiveRoute> active, CancellationToken token = default)
    {
        if (PlanCount != 0 || Report.Skipped != 0 || active.Count == 0) return null;
        var preview = new RouteDraft(Address, Baseline)
        {
            SavedBaseline = SavedBaseline,
            InitialDifference = InitialDifference,
            InitialGroups = InitialGroups,
            ClientMacSuffix = ClientMacSuffix
        };
        return preview.Optimize(active, token) ? preview : null;
    }

    private bool Optimize(IReadOnlyList<ActiveRoute> active, CancellationToken token)
    {
        var paths = active.ToLookup(path => path.Network);
        // Ineligible static and dynamic routes still bound the ranges that can be combined.
        var occupied = existingNetworks.Concat(active.Select(path => path.Network)).Select(IPNetwork.Parse).ToHashSet();
        var originals = new Dictionary<string, StaticRoute>();
        var blocks = new Dictionary<IPNetwork, Block>();
        var networks = Report.Routes.Select(route => (Route: route, Network: IPNetwork.Parse(route.Network)))
            .OrderBy(item => ServiceProfile.Start(item.Network)).ThenBy(item => item.Network.PrefixLength);
        foreach (var (route, network) in networks)
        {
            token.ThrowIfCancellationRequested();
            var fields = route.Fields;
            if (network.PrefixLength == 0 || !CanStage(route, null) || !IsInterface(fields.Exit) ||
                fields.Options is not ("" or "auto") || paths[route.Network].Count() != 1) continue;
            var path = paths[route.Network].First();
            if (path.Exit != fields.Exit || path.Metric == null) continue;

            var parts = ServiceOwnership.Read(route);
            if (parts.Count == 0 && (ServiceOwnership.IsManaged(fields.Comment) ||
                !route.Parameters.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '!' or '+' or ':' or '(' or ')')))
                continue;
            originals.Add(route.Network, route);
            blocks.Add(network, new(fields.Options, parts, path, parts.Count == 0 ? route.Parameters : null));
        }

        int before = blocks.Count;
        Combine(blocks, occupied);
        if (blocks.Count >= before) return false;
        token.ThrowIfCancellationRequested();
        var ordered = blocks.OrderBy(pair => ServiceProfile.Start(pair.Key)).ThenBy(pair => pair.Key.PrefixLength)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        FinishRebuild("", active, paths, originals, ordered, before, null, null);
        if (Rebuild is not { } plan) return false;

        // Sweep all boundaries together, including the routes we didn't touch. Reject any
        // change in the winning path and any new coverage, even for one address.
        var removed = plan.Steps.Where(step => step.Target == null).Select(step => step.Route.Network).ToHashSet();
        var added = plan.Steps.Where(step => step.IsAddition)
            .ToDictionary(step => step.Route.Network, step => plan.ExpectedPaths[step.Route.Network]);
        var intervals = RouteCleanup.ComparePaths(active, removed, added);
        if (intervals == 0) return false;
        Rebuild = plan with
        {
            Target = string.Join(", ", plan.Steps.Select(step => step.Route.Fields.DisplayExit).Distinct()),
            Before = Report.Routes.Count,
            After = Report.Routes.Count - removed.Count + added.Count,
            VerifiedIntervals = intervals
        };
        return true;
    }
}
