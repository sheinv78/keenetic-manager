using System.Text.RegularExpressions;

namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    internal string BuildTransferStartup(string startup)
    {
        if (InitialDifference != null)
            throw new RouterException(RouterError.StateMismatch, "The original settings have not been saved.");
        return RewriteTransferStartup(startup, SavedBaseline);
    }

    private string RewriteTransferStartup(string startup, string savedBaseline)
    {
        static RouterException Mismatch() => new(RouterError.StateMismatch, "Cannot verify the startup transfer.");

        if (Transfer is not { } transfer || PlanCount == 0 || string.IsNullOrEmpty(startup) ||
            startup.Any(c => c is '\0' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029'))
            throw Mismatch();

        var withDns = transfer.Dns.Count != 0;
        var expected = new RouterClient.ConfigurationState(Baseline, withDns);
        var saved = new RouterClient.ConfigurationState(startup, withDns);
        if (!expected.Matches(saved) || savedBaseline != Baseline &&
            !new RouterClient.ConfigurationState(savedBaseline, withDns).Matches(saved))
            throw Mismatch();

        // Чётные элементы содержат строки, нечётные — их исходные разделители.
        // Номера строк running-config и startup-config могут не совпадать.
        var parts = Regex.Split(startup, @"(\r\n?|\n)");
        var interfaces = parts.Where(line => line.StartsWith("interface ", StringComparison.Ordinal))
            .Select(line => line[10..].Trim()).ToLookup(name => name, StringComparer.OrdinalIgnoreCase);
        var aliases = parts.Select(line => line.TrimStart()).Where(line => line.StartsWith("rename ", StringComparison.Ordinal))
            .Select(line => line[7..].Trim().Trim('"'));
        if (interfaces[transfer.Source].Count() != 1 || interfaces[transfer.Target].Count() != 1 ||
            aliases.Any(name => name.Equals(transfer.Source, StringComparison.OrdinalIgnoreCase) ||
                                name.Equals(transfer.Target, StringComparison.OrdinalIgnoreCase)))
            throw Mismatch();

        void ChangeExit(int line, string parameters)
        {
            var text = parts[2 * line].AsSpan();
            var command = text.TrimEnd();
            if (!command.EndsWith(parameters, StringComparison.Ordinal)) throw Mismatch();
            int start = command.Length - parameters.Length;
            int length = parameters.AsSpan().IndexOfAny(' ', '\t');
            if (length < 0) length = parameters.Length;
            if (length == 0 || start == 0 || !char.IsWhiteSpace(text[start - 1])) throw Mismatch();
            parts[2 * line] = string.Concat(text[..start], transfer.Target, text[(start + length)..]);
        }

        var report = RouteReport.Read(new StringReader(startup));
        if (report.Skipped != 0) throw Mismatch();
        var pending = Changes.ToDictionary(change => change.Route.Network, StringComparer.Ordinal);
        foreach (var route in report.Routes)
        {
            if (!pending.Remove(route.Network, out var change)) continue;
            if (route.Fields.Exit != transfer.Source || route.Parameters != change.Route.Parameters ||
                change.Target != transfer.Target || change.Result is not { } result) throw Mismatch();
            ChangeExit(route.Line - 1, route.Parameters);
            expected.Remove(route);
            expected.Add(result.Network, result.Parameters);
        }
        if (pending.Count != 0) throw Mismatch();

        if (withDns)
        {
            // Таблица уже проверила контекст, вложенность и rename. Только у выделенных
            // привязок вместо команды в Remainder остаётся пустая строка с тем же номером.
            var table = new DnsRouteTable(startup, separateBindings: true);
            var remainder = table.Remainder.ReplaceLineEndings("\n").Split('\n');
            if (remainder.Length != (parts.Length + 1) / 2) throw Mismatch();
            var bindings = transfer.Dns.ToDictionary(item => item.Id, StringComparer.Ordinal);
            for (int i = 0; i < remainder.Length; i++)
            {
                if (remainder[i].Length != 0) continue;
                var command = parts[2 * i].Trim();
                if (command.StartsWith("dns-proxy ", StringComparison.Ordinal)) command = command[10..];
                if (command.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries) is not
                    ["route", "object-group", var id, var options] || !bindings.Remove(id, out var move)) continue;
                if (table.Find(id) is not { Unsupported: null, Route: { } route } || route != move.Before ||
                    route.Interface != transfer.Source || move.After != (route with { Interface = transfer.Target }))
                    throw Mismatch();
                ChangeExit(i, options);
                move.Remove.Apply(expected);
                move.Add.Apply(expected);
            }
            if (bindings.Count != 0) throw Mismatch();
        }

        var output = string.Concat(parts);
        if (!expected.Matches(output)) throw Mismatch();
        return output;
    }
}
