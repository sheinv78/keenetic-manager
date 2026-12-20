namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    internal sealed record TransferStep(StaticRoute Route, bool Adding)
    {
        internal bool Reversible => SupportsLiveCommand(Command) && SupportsLiveCommand(Reverse().Command);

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
        var transfer = draft.Transfer!;
        var temporary = transfer.TemporaryRoute;
        TransferStep? pending = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = deadline.Token;

        async Task VerifyConfiguration(CancellationTokenSource limit)
        {
            limit.CancelAfter(timeout);
            if (!original.Matches(await DownloadStartupAsync(limit.Token)) || !expected.Matches(await ReadRunningAsync(limit.Token)))
                throw Changed();
        }

        void Record(TransferStep step)
        {
            step.Apply(expected);
            // Удаление временного правила завершает пару. При откате создавать его заново нельзя.
            if (step.Route == temporary && !step.Adding) completed.Pop();
            else completed.Push(step);
        }

        async Task Send(TransferStep step)
        {
            deadline.CancelAfter(timeout);
            executing?.Invoke(step.Command);
            pending = step;
            await ExecuteAsync(step.Command, ct);
            Record(step);
            pending = null;
            await VerifyConfiguration(deadline);
        }

        var tunnel = draft.Tunnels.Single(item => item.Name == transfer.Target);
        async Task<bool> NeedsProbe()
        {
            deadline.CancelAfter(timeout);
            var status = await ReadTunnelStatusAsync(transfer.Source, transfer.Target, ct);
            if (status.Online == false || transfer.RequiresIndependentPath && !status.IndependentPath ||
                status.Online == null && transfer.ProbeHost == null)
                throw new RouterException(RouterError.TunnelUnavailable, "The router did not confirm the target tunnel.");
            return status.Online == null;
        }

        async Task CheckProbe()
        {
            deadline.CancelAfter(timeout);
            if (!await IsProbeRoutedThroughAsync(tunnel, transfer.ProbeHost!, ct) ||
                !await ProbeTunnelAsync(tunnel, transfer.ProbeHost!, ct))
                throw new RouterException(RouterError.TunnelUnavailable, "The target tunnel did not pass the probe.");
        }

        async Task CheckWithTemporaryRoute(StaticRoute route)
        {
            deadline.CancelAfter(timeout);
            if ((await ReadActiveRoutesAsync(ct)).Any(r => r.Network == route.Network)) throw Changed();
            await VerifyConfiguration(deadline);
            await Send(new(route, true));
            VerifyProbePath(await ReadActiveRoutesAsync(ct));
            deadline.CancelAfter(timeout);
            bool replied = await ProbeTunnelAsync(tunnel, transfer.ProbeHost!, ct);
            deadline.CancelAfter(timeout);
            VerifyProbePath(await ReadActiveRoutesAsync(ct));
            await VerifyConfiguration(deadline);
            await Send(new(route, false));
            if ((await ReadActiveRoutesAsync(ct)).Any(r => r.Network == route.Network) || !replied) throw Changed();

            void VerifyProbePath(IReadOnlyList<ActiveRoute> routes)
            {
                var matches = routes.Where(r => r.Network == route.Network).ToArray();
                if (matches.Length != 1 || matches[0].Exit != tunnel.Name) throw Changed();
            }
        }

        var previous = await ReadActiveRoutesAsync(token);
        var networks = changes.Select(change => change.Route.Network).ToHashSet();
        var initialPaths = previous.Where(path => networks.Contains(path.Network)).ToArray();
        if (initialPaths.Any(path => path.Exit != transfer.Source) ||
            initialPaths.GroupBy(path => path.Network).Any(group => group.Count() > 1)) throw Changed();
        bool probe;
        try
        {
            probe = await NeedsProbe();
            if (probe && temporary != null && previous.Any(r => r.Network == temporary.Network))
                throw new RouterException(RouterError.TunnelUnavailable, "The probe host already has a route.");
            if (probe && temporary == null) await CheckProbe();
        }
        catch (Exception ex) when (!token.IsCancellationRequested && (ex is OperationCanceledException ||
            ex is RouterException { Kind: RouterError.Timeout or RouterError.InvalidResponse or RouterError.UnsupportedProtocol }))
        {
            throw new RouterException(RouterError.TunnelUnavailable, "The target tunnel could not be verified.");
        }
        await VerifyConfiguration(deadline);
        try
        {
            if (probe && temporary != null) await CheckWithTemporaryRoute(temporary);
            foreach (var change in changes)
            {
                // До снятия старого правила оба выхода должны присутствовать в текущей конфигурации.
                await Send(new(change.Result!, true));
                await Send(new(change.Route, false));
                VerifyTransferPaths([change], await ReadActiveRoutesAsync(ct));
            }
            if (await NeedsProbe())
            {
                if (temporary != null) await CheckWithTemporaryRoute(temporary);
                else await CheckProbe();
            }
            deadline.CancelAfter(timeout);
            VerifyTransferPaths(changes, await ReadActiveRoutesAsync(ct));
            await VerifyConfiguration(deadline);
        }
        catch (Exception ex) when ((temporary != null || !token.IsCancellationRequested) && IsRouteFailure(ex))
        {
            // После потери ответа различаем только два известных состояния. Чужие изменения не отменяем.
            using var recovery = new CancellationTokenSource();
            recovery.CancelAfter(timeout);
            if (pending != null)
            {
                var running = await ReadRunningAsync(recovery.Token);
                if (!expected.Matches(running))
                {
                    Record(pending);
                    if (!expected.Matches(running)) throw Changed();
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
            if (temporary != null && restored.Any(r => r.Network == temporary.Network)) throw Changed();
            throw new RouterException(RouterError.TransferRestored, "Original tunnel routes were restored.");
        }
    }
}
