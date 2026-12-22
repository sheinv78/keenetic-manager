using System.Net.Http.Json;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

internal readonly record struct TransferProgress(int Verified, int Total, RouterError? Failure = null,
    int AwaitingRemoval = 0, string? FailedDnsList = null);

public sealed partial class RouterClient
{
    internal abstract record RouteStep(bool Adding)
    {
        internal abstract string Command { get; }
        internal abstract RouteStep Reverse();
        internal abstract void Apply(ConfigurationState state);
        internal abstract bool PresentIn(ConfigurationState state);
    }

    internal sealed record DnsTransferStep(string Id, DnsRouteBinding Binding, bool Adding) : RouteStep(Adding)
    {
        internal bool Valid => DnsRouteTable.ValidId(Id) && (!Binding.Reject || Binding.Auto) &&
            Binding.Interface.StartsWith("Wireguard", StringComparison.OrdinalIgnoreCase) &&
            Binding.Interface.Length > 9 && Binding.Interface[9..].All(char.IsAsciiDigit);
        internal override string Command => Binding.Command(Id, Adding);
        internal override DnsTransferStep Reverse() => new(Id, Binding, !Adding);
        internal override void Apply(ConfigurationState state) => state.ChangeBinding(this);
        internal override bool PresentIn(ConfigurationState state) => state.Bindings?.GetValueOrDefault(Id) == Binding;
    }

    internal sealed record TransferStep(StaticRoute Route, bool Adding, bool IsProbe = false) : RouteStep(Adding)
    {
        internal bool Reversible => SupportsLiveCommand(Command) && SupportsLiveCommand(Reverse().Command);

        internal override string Command => Adding ? $"ip route {Route.Network} {Route.Parameters}" :
            $"no ip route {Route.Network} {Route.Fields.Exit}";

        internal override void Apply(ConfigurationState state)
        {
            if (Adding) state.Add(Route.Network, Route.Parameters);
            else state.Remove(Route);
        }

        internal override TransferStep Reverse() => new(Route, !Adding, IsProbe);
        internal override bool PresentIn(ConfigurationState state) => state.Contains(Route);
    }

    // Один порядок для отправки и журнала. Удаления всегда идут отдельным запросом.
    private static IEnumerable<(RouteChange[] Routes, TransferStep[] Add, TransferStep[] Remove)> TransferBatches(
        IReadOnlyCollection<RouteChange> changes, int? size)
    {
        foreach (var routes in changes.Chunk(size ?? changes.Count))
            yield return (routes, routes.Select(c => new TransferStep(c.Result!, true)).ToArray(),
                routes.Select(c => new TransferStep(c.Route, false)).ToArray());
    }

