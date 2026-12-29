namespace KeeneticManager.Core.Router;

// Только безопасные названия команд, число записей и позиции первых расхождений.
internal sealed record SnapshotGroup(string Command, int SavedOnly, int RunningOnly,
    int? SavedLine, int? RunningLine, int? SavedTotal = null, int? RunningTotal = null,
    SnapshotRouteChanges? RouteChanges = null);

public sealed partial class RouterClient
{
    internal sealed partial class ConfigurationState
    {
        // Отчёт не участвует в разрешении записи. Сопоставляем строки внутри
        // секций с учётом повторов, чтобы одна вставка не сдвинула весь отчёт.
        internal IReadOnlyList<SnapshotGroup> DescribeGroups(ConfigurationState actual, RouteReport savedReport, RouteReport runningReport)
        {
            var groups = new Dictionary<string, SnapshotGroup>(StringComparer.Ordinal);
            var left = this;
            var right = actual;
            if (SeparateDnsBindings() is { } a && actual.SeparateDnsBindings() is { } b)
            {
                left = a;
                right = b;
            }
            if (left.bindings is { } savedBindings && right.bindings is { } liveBindings && !left.SameBindings(right))
            {
                const string label = "dns-proxy route object-group";
                int common = savedBindings.Count(pair => liveBindings.GetValueOrDefault(pair.Key) == pair.Value);
                groups[label] = new(label, savedBindings.Count - common, liveBindings.Count - common, null, null);
            }
            if (DescribeRoutes(actual, savedReport, runningReport) is { } changedRoutes)
                groups[changedRoutes.Command] = changedRoutes;

            var counts = new Dictionary<(string Section, string Command), int>();
            var before = ResolveInterfaces(left.other).ToArray();
            var after = ResolveInterfaces(right.other).ToArray();
            static IEnumerable<(string Section, string Command)> Entries(string[] lines)
            {
                var section = "";
                foreach (var line in lines)
                {
                    if (char.IsWhiteSpace(line[0])) yield return (section, line);
                    else
                    {
                        section = line;
                        yield return ("", line);
                    }
                }
            }
            foreach (var key in Entries(before)) counts[key] = counts.GetValueOrDefault(key) + 1;
            foreach (var key in Entries(after)) counts[key] = counts.GetValueOrDefault(key) - 1;

            void Collect(ConfigurationState view, ConfigurationState source, string[] lines, bool saved)
            {
                int index = 0, section = 0;
                foreach (var key in Entries(lines))
                {
                    var i = index++;
                    if (key.Section.Length == 0) section = i;
                    int balance = counts[key];
                    bool extra = saved ? balance > 0 : balance < 0;
                    if (!extra) continue;
                    counts[key] += saved ? -1 : 1;
                    var point = view.Location(i, source, section);
                    var label = point.Command;
                    var group = groups.GetValueOrDefault(label) ?? new SnapshotGroup(label, 0, 0, null, null);
                    groups[label] = saved
                        ? group with { SavedOnly = group.SavedOnly + 1, SavedLine = group.SavedLine ?? point.Line }
                        : group with { RunningOnly = group.RunningOnly + 1, RunningLine = group.RunningLine ?? point.Line };
                }
            }
            Collect(left, this, before, true);
            Collect(right, actual, after, false);
            if (groups.TryGetValue("known host", out var hosts))
            {
                static int HostCount(string[] lines) => lines.Count(line => line.StartsWith("known host ", StringComparison.Ordinal));
                groups[hosts.Command] = hosts with { SavedTotal = HostCount(before), RunningTotal = HostCount(after) };
            }
            return groups.Values.OrderBy(g => Math.Min(g.SavedLine ?? int.MaxValue, g.RunningLine ?? int.MaxValue)).ToArray();
        }
    }
}
