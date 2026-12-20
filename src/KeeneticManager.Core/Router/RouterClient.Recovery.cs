using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    internal sealed partial class ConfigurationState
    {
        // Различаем повторяющиеся строки. Порядок маршрутов и псевдонимы могут меняться при сохранении.
        internal string Fingerprint()
        {
            using var data = new MemoryStream();
            using var writer = new BinaryWriter(data, Encoding.UTF8, true);
            writer.Write(other.Count);
            foreach (var line in ResolveInterfaces(other)) writer.Write(line);
            foreach (var (route, count) in routes.OrderBy(pair => pair.Key.Network, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Parameters, StringComparer.Ordinal))
            {
                writer.Write(route.Network);
                writer.Write(route.Parameters);
                writer.Write(count);
            }
            return Convert.ToHexString(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
        }
    }

    private static string StepHash(TransferStep step) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{(step.Adding ? '+' : '-')}{step.Route.Network}\n{step.Route.Parameters}")));

    internal static IEnumerable<string> RouteStepHashes(RouteDraft draft)
    {
        // До первой правки DNS возможен обычный откат добавленных IPv4-маршрутов.
        // После изменения списка сверка всей конфигурации запретит частичный откат.
        if (draft.DnsRoutes?.Move is { ToDns: false } move)
        {
            foreach (var step in move.Steps) yield return StepHash(step);
            yield break;
        }
        var transfer = draft.IsTunnelTransfer;
        if (draft.Transfer?.TemporaryRoute is { } temporary) yield return "probe:" + StepHash(new(temporary, true));
        foreach (var change in draft.Merge == null ? draft.Changes.SelectMany(c => c.Steps()) : draft.MergeSteps)
        {
            if (!transfer && !change.IsAddition) yield return StepHash(new(change.Route, false));
            if (change.Result is { } added) yield return StepHash(new(added, true));
            if (transfer) yield return StepHash(new(change.Route, false));
        }
    }

    // Из журнала нельзя получить команды. Строим их заново по двум конфигурациям устройства.
    private static Stack<TransferStep>? InterruptedSteps(string saved, string running, string[] hashes)
    {
        if (hashes.Length == 0) return null;
        var before = RouteReport.Read(new StringReader(saved)).Routes;
        var after = RouteReport.Read(new StringReader(running)).Routes;
        static (string, string) Key(StaticRoute r) => (r.Network, r.Parameters);
        var removed = before.ExceptBy(after.Select(Key), Key).Select(route => new TransferStep(route, false));
        var added = after.ExceptBy(before.Select(Key), Key).Select(route => new TransferStep(route, true));
        var differences = removed.Concat(added).ToDictionary(StepHash);
        if (differences.Count == 0 || differences.Count > hashes.Length) return null;

        // Команда удаления указывает только сеть и выход. Проверяем, что они однозначно задают правило.
        static IEnumerable<(string, string)> Ambiguous(IEnumerable<StaticRoute> routes) =>
            routes.GroupBy(route => (route.Network, route.Fields.Exit)).Where(group => group.Count() > 1)
                .Select(group => group.Key);
        var ambiguous = Ambiguous(before).Concat(Ambiguous(after)).ToHashSet();
        var expected = new ConfigurationState(saved);
        var steps = new Stack<TransferStep>();
        var interfaces = new RouteDraft(null, saved).Interfaces.ToHashSet();
        // Во время любой из двух проб временное правило добавлено последним. Убираем его первым.
        var temporary = hashes[0].StartsWith("probe:", StringComparison.Ordinal) ? hashes[0][6..] : null;
        var regular = temporary == null ? hashes : hashes.Skip(1);
        bool probing = temporary != null && differences.ContainsKey(temporary);
        if (probing && differences.Count != 1 && differences.Count != hashes.Length) return null;
        var prefix = regular.Take(differences.Count - (probing ? 1 : 0));
        foreach (var hash in probing ? prefix.Append(temporary!) : prefix)
        {
            if (!differences.Remove(hash, out var step) || !SupportsLiveCommand(step.Reverse().Command) ||
                ambiguous.Contains((step.Route.Network, step.Route.Fields.Exit)) ||
                !interfaces.Contains(step.Route.Fields.Exit) ||
                step.Route.Network == "0.0.0.0/0" || step.Route.Fields.Options is not ("" or "auto" or "auto reject"))
                return null;
            step.Apply(expected);
            steps.Push(step);
        }
        return differences.Count == 0 && expected.Matches(running) ? steps : null;
    }

    internal static string[]? PreviewInterruptedRoutes(string saved, string running, string[] hashes) =>
        InterruptedSteps(saved, running, hashes)?.Select(step => step.Reverse().Command).ToArray();

    internal async Task<string> ReadCurrentConfigurationAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try { return await ReadRunningAsync(limit.Token); }
        catch (JsonException) { throw new RouterException(RouterError.UnsupportedProtocol, "Invalid configuration."); }
        catch (Exception ex) when (IsRouteFailure(ex) && ex is not RouterException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
    }

    internal async Task RestoreInterruptedRoutesAsync(string saved, string running, string[] hashes,
        IReadOnlyList<string> approved, CancellationToken token)
    {
        if (!await applyLock.WaitAsync(0, token)) throw Changed();
        try
        {
            var steps = InterruptedSteps(saved, running, hashes);
            if (steps == null || !approved.SequenceEqual(steps.Select(step => step.Reverse().Command))) throw Changed();
            token.ThrowIfCancellationRequested();
            // RestoreRoutesAsync повторно сверяет оба снимка до первой команды и после каждой обратной.
            await RestoreRoutesAsync(steps, false, new(saved), new(running), null, null);
        }
        catch (JsonException) { throw new RouterException(RouterError.UnsupportedProtocol, "Invalid configuration."); }
        catch (Exception ex) when (IsRouteFailure(ex) && ex is not RouterException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
        finally { applyLock.Release(); }
    }
}
