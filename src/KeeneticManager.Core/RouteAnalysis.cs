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

public sealed record RouteAnalysis(IReadOnlyList<RouteAnalysisEntry> Entries, int Skipped)
{
    private sealed record ScopeFirst(RouteAnalysisEntry Entry, bool MetricOnly);

    // This is a diagnostic only: a difference in metrics can suggest a backup,
    // but configuration alone does not establish whether either route is active.
    public static RouteAnalysis Read(TextReader reader)
    {
        var entries = new List<RouteAnalysisEntry>();
        var byNetwork = new Dictionary<string, RouteAnalysisEntry>();
        var byScope = new Dictionary<(string Network, string Policy), ScopeFirst>();
        var exact = new Dictionary<(string Network, string Policy, string Parameters), RouteAnalysisEntry>();
        string? policy = null;
        int? policyIndent = null;
        int lineNumber = 0, skipped = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0)
                continue;
            int indent = line.Length - trimmed.Length;
            if (trimmed.StartsWith('!') || trimmed.StartsWith('#'))
            {
                if (indent == 0 && trimmed.TrimEnd() == "!")
                {
                    policy = null;
                    policyIndent = null;
                }
                continue;
            }
            var words = trimmed.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
            if (indent == 0)
            {
                policy = words.Length == 3 && words[0] == "ip" && words[1] == "policy" ? words[2] : null;
                policyIndent = null;
            }
            else if (policy is not null && policyIndent is null)
                policyIndent = indent;

            if (words.Length < 2 || words[1] != "route" || words[0] is not ("ip" or "ipv6"))
                continue;
            if (words[0] != "ip" || words.Length < 4 ||
                (indent > 0 && (policy is null || indent != policyIndent)) ||
                !RouteReport.TryReadDestination(words[2], words[3], out var network, out var parameters))
            {
                skipped++;
                continue;
            }

            string scope = indent == 0 ? "" : policy!;
            var fields = RouteFields.Read(parameters);
            int? metric = ReadMetric(fields.Options);
            bool metricOnly = metric.HasValue && IsMetricOnly(fields.Options);
            RouteFindingKind kind = RouteFindingKind.None;
            RouteAnalysisEntry? related = null;
            if (exact.TryGetValue((network, scope, parameters), out related))
                kind = RouteFindingKind.ExactDuplicate;
            else if (byScope.TryGetValue((network, scope), out var firstInScope))
            {
                related = firstInScope.Entry;
                kind = fields.Exit != related.Exit && metricOnly && firstInScope.MetricOnly && metric != related.Metric
                    ? RouteFindingKind.PossibleBackup : RouteFindingKind.Conflict;
            }
            else if (byNetwork.TryGetValue(network, out related))
                kind = RouteFindingKind.DifferentPolicy;

            var entry = new RouteAnalysisEntry(lineNumber, line, network, scope, fields.Exit, metric, kind, related?.Line, fields.Comment.Length > 0);
            entries.Add(entry);
            byNetwork.TryAdd(network, entry);
            byScope.TryAdd((network, scope), new ScopeFirst(entry, metricOnly));
            exact.TryAdd((network, scope, parameters), entry);
        }
        return new RouteAnalysis(entries, skipped);
    }

    private static int? ReadMetric(string options)
    {
        var tokens = options.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int? metric = null;
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] != "metric") continue;
            if (metric.HasValue || i + 1 >= tokens.Length ||
                !int.TryParse(tokens[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                return null;
            metric = parsed;
        }
        return metric;
    }

    private static bool IsMetricOnly(string options)
    {
        var tokens = options.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length == 2 && tokens[0] == "metric";
    }
}
