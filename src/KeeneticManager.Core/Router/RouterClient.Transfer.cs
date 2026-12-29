using System.Net.Http.Json;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

internal sealed record TransferCommandFailure(CommandFailure Response, int Count, bool Adding, string? Network);
internal readonly record struct TransferProgress(int Verified, int Total, RouterError? Failure = null,
    int AwaitingRemoval = 0, string? FailedDnsList = null, TransferCommandFailure? FailedCommand = null,
    ProtectionStep? Preparing = null, FailSafeIssue? TimerIssue = null,
    PlanRead? FailedRead = null, int? HttpStatus = null,
    (int Number, int Count, bool Adding, int Verified)? FailedBatch = null);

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

    private static bool IsExclusivityBatch(IReadOnlyList<RouteStep> steps)
    {
        if (steps.Count % 2 != 0) return false;
        for (int i = 0; i < steps.Count; i += 2)
        {
            if (steps[i] is not TransferStep { Adding: false } remove || steps[i + 1] is not TransferStep { Adding: true } add ||
                remove.Route.Network != add.Route.Network || remove.Route.Fields.Exit != add.Route.Fields.Exit ||
                remove.Route.Fields.Comment != add.Route.Fields.Comment ||
                (remove.Route.Fields.Options, add.Route.Fields.Options) is not
                    (("" or "auto", "auto reject") or ("auto reject", "auto"))) return false;
        }
        return true;
    }

    private async Task ExecuteRouteBatchAsync(IReadOnlyList<RouteStep> steps, Action<string>? executing, CancellationToken token,
        bool verifySourceRemoval = false)
    {
        token.ThrowIfCancellationRequested();
        if (steps.Count == 1)
        {
            executing?.Invoke(steps[0].Command);
            await ExecuteAsync(steps[0].Command, token, binding: steps[0] as DnsTransferStep, verifySourceRemoval: verifySourceRemoval);
            return;
        }
        if (steps.Count == 0 || steps.Any(step => step is not TransferStep { IsProbe: false, Reversible: true }) ||
            steps.Any(step => step.Adding != steps[0].Adding) && !IsExclusivityBatch(steps))
            throw new RouterException(RouterError.RouteCommandUnsupported, "Invalid route batch.");

        var commands = steps.Select(step => new { parse = step.Command }).ToArray();
        executing?.Invoke($"{commands[0].parse} … {commands[^1].parse}");
        // RCI возвращает массив в порядке запроса. Нельзя повторять POST при потере ответа.
        using var content = JsonContent.Create(commands);
        await content.LoadIntoBufferAsync(token);
        using var response = await client.PostAsync(new Uri(baseAddress, "/rci/"), content, token);
        EnsureSuccess(response);
        using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        if (result?.RootElement.ValueKind != JsonValueKind.Array)
            throw new RouterException(RouterError.CommandFailed, "Missing route batch response.")
            { CommandFailure = new(CommandIssue.BatchFormat) };
        int received = result.RootElement.GetArrayLength();
        if (received != steps.Count)
            throw new RouterException(RouterError.CommandFailed, "Unexpected route batch response count.")
            { CommandFailure = new(CommandIssue.BatchCount, Received: received) };
        int index = 0;
        foreach (var item in result.RootElement.EnumerateArray()) VerifyCommandResponse(item, index++, verifySourceRemoval);
    }

    private static void VerifyTransferPaths(IEnumerable<RouteChange> changes, IReadOnlyList<ActiveRoute> active)
    {
        var paths = active.ToLookup(path => path.Network);
        foreach (var change in changes)
        {
            var matching = paths[change.Route.Network];
            if (matching.Count() != 1 || matching.First().Exit != change.Target) throw Changed(read: PlanRead.Routes);
        }
    }

    // Удалённое чтение каждого снимка ограничено отдельно. Внешний токен отменяет
    // всю операцию, но не отнимает у следующего запроса время предыдущего.
    private async Task<string> VerifyTransferSnapshotsAsync(ConfigurationState original,
        Func<string, bool> matches, CancellationToken token, bool afterTransferSave = false)
    {
        var saved = await ReadForPlanAsync(PlanRead.Startup, RefreshStartupConfigurationAsync(token));
        // После save Keenetic может уже отдавать результат плана из startup,
        // хотя отсчёт ещё идёт. Любая третья конфигурация останавливает перенос.
        if (!original.Matches(saved) && !(afterTransferSave && matches(saved)))
            throw Changed(read: PlanRead.Startup);
        var current = await ReadForPlanAsync(PlanRead.Running, ReadCurrentConfigurationAsync(token));
        if (!matches(current)) throw Changed(read: PlanRead.Running);
        return current;
    }

    private async Task<bool> TransferNeedsProbeAsync(TunnelTransfer transfer, CancellationToken token)
    {
        var status = await ReadForPlanAsync(PlanRead.Interfaces, ReadTunnelStatusAsync(transfer.Source, transfer.Target, token));
        if (status.Online == false || transfer.RequiresIndependentPath && !status.IndependentPath ||
            status.Online == null && transfer.ProbeHost == null)
            throw new RouterException(RouterError.TunnelUnavailable, "The router did not confirm the target tunnel.");
        return status.Online == null;
    }

    private async Task<(HashSet<string> Networks, ActiveRoute[] Paths, bool Probe)> ReadTransferInputsAsync(
        TunnelTransfer transfer, IReadOnlyCollection<RouteChange> changes, CancellationToken token)
    {
        var previous = changes.Count > 0 || transfer.TemporaryRoute != null
            ? await ReadForPlanAsync(PlanRead.Routes, ReadActiveRoutesAsync(token)) : [];
        var networks = changes.Select(change => change.Route.Network).ToHashSet();
        var paths = previous.Where(path => networks.Contains(path.Network)).ToArray();
        if (paths.Any(path => path.Exit != transfer.Source) ||
            paths.GroupBy(path => path.Network).Any(group => group.Count() > 1)) throw Changed();
        var probe = await TransferNeedsProbeAsync(transfer, token);
        if (probe && transfer.TemporaryRoute is { } temporary && previous.Any(r => r.Network == temporary.Network))
            throw new RouterException(RouterError.TunnelUnavailable, "The probe host already has a route.");
        return (networks, paths, probe);
    }

    private async Task SendTransferBatchAsync(RouteStep[] steps, Action<string>? executing, CancellationToken token,
        bool verifySourceRemoval)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        request.CancelAfter(timeout);
        await ExecuteRouteBatchAsync(steps, executing, request.Token, verifySourceRemoval);
    }

    private async Task TransferTunnelAsync(RouteDraft draft, RouteChange[] changes, ConfigurationState expected,
        Action<string>? executing, CancellationToken token, Action<TransferProgress>? progress, TransferGuard? guard)
    {
        var transfer = draft.Transfer!;
        var original = new ConfigurationState(draft.Baseline, transfer.Dns.Count > 0);
        var completed = new Stack<RouteStep>();
        var temporary = transfer.TemporaryRoute;
        RouteStep[]? pending = null;
        string? switchingList = null;
        int verifiedRoutes = 0;

        Task VerifyConfiguration(ConfigurationState? after = null) =>
            VerifyTransferSnapshotsAsync(original, (after ?? expected).Matches, token);

        void Record(RouteStep step)
        {
            step.Apply(expected);
            // Удаление временного правила завершает пару. При откате создавать его заново нельзя.
            if (step is TransferStep { IsProbe: true, Adding: false }) completed.Pop();
            else completed.Push(step);
        }

        async Task Send(RouteStep[] steps)
        {
            if (guard != null) await guard.CheckAsync(token);
            pending = steps;
            await SendTransferBatchAsync(steps, executing, token,
                verifySourceRemoval: steps[0] is TransferStep { Adding: false, IsProbe: false });
            await VerifyConfiguration(expected.WithSteps(steps));
            foreach (var step in steps) Record(step);
            pending = null;
        }

        var tunnel = draft.Tunnels.Single(item => item.Name == transfer.Target);
        async Task CheckProbe()
        {
            if (!await IsProbeRoutedThroughAsync(tunnel, transfer.ProbeHost!, token) ||
                !await ProbeTunnelAsync(tunnel, transfer.ProbeHost!, token))
                throw new RouterException(RouterError.TunnelUnavailable, "The target tunnel did not pass the probe.");
        }

        async Task CheckWithTemporaryRoute(StaticRoute route)
        {
            if ((await ReadActiveRoutesAsync(token)).Any(r => r.Network == route.Network)) throw Changed();
            await VerifyConfiguration();
            await Send([new TransferStep(route, true, IsProbe: true)]);
            VerifyProbePath(await ReadActiveRoutesAsync(token));
            bool replied = await ProbeTunnelAsync(tunnel, transfer.ProbeHost!, token);
            VerifyProbePath(await ReadActiveRoutesAsync(token));
            await VerifyConfiguration();
            await Send([new TransferStep(route, false, IsProbe: true)]);
            if ((await ReadActiveRoutesAsync(token)).Any(r => r.Network == route.Network)) throw Changed();
            if (!replied) throw new RouterException(RouterError.TunnelUnavailable, "The target tunnel did not pass the probe.");

            void VerifyProbePath(IReadOnlyList<ActiveRoute> routes)
            {
                var matches = routes.Where(r => r.Network == route.Network).ToArray();
                if (matches.Length != 1 || matches[0].Exit != tunnel.Name) throw Changed();
            }
        }

        async Task RecheckTarget()
        {
            if (!await TransferNeedsProbeAsync(transfer, token)) return;
            if (temporary != null) await CheckWithTemporaryRoute(temporary);
            else
            {
                await CheckProbe();
                // За время ping конфигурацию мог изменить другой оператор.
                await VerifyConfiguration();
            }
        }

        HashSet<string> networks;
        ActiveRoute[] initialPaths;
        bool probe;
        try
        {
            (networks, initialPaths, probe) = await ReadTransferInputsAsync(transfer, changes, token);
            if (probe && temporary == null) await CheckProbe();
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not RouterException { ReadStep: PlanRead.Routes } &&
            !(RemoteManagement && ex is RouterException { ReadStep: PlanRead.Interfaces }) && (ex is OperationCanceledException ||
            ex is RouterException { Kind: RouterError.Timeout or RouterError.InvalidResponse or RouterError.UnsupportedProtocol }))
        {
            throw new RouterException(RouterError.TunnelUnavailable, "The target tunnel could not be verified.");
        }
        // Guard начинает с той же сверки через новое HTTPS-соединение и повторяет
        // её в основном сеансе перед save. Не читаем ещё одну пару подряд.
        if (guard == null) await VerifyConfiguration();
        try
        {
            if (guard != null)
            {
                await guard.StartAsync(token);
                await RecheckTarget();
            }
            else if (probe && temporary != null) await CheckWithTemporaryRoute(temporary);
            int total = changes.Length + transfer.Dns.Count;
            foreach (var batch in TransferBatches(changes, transfer.BatchSize))
            {
                // До снятия старых правил сверяем оба выхода для каждой сети пакета.
                await Send(batch.Add);
                // Статус на старте уже мог устареть, особенно после большого пакета.
                await RecheckTarget();
                if (batch.Routes.Length > 1)
                    progress?.Invoke(new(verifiedRoutes, total, AwaitingRemoval: batch.Routes.Length));
                await Send(batch.Remove);
                var through = verifiedRoutes + batch.Routes.Length;
                VerifyTransferPaths(changes.Take(through), await ReadForPlanAsync(PlanRead.Routes, ReadActiveRoutesAsync(token)));
                verifiedRoutes = through;
                progress?.Invoke(new(verifiedRoutes, total));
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
                verifiedRoutes++;
                progress?.Invoke(new(verifiedRoutes, total));
            }
            await RecheckTarget();
            if (changes.Length > 0) VerifyTransferPaths(changes, await ReadForPlanAsync(PlanRead.Routes, ReadActiveRoutesAsync(token)));
            await VerifyConfiguration();
            if (guard != null) await guard.VerifyAccessAsync(expected.Matches, token);
        }
        catch (Exception ex) when (guard is not { Started: false } &&
            (temporary != null || transfer.Dns.Count > 0 || !token.IsCancellationRequested) && IsRouteFailure(ex))
        {
            var failure = ex switch
            {
                RouterException router => router.Kind,
                JsonException => RouterError.UnsupportedProtocol,
                _ => TransportError(ex).Kind
            };
            TransferCommandFailure? failedCommand = null;
            if (ex is RouterException { CommandFailure: { } response } && pending is { Length: > 0 })
            {
                var network = response.Index is int i && pending[i] is TransferStep step ? step.Route.Network : null;
                failedCommand = new(response, pending.Length, pending[0].Adding, network);
            }
            (int, int, bool, int)? failedBatch = null;
            if (transfer.Batched && pending is [TransferStep { IsProbe: false } first, ..])
            {
                var size = transfer.BatchSize ?? changes.Length;
                failedBatch = (verifiedRoutes / size + 1, (changes.Length + size - 1) / size, first.Adding, verifiedRoutes);
            }
            var error = ex as RouterException;
            int total;
            void Restoring(int verified) => progress?.Invoke(new(verified, total, failure,
                FailedDnsList: switchingList, FailedCommand: failedCommand, Preparing: guard?.Preparing,
                TimerIssue: error?.FailSafeIssue, FailedRead: error?.ReadStep, HttpStatus: error?.HttpStatus,
                FailedBatch: failedBatch));
            try
            {
                // RCI может выполнить лишь часть пакета, в том числе с пропусками.
                // Допускаем только отличия от последнего проверенного состояния в пределах этого запроса.
                if (pending != null)
                {
                    var current = await ReadForPlanAsync(PlanRead.Running, ReadCurrentConfigurationAsync(CancellationToken.None));
                    var running = new ConfigurationState(current, transfer.Dns.Count > 0);
                    foreach (var step in pending)
                        if (step.PresentIn(running) == step.Adding) Record(step);
                    if (!expected.Matches(running)) throw Changed(read: PlanRead.Running);
                }
            }
            finally
            {
                // Сохраняем первичную причину и при сбое самой сверки. Ошибка сверки прерывает возврат.
                total = completed.Count;
                Restoring(0);
            }
            // Как при возврате из журнала, потерянный ответ проверяем по обеим конфигурациям.
            // Большой запрос мог не пройти по размеру или времени. Возврат ограничен обычным размером.
            int restoreSize = Math.Min(transfer.BatchSize ?? TunnelTransfer.DefaultBatchSize, TunnelTransfer.DefaultBatchSize);
            await RestoreRoutesAsync(completed, false, original, expected, null, executing, Restoring, restoreSize, guard);
            var restored = changes.Length > 0 || temporary != null ? await ReadActiveRoutesAsync() : [];
            VerifyPaths(initialPaths, restored.Where(path => networks.Contains(path.Network)).ToArray());
            if (temporary != null && restored.Any(r => r.Network == temporary.Network)) throw Changed();
            if (guard != null) await guard.RestoredAsync();
            throw new RouterException(RouterError.TransferRestored, "Original tunnel routes were restored.");
        }
    }
}