    private async Task ExecuteRouteBatchAsync(IReadOnlyList<RouteStep> steps, Action<string>? executing, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (steps.Count == 1)
        {
            executing?.Invoke(steps[0].Command);
            await ExecuteAsync(steps[0].Command, token, binding: steps[0] as DnsTransferStep);
            return;
        }
        if (steps.Count == 0 ||
            steps.Any(step => step is not TransferStep { IsProbe: false, Reversible: true } || step.Adding != steps[0].Adding))
            throw new RouterException(RouterError.RouteCommandUnsupported, "Invalid route batch.");

        var commands = steps.Select(step => new { parse = step.Command }).ToArray();
        executing?.Invoke($"{commands[0].parse} … {commands[^1].parse}");
        // RCI возвращает массив в порядке запроса. Нельзя повторять POST при потере ответа.
        using var content = JsonContent.Create(commands);
        await content.LoadIntoBufferAsync(token);
        using var response = await client.PostAsync(new Uri(baseAddress, "/rci/"), content, token);
        EnsureSuccess(response);
        using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        if (result?.RootElement.ValueKind != JsonValueKind.Array || result.RootElement.GetArrayLength() != steps.Count)
            throw new RouterException(RouterError.CommandFailed, "Missing or incomplete route batch response.");
        foreach (var item in result.RootElement.EnumerateArray()) VerifyCommandResponse(item);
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
        Action<string>? executing, CancellationToken token, Action<TransferProgress>? progress)
    {
        var transfer = draft.Transfer!;
        var original = new ConfigurationState(draft.Baseline, transfer.Dns.Count > 0);
        var completed = new Stack<RouteStep>();
        var temporary = transfer.TemporaryRoute;
        RouteStep[]? pending = null;
        string? switchingList = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = deadline.Token;

        async Task VerifyConfiguration(CancellationTokenSource limit, ConfigurationState? after = null)
        {
            limit.CancelAfter(timeout);
            if (!original.Matches(await DownloadStartupAsync(limit.Token)) || !(after ?? expected).Matches(await ReadRunningAsync(limit.Token)))
                throw Changed();
        }

        void Record(RouteStep step)
        {
            step.Apply(expected);
            // Удаление временного правила завершает пару. При откате создавать его заново нельзя.
            if (step is TransferStep { IsProbe: true, Adding: false }) completed.Pop();
            else completed.Push(step);
        }

        async Task Send(RouteStep[] steps)
        {
            deadline.CancelAfter(timeout);
            pending = steps;
            await ExecuteRouteBatchAsync(steps, executing, ct);
            await VerifyConfiguration(deadline, expected.WithSteps(steps));
            foreach (var step in steps) Record(step);
            pending = null;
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
            await Send([new TransferStep(route, true, IsProbe: true)]);
            VerifyProbePath(await ReadActiveRoutesAsync(ct));
            deadline.CancelAfter(timeout);
            bool replied = await ProbeTunnelAsync(tunnel, transfer.ProbeHost!, ct);
            deadline.CancelAfter(timeout);
            VerifyProbePath(await ReadActiveRoutesAsync(ct));
            await VerifyConfiguration(deadline);
            await Send([new TransferStep(route, false, IsProbe: true)]);
            if ((await ReadActiveRoutesAsync(ct)).Any(r => r.Network == route.Network)) throw Changed();
            if (!replied) throw new RouterException(RouterError.TunnelUnavailable, "The target tunnel did not pass the probe.");

            void VerifyProbePath(IReadOnlyList<ActiveRoute> routes)
            {
                var matches = routes.Where(r => r.Network == route.Network).ToArray();
                if (matches.Length != 1 || matches[0].Exit != tunnel.Name) throw Changed();
            }
        }

        async Task RecheckTarget()
        {
            if (!await NeedsProbe()) return;
            if (temporary != null) await CheckWithTemporaryRoute(temporary);
            else
            {
                await CheckProbe();
                // За время ping конфигурацию мог изменить другой оператор.
                await VerifyConfiguration(deadline);
            }
        }

        var previous = changes.Length > 0 || temporary != null ? await ReadActiveRoutesAsync(token) : [];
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
            int verified = 0;
            int total = changes.Length + transfer.Dns.Count;
            foreach (var batch in TransferBatches(changes, transfer.BatchSize))
            {
                // До снятия старых правил сверяем оба выхода для каждой сети пакета.
                await Send(batch.Add);
                // Статус на старте уже мог устареть, особенно после большого пакета.
                await RecheckTarget();
                if (batch.Routes.Length > 1)
                    progress?.Invoke(new(verified, total, AwaitingRemoval: batch.Routes.Length));
                await Send(batch.Remove);
                deadline.CancelAfter(timeout);
                verified += batch.Routes.Length;
                VerifyTransferPaths(changes.Take(verified), await ReadActiveRoutesAsync(ct));
                progress?.Invoke(new(verified, total));
            }
            // Один глобальный выход на список. Не оставляем без маршрута сразу несколько
            // списков и не меняем состав object-group. Обе команды проверяются отдельно.
            foreach (var dns in transfer.Dns)
            {
                switchingList = dns.Name;
                await RecheckTarget();
                await Send([dns.Remove]);
                await Send([dns.Add]);
                switchingList = null;
                verified++;
                progress?.Invoke(new(verified, total));
            }
            await RecheckTarget();
            deadline.CancelAfter(timeout);
            if (changes.Length > 0) VerifyTransferPaths(changes, await ReadActiveRoutesAsync(ct));
            await VerifyConfiguration(deadline);
        }
        catch (Exception ex) when ((temporary != null || transfer.Dns.Count > 0 || !token.IsCancellationRequested) && IsRouteFailure(ex))
        {
            // RCI может выполнить лишь часть пакета, в том числе с пропусками.
            // Допускаем только отличия от последнего проверенного состояния в пределах этого запроса.
            if (pending != null)
            {
                using var recovery = new CancellationTokenSource(timeout);
                var running = new ConfigurationState(await ReadRunningAsync(recovery.Token), transfer.Dns.Count > 0);
                foreach (var step in pending)
                    if (step.PresentIn(running) == step.Adding) Record(step);
                if (!expected.Matches(running)) throw Changed();
            }
            var failure = ex switch
            {
                RouterException router => router.Kind,
                JsonException => RouterError.UnsupportedProtocol,
                _ => TransportError(ex).Kind
            };
            int total = completed.Count;
            void Restoring(int verified) => progress?.Invoke(new(verified, total, failure, FailedDnsList: switchingList));
            Restoring(0);
            // Как при возврате из журнала, потерянный ответ проверяем по обеим конфигурациям.
            // Большой запрос мог не пройти по размеру или времени. Возврат ограничен обычным размером.
            int restoreSize = Math.Min(transfer.BatchSize ?? TunnelTransfer.DefaultBatchSize, TunnelTransfer.DefaultBatchSize);
            await RestoreRoutesAsync(completed, false, original, expected, null, executing, Restoring, restoreSize);
            var restored = changes.Length > 0 || temporary != null ? await ReadActiveRoutesAsync() : [];
            VerifyPaths(initialPaths, restored.Where(path => networks.Contains(path.Network)).ToArray());
            if (temporary != null && restored.Any(r => r.Network == temporary.Network)) throw Changed();
            throw new RouterException(RouterError.TransferRestored, "Original tunnel routes were restored.");
        }
    }
}
