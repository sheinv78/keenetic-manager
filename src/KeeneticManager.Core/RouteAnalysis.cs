using System.Globalization;

namespace KeeneticManager.Core;

public enum RouteFindingKind
{
    None,
    ExactDuplicate,
    PossibleBackup,
    DifferentPolicy,
    Conflict
}

public sealed record RouteAnalysisEntry(
    int Line, string Command, string Network, string Policy, string Exit, int? Metric,
    RouteFindingKind Kind, int? RelatedLine, bool HasComment);

public enum RouteReason { Original, ExactDuplicate, DifferentComment, PossibleBackup, DifferentPolicy, CompareOptions }

public sealed record RouteFinding(StaticRoute Route, string Source, string? Policy, int? Metric, RouteReason Reason, int ReferenceLine);

public sealed record RouteAnalysis(IReadOnlyList<RouteFinding> Findings, IReadOnlyList<RouteAnalysisEntry> Entries, int Skipped)
{
    internal sealed record Entry(StaticRoute Route, string Source, string? Policy, int? Metric);

    internal static (List<Entry> Entries, int Skipped) ReadEntries(TextReader reader)
    {
        var entries = new List<Entry>();
        string? policy = null;
        int? childIndent = null;
        int line = 0, skipped = 0;
        while (reader.ReadLine() is { } source)
        {
            line++;
            var command = source.TrimStart();
            if (command.Length == 0) continue;
            var indent = source.Length - command.Length;
            if (command.StartsWith('#') || command.StartsWith('!') && command.TrimEnd() != "!") continue;
            if (indent == 0)
            {
                policy = command.StartsWith("ip policy ", StringComparison.Ordinal) ? command[10..].Trim() : null;
                childIndent = null;
            }
            else if (!command.StartsWith('!'))
                childIndent ??= indent;

            if (!command.StartsWith("ip", StringComparison.Ordinal)) continue;
            var words = command.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 2 || words[1] != "route" || words[0] is not ("ip" or "ipv6")) continue;
            if (words[0] != "ip" || words.Length < 4 ||
                (indent > 0 && (string.IsNullOrEmpty(policy) || childIndent != indent)) ||
                !RouteReport.TryReadDestination(words[2], words[3], out var network, out var parameters))
            {
                skipped++;
                continue;
            }
            var route = new StaticRoute(line, network, parameters, null);
            if (route.Fields.Exit.Length == 0)
            {
                skipped++;
                continue;
            }
            entries.Add(new(route, source, policy, ReadMetric(route.Fields.Options)));
        }

        return (entries, skipped);
    }

    public static RouteAnalysis Read(TextReader reader)
    {
        var (entries, skipped) = ReadEntries(reader);
        var findings = new List<RouteFinding>();
        foreach (var prefix in entries.GroupBy(e => e.Route.Network))
        {
            if (prefix.Count() < 2) continue;
            var first = prefix.First();
            foreach (var table in prefix.GroupBy(e => e.Policy))
            {
                // Without comparable metrics, keep the first route as the reference for review.
                var comparable = table.All(e => e.Metric.HasValue);
                var preferred = comparable ? table.MinBy(e => e.Metric)! : table.First();
                var exact = new Dictionary<string, int>();
                var paths = new Dictionary<(string Exit, string Options), StaticRoute>();
                foreach (var entry in table)
                {
                    var route = entry.Route;
                    var path = (route.Fields.Exit, route.Fields.Options);
                    var reason = RouteReason.Original;
                    int reference = route.Line;
                    if (!exact.TryAdd(route.Parameters, route.Line))
                        (reason, reference) = (RouteReason.ExactDuplicate, exact[route.Parameters]);
                    else if (!paths.TryAdd(path, route))
                        (reason, reference) = (route.Fields.Comment != paths[path].Fields.Comment
                            ? RouteReason.DifferentComment : RouteReason.CompareOptions, paths[path].Line);
                    else if (comparable && entry.Metric > preferred.Metric && route.Fields.Exit != preferred.Route.Fields.Exit)
                        (reason, reference) = (RouteReason.PossibleBackup, preferred.Route.Line);
                    else if (entry.Policy != first.Policy && entry == preferred)
                        (reason, reference) = (RouteReason.DifferentPolicy, first.Route.Line);
                    else if (entry != preferred)
                        (reason, reference) = (RouteReason.CompareOptions, preferred.Route.Line);
                    findings.Add(new(route, entry.Source.TrimStart(), entry.Policy, entry.Metric, reason, reference));
                }
            }
        }
        var byLine = findings.ToDictionary(finding => finding.Route.Line);
        var rows = entries.Select(entry =>
        {
            var route = entry.Route;
            var finding = byLine.GetValueOrDefault(route.Line);
            var kind = finding?.Reason switch
            {
                null or RouteReason.Original => RouteFindingKind.None,
                RouteReason.ExactDuplicate => RouteFindingKind.ExactDuplicate,
                RouteReason.PossibleBackup => RouteFindingKind.PossibleBackup,
                RouteReason.DifferentPolicy => RouteFindingKind.DifferentPolicy,
                _ => RouteFindingKind.Conflict
            };
            return new RouteAnalysisEntry(route.Line, entry.Source, route.Network, entry.Policy ?? "",
                route.Fields.Exit, entry.Metric, kind, kind == RouteFindingKind.None ? null : finding?.ReferenceLine,
                route.Fields.Comment.Length > 0);
        }).ToArray();
        return new(findings, rows, skipped);
    }

    private static int? ReadMetric(string options)
    {
        var tokens = options.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int? metric = null;
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] == "auto") continue;
            if (tokens[i] == "metric") i++;
            if (metric != null || i == tokens.Length ||
                !int.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return null;
            metric = value;
        }
        return metric;
    }
}
