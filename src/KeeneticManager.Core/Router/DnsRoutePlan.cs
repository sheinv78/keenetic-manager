using System.Collections.Immutable;

namespace KeeneticManager.Core.Router;

internal sealed class DnsRoutePlan
{
    internal sealed record Step(string Command, DnsRouteList? Result, int StaticSteps = 0);
    private readonly RouterClient.ConfigurationState remainder;
    internal DnsRouteList? Before { get; }
    internal DnsRouteList? After { get; }
    internal DnsRouteMove? Move { get; }
    internal IReadOnlyList<Step> Steps { get; }
    internal string Id => (Before ?? After!).Id;

    private DnsRoutePlan(DnsRouteList? before, DnsRouteList? after, RouterClient.ConfigurationState rest,
        DnsRouteMove? move = null)
    {
        Before = before;
        After = after;
        remainder = rest;
        Move = move;
        Steps = Changes().ToArray();
    }

    internal static string? Prepare(RouteDraft draft, string? id, string name, string includes, string excludes,
        DnsRouteBinding? route, bool delete, out DnsRoutePlan? plan, DnsRouteMove? move = null)
    {
        plan = null;
        var table = draft.DnsLists;
        var before = id == null ? null : table.Find(id);
        if (id != null && (before == null || before.Id != id) || delete && before == null)
            return "DnsListUnknown";
        if (before?.Unsupported != null) return before.Unsupported;
        if (before?.Route != null && !draft.Interfaces.Contains(before.Route.Interface))
            return "DnsListComplexRoute";

        id ??= table.NextId();
        DnsRouteList? after = null;
        if (!delete)
        {
            name = name.Trim();
            if (!TunnelRename.Valid(name)) return "DnsListInvalidName";
            if (table.Lists.Any(l => l.Id != id && string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)))
                return "DnsListDuplicate";
            if (route != null && (!draft.Interfaces.Contains(route.Interface) ||
                route.Interface is "auto" or "reject" || route.Reject && !route.Auto)) return "DnsListInvalidExit";

            static ImmutableSortedSet<string> Parse(string text) =>
                text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(DnsRouteList.Normalize).ToImmutableSortedSet(StringComparer.Ordinal);
            try
            {
                after = new(id)
                {
                    Description = before?.Name == name ? before.Description : name,
                    Includes = Parse(includes), Excludes = Parse(excludes), Route = route
                };
            }
            catch (InvalidDataException) { return "DnsListInvalidEntry"; }
            if (after.Includes.Count == 0 || after.Includes.Overlaps(after.Excludes)) return "DnsListInvalidEntry";
            if (after.Matches(before)) return "DnsListUnchanged";
        }

        plan = new(before, after, new RouterClient.ConfigurationState(new DnsRouteTable(draft.Baseline, id).Remainder), move);
        return null;
    }

    internal DnsRoutePlan AfterServiceRoutes(IEnumerable<RouterClient.RouteStep> steps) =>
        new(Before, After, remainder.WithSteps(steps));

    private RouterClient.ConfigurationState RestAfter(int count) =>
        count == 0 ? remainder : remainder.WithSteps(Move!.Steps.Take(count));

    internal bool MatchesProgress(string configuration, int sent) => sent == 0
        ? Matches(configuration, Before, 0)
        : Matches(configuration, Steps[sent - 1].Result, Steps[sent - 1].StaticSteps);

    internal bool Matches(string configuration, DnsRouteList? expected, int? staticSteps = null)
    {
        var table = new DnsRouteTable(configuration, Id);
        var current = table.Find(Id);
        return (expected == null ? table.Absent(Id) : expected.Matches(current)) &&
            RestAfter(staticSteps ?? Move?.Steps.Length ?? 0).Matches(table.Remainder);
    }

    internal DnsRoutePlan Restore(int sent)
    {
        var last = Steps[sent - 1];
        return new(last.Result, Before, RestAfter(last.StaticSteps), Move?.Reverse(last.StaticSteps));
    }

    private IEnumerable<Step> Changes()
    {
        // В обоих направлениях создаём и сверяем все новые правила до снятия старых.
        int count = 0;
        if (Move is { ToDns: false })
            foreach (var step in Move.Steps) yield return new(step.Command, Before, ++count);
        foreach (var step in DnsChanges()) yield return step with { StaticSteps = count };
        if (Move is { ToDns: true })
            foreach (var step in Move.Steps) yield return new(step.Command, After, ++count);
    }

    private IEnumerable<Step> DnsChanges()
    {
        var group = $"object-group fqdn {Id}";
        var current = Before ?? new DnsRouteList(Id);
        // При смене выхода снимаем старый маршрут непосредственно перед добавлением нового.
        if (current.Route is { } previous && After?.Route == null)
        {
            current = current with { Route = null };
            yield return new(previous.Command(Id, false), current);
        }
        if (After == null)
        {
            yield return new($"no {group}", null);
            yield break;
        }

        if (current.Description != After.Description)
        {
            current = current with { Description = After.Description };
            yield return new(After.Description == null ? $"no {group} description" :
                $"{group} description \"{After.Description}\"", current);
        }
        // При переносе между включениями и исключениями сначала убираем противоположную запись.
        foreach (var value in current.Includes.Intersect(After.Excludes))
        {
            current = current with { Includes = current.Includes.Remove(value) };
            yield return new($"no {group} include {value}", current);
        }
        foreach (var value in After.Excludes.Except(current.Excludes))
        {
            current = current with { Excludes = current.Excludes.Add(value) };
            yield return new($"{group} exclude {value}", current);
        }
        foreach (var value in current.Excludes.Except(After.Excludes))
        {
            current = current with { Excludes = current.Excludes.Remove(value) };
            yield return new($"no {group} exclude {value}", current);
        }
        foreach (var value in After.Includes.Except(current.Includes))
        {
            current = current with { Includes = current.Includes.Add(value) };
            yield return new($"{group} include {value}", current);
        }
        foreach (var value in current.Includes.Except(After.Includes))
        {
            current = current with { Includes = current.Includes.Remove(value) };
            yield return new($"no {group} include {value}", current);
        }
        if (current.Route is { } old && old.Interface != After.Route?.Interface)
        {
            current = current with { Route = null };
            yield return new(old.Command(Id, false), current);
        }
        if (current.Route != After.Route) yield return new(After.Route!.Command(Id, true), After);
        else if (Before == null && current.Description == null && current.Includes.Count == 0 && current.Excludes.Count == 0)
            yield return new(group, After);
    }
}

public sealed partial class RouteDraft
{
    private DnsRouteTable? dnsLists;
    internal DnsRouteTable DnsLists => dnsLists ??= new(Baseline);
    internal DnsRoutePlan? DnsRoutes { get; private set; }
    internal string? StageDnsList(string? id, string name, string includes, string excludes, DnsRouteBinding? route,
        bool delete = false)
    {
        if (PlanCount != 0 || Address == null) return "ServicePendingPlan";
        var issue = DnsRoutePlan.Prepare(this, id, name, includes, excludes, route, delete, out var plan);
        DnsRoutes = plan;
        return issue;
    }
}
