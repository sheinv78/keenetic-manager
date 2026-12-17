using System.Text;
using DiffPlex;
using DiffPlex.Model;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

internal sealed class ConfigurationChanges
{
    private readonly DiffResult diff;
    private readonly string original;
    private readonly string edited;

    internal ConfigurationChanges(string original, string edited)
    {
        this.original = original;
        this.edited = edited;
        static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
        diff = new Differ().CreateLineDiffs(Normalize(original), Normalize(edited), false, false);
    }

    internal string Preview()
    {
        var output = new StringBuilder();
        foreach (var block in diff.DiffBlocks)
        {
            output.AppendLine($"@@ -{block.DeleteStartA + 1},{block.DeleteCountA} +{block.InsertStartB + 1},{block.InsertCountB} @@");
            for (int i = 0; i < block.DeleteCountA; i++)
                output.Append("- ").AppendLine(diff.PiecesOld[block.DeleteStartA + i]);
            for (int i = 0; i < block.InsertCountB; i++)
                output.Append("+ ").AppendLine(diff.PiecesNew[block.InsertStartB + i]);
        }
        return output.ToString();
    }

    // Only rebuild operations already supported by RouteDraft. Never send text from the editor.
    internal RouteDraft? Plan(Uri address)
    {
        var plan = new RouteDraft(address, original);
        var before = plan.Report.Routes.ToDictionary(r => r.Line);
        var after = RouteReport.Read(new StringReader(edited)).Routes.ToDictionary(r => r.Line);
        var removed = new Dictionary<string, StaticRoute>();
        var added = new Dictionary<string, StaticRoute>();
        foreach (var block in diff.DiffBlocks)
        {
            if (!Collect(diff.PiecesOld, block.DeleteStartA, block.DeleteCountA, before, removed) ||
                !Collect(diff.PiecesNew, block.InsertStartB, block.InsertCountB, after, added)) return null;
        }
        foreach (var (network, route) in removed)
        {
            added.Remove(network, out var next);
            if (!plan.Stage([route], next?.Fields.Exit)) return null;
            if (next != null && next.Parameters != next.Fields.Exit + route.Parameters[route.Fields.Exit.Length..]) return null;
        }
        foreach (var route in added.Values)
            if (route.Parameters != route.Fields.Exit || !plan.StageAddition(route.Network, route.Fields.Exit)) return null;
        return plan.PlanCount > 0 ? plan : null;
    }

    private static bool Collect(IReadOnlyList<string> lines, int start, int count, Dictionary<int, StaticRoute> indexed,
        Dictionary<string, StaticRoute> result)
    {
        for (int i = start; i < start + count; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            if (!indexed.TryGetValue(i + 1, out var route) || route.Network == "0.0.0.0/0" ||
                !result.TryAdd(route.Network, route)) return false;
        }
        return true;
    }
}
