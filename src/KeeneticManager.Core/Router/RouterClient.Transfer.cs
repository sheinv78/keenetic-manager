using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    private sealed record TransferStep(StaticRoute Route, bool Adding)
    {
        public string Command => Adding ? $"ip route {Route.Network} {Route.Parameters}" :
            $"no ip route {Route.Network} {Route.Fields.Exit}";

        public void Apply(ConfigurationState state)
        {
            if (Adding) state.Add(Route.Network, Route.Parameters);
            else state.Remove(Route);
        }

        public TransferStep Reverse() => new(Route, !Adding);
    }

    private static void VerifyTransferPaths(IEnumerable<RouteChange> changes, IReadOnlyList<ActiveRoute> active)
    {
        var paths = active.ToLookup(path => path.Network);
        foreach (var change in changes)
        {
            var matching = paths[change.Route.Network];
            if (matching.Count() != 1 || matching.First().Exit != change.Target) throw Changed();
        }
    }

    private async Task TransferTunnelAsync(RouteDraft draft, RouteChange[] changes, ConfigurationState expected,
        Action<string>? executing, CancellationToken token)
    {
        var original = new ConfigurationState(draft.Baseline);
        var completed = new Stack<TransferStep>();
        TransferStep? pending = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = deadline.Token;

        async Task VerifyConfiguration(CancellationTokenSource limit)
        {
            limit.CancelAfter(timeout);
            if (!original.Matches(await DownloadStartupAsync(limit.Token)) || !expected.Matches(await ReadRunningAsync(limit.Token)))
                throw Changed();
        }

        async Task Send(TransferStep step)
        {
            deadline.CancelAfter(timeout);
            executing?.Invoke(step.Command);
            pending = step;
            await ExecuteAsync(step.Command, ct);
            step.Apply(expected);
            completed.Push(step);
            pending = null;
            await VerifyConfiguration(deadline);
        }

        var first = changes[0];
        var tunnel = draft.Tunnels.Single(item => item.Name == first.Target);
        var previous = await ReadActiveRoutesAsync(token);
        var networks = changes.Select(change => change.Route.Network).ToHashSet();
        var initialPaths = previous.Where(path => networks.Contains(path.Network)).ToArray();
        if (initialPaths.Any(path => path.Exit != first.Route.Fields.Exit) ||
            initialPaths.GroupBy(path => path.Network).Any(group => group.Count() > 1)) throw Changed();
        await VerifyConfiguration(deadline);
        try
        {
            foreach (var change in changes)
            {
                // До снятия старого правила оба выхода должны присутствовать в текущей конфигурации.
                await Send(new(change.Result!, true));
                await Send(new(change.Route, false));
                VerifyTransferPaths([change], await ReadActiveRoutesAsync(ct));
            }
            deadline.CancelAfter(timeout);
            if (!await IsProbeRoutedThroughAsync(tunnel, first.ProbeHost!, ct) ||
                !await ProbeTunnelAsync(tunnel, first.ProbeHost!, ct)) throw Changed();
            deadline.CancelAfter(timeout);
            VerifyTransferPaths(changes, await ReadActiveRoutesAsync(ct));
            await VerifyConfiguration(deadline);
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is RouterException or HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // После потери ответа различаем только два известных состояния. Чужие изменения не отменяем.
            using var recovery = CancellationTokenSource.CreateLinkedTokenSource(token);
            recovery.CancelAfter(timeout);
            if (pending != null)
            {
                var running = await ReadRunningAsync(recovery.Token);
                if (!expected.Matches(running))
                {
                    pending.Apply(expected);
                    if (!expected.Matches(running)) throw Changed();
                    completed.Push(pending);
                }
            }
            await VerifyConfiguration(recovery);
            while (completed.TryPop(out var step))
            {
                var reverse = step.Reverse();
                recovery.CancelAfter(timeout);
                executing?.Invoke(reverse.Command);
                await ExecuteAsync(reverse.Command, recovery.Token);
                reverse.Apply(expected);
                await VerifyConfiguration(recovery);
            }
            var restored = await ReadActiveRoutesAsync(recovery.Token);
            VerifyPaths(initialPaths, restored.Where(path => networks.Contains(path.Network)).ToArray());
            throw new RouterException(RouterError.TransferRestored, "Original tunnel routes were restored.");
        }
    }
}
