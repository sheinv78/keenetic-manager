using System.Globalization;

namespace KeeneticManager.Core;

public enum RouteReason { Original, ExactDuplicate, DifferentComment, PossibleBackup, DifferentPolicy, CompareOptions }

public sealed record RouteFinding(StaticRoute Route, string Source, string? Policy, int? Metric, RouteReason Reason, int ReferenceLine);

public sealed record RouteAnalysis(IReadOnlyList<RouteFinding> Findings, int Skipped)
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
            entries.Add(new(route, command, policy, ReadMetric(route.Fields.Options)));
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
                var preferred = table.Where(e => e.Metric.HasValue).MinBy(e => e.Metric) ?? table.First();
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
                    else if (entry.Metric > preferred.Metric)
                        (reason, reference) = (RouteReason.PossibleBackup, preferred.Route.Line);
                    else if (entry.Policy != first.Policy && entry == preferred)
                        (reason, reference) = (RouteReason.DifferentPolicy, first.Route.Line);
                    else if (entry != preferred)
                        (reason, reference) = (RouteReason.CompareOptions, preferred.Route.Line);
                    findings.Add(new(route, entry.Source, entry.Policy, entry.Metric, reason, reference));
                }
            }
        }
        return new(findings, skipped);
    }

    private static int? ReadMetric(string options)
    {
        var tokens = options.Split(' ', StringSplitOptions.RemoveEmptyEntries);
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
