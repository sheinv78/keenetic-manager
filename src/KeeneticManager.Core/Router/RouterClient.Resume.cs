using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    internal sealed record RouteContinuation(TunnelTransfer? Transfer, RouteChange[] Changes, RouteStep[][] Requests)
    {
        internal string[] Commands { get; } = [.. Requests.SelectMany(batch => batch).Select(step => step.Command),
            SaveCommand, .. (Transfer?.Protection switch
            {
                TransferProtection.Temporary => new[] { CommitTimer, DisableTimer },
                TransferProtection.Existing => [CommitTimer],
                _ => []
            })];
        internal int Remaining => Requests.Sum(batch => batch.Length);
    }

    // В SQLite остаются только отпечатки. Продолжение доступно, если по исходным настройкам
    // можно заново построить весь план, включая ещё не отправленные команды и границы запросов.
    internal (string[]? Rollback, RouteContinuation? Resume) ReviewRoutes(string saved, string running, string[] hashes)
    {
        var completed = InterruptedSteps(saved, running, hashes);
        if (completed == null) return (null, null);
        var rollback = completed.Select(step => step.Reverse().Command).ToArray();
        var plan = RebuildInterruptedPlan(saved, hashes, completed.Last());
        if (plan == null) return (rollback, null);

        var applied = completed.Select(RouteStepHash).ToHashSet();
        var requests = new List<RouteStep[]>();
        foreach (var batch in PlannedRequests(plan))
        {
            if (batch.Any(step => step is not (TransferStep { Reversible: true } or DnsTransferStep { Valid: true })))
                return (rollback, null);
            var remaining = batch.Where(step => !applied.Remove(RouteStepHash(step))).ToArray();
            if (remaining.Length == 0) continue;
            // Обрыв между снятием правила и его заменой может оставить неполную пару.
            if (plan.Transfer == null && remaining.Length != batch.Length)
                requests.AddRange(remaining.Select(step => new[] { step }));
            else requests.Add(remaining);
        }
        if (applied.Count != 0) return (rollback, null);
        return (rollback, new(plan.Transfer, plan.Changes.ToArray(), requests.ToArray()));
    }

    private RouteDraft? RebuildInterruptedPlan(string saved, string[] hashes, RouteStep first)
    {
        var plan = new RouteDraft(baseAddress, saved);
        bool Matches() => RouteStepHashes(plan).SequenceEqual(hashes);
        if (first is TransferStep { Adding: false })
        {
            // Пары удаления и добавления с прежним выходом и изменённым auto/reject.
            plan.BatchRoutes = hashes[0].StartsWith(RouteBatchPrefix, StringComparison.Ordinal);
            var steps = hashes.SelectMany(line => plan.BatchRoutes && line.StartsWith(RouteBatchPrefix, StringComparison.Ordinal)
                ? line[RouteBatchPrefix.Length..].Split(',') : [line]).ToArray();
            if (steps.Length % 2 != 0) return null;
            var byHash = new Dictionary<string, StaticRoute>();
            foreach (var route in plan.Report.Routes) byHash.TryAdd(StepHash(new(route, false)), route);
            for (int i = 0; i < steps.Length; i += 2)
            {
                if (!byHash.TryGetValue(steps[i], out var route) ||
                    plan.StageRouteExclusivity([route], route.Fields.Options != "auto reject").Count != 1) return null;
            }
            return Matches() ? plan : null;
        }

        // Не создаём временный маршрут и не повторяем ping без нового согласия.
        if (hashes[0].StartsWith(ProbePrefix, StringComparison.Ordinal) ||
            hashes[0].StartsWith(LegacyProbePrefix, StringComparison.Ordinal)) return null;
        string? source;
        string? target;
        if (first is TransferStep { Adding: true } added)
        {
            source = plan.Report.Routes.FirstOrDefault(r => r.Network == added.Route.Network)?.Fields.Exit;
            target = added.Route.Fields.Exit;
        }
        else if (first is DnsTransferStep { Adding: false } removed)
        {
            source = removed.Binding.Interface;
            target = null;
        }
        else return null;
        if (source == null) return null;
        int? size = 1;
        if (hashes[0].StartsWith(BatchPrefix, StringComparison.Ordinal))
        {
            var length = hashes[0].Count(c => c == ',') + 1;
            size = TunnelTransfer.BatchSizes.Contains(length) ? length : null;
        }
        foreach (var tunnel in plan.Tunnels.Where(t => t.Name != source && (target == null || t.Name == target)))
        {
            // Это только реконструкция. Перед записью заново проверяем доступность и путь пира.
            if (plan.StageTunnelTransfer(source, tunnel.Name, new(true, true), batchSize: size).Count == 0) continue;
            if (Matches()) return plan;
            plan.Undo(0);
        }
        return null;
    }

    private static IEnumerable<RouteStep[]> PlannedRequests(RouteDraft plan)
    {
        if (plan.Transfer is { } transfer)
        {
            foreach (var batch in TransferBatches(plan.Changes, transfer.BatchSize))
            {
                yield return batch.Add;
                yield return batch.Remove;
            }
            foreach (var dns in transfer.Dns)
            {
                yield return [dns.Remove];
                yield return [dns.Add];
            }
        }
        else if (plan.BatchRoutes)
        {
            foreach (var batch in plan.RouteBatches()) yield return batch;
        }
        else
        {
            foreach (var change in plan.Changes)
            {
                yield return [new TransferStep(change.Route, false)];
                yield return [new TransferStep(change.Result!, true)];
            }
        }
    }

    internal async Task<RouteDraft> ResumeRoutesAsync(string saved, string running, RouteContinuation plan,
        Action<string> beforeSave, Action<int>? verified, CancellationToken token, Action<string>? beforeCommand = null)
    {
        if (!await applyLock.WaitAsync(0, token)) throw Changed();
        try
        {
            var transfer = plan.Transfer;
            bool dns = transfer is { Dns.Count: > 0 };
            var original = new ConfigurationState(saved, dns);
            var expected = new ConfigurationState(running, dns);
            var guard = GuardFor(transfer?.Protection, original, beforeCommand);
            Task<string> VerifyState() => VerifyTransferSnapshotsAsync(original, expected.Matches, token);

            async Task CheckTarget()
            {
                if (transfer == null) return;
                var status = await ReadTunnelStatusAsync(transfer.Source, transfer.Target, token);
                if (status.Online != true || transfer.RequiresIndependentPath && !status.IndependentPath)
                    throw new RouterException(RouterError.TunnelUnavailable, "Cannot verify the destination tunnel.");
            }
            async Task CheckPaths()
            {
                if (transfer == null || plan.Changes.Length == 0) return;
                var active = await ReadActiveRoutesAsync(token);
                VerifyTransferPaths(plan.Changes.Where(c => !expected.Contains(c.Route)), active);
                var paths = active.ToLookup(r => r.Network);
                foreach (var change in plan.Changes.Where(c => expected.Contains(c.Route)))
                {
                    var exits = new HashSet<string>();
                    foreach (var path in paths[change.Route.Network])
                        if (!exits.Add(path.Exit) ||
                            path.Exit != transfer.Source && (path.Exit != transfer.Target || !expected.Contains(change.Result!)))
                            throw Changed();
                }
            }

            await CheckTarget();
            await CheckPaths();
            await VerifyState();
            if (guard != null) await guard.VerifyAccessAsync(expected.Matches, token);
            int done = 0;
            foreach (var batch in plan.Requests)
            {
                bool removeSource = transfer != null && batch[0] is TransferStep { Adding: false };
                if (removeSource || batch[0] is DnsTransferStep { Adding: false }) await CheckTarget();
                var next = expected.WithSteps(batch);
                if (guard != null) await guard.CheckAsync(token);
                await SendTransferBatchAsync(batch, null, token, verifySourceRemoval: removeSource);
                expected = next;
                await VerifyState();
                if (removeSource) await CheckPaths();
                done += batch.Length;
                verified?.Invoke(done);
            }
            await CheckTarget();
            await CheckPaths();
            var final = await VerifyState();
            if (guard != null)
            {
                await guard.VerifyAccessAsync(expected.Matches, token);
                await guard.CheckAsync(token);
            }
            token.ThrowIfCancellationRequested();
            beforeSave(final);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(timeout);
            var confirmed = await SaveAndVerifyAsync(original, expected.Matches, limit, guard, transfer: plan.Transfer != null);
            await CheckPaths();
            verified?.Invoke(plan.Commands.Length);
            return RouteDraft.FromRouter(baseAddress, confirmed.Saved, confirmed.Running);
        }
        catch (JsonException) { throw new RouterException(RouterError.InvalidResponse, "Invalid continuation response."); }
        catch (Exception ex) when (IsRouteFailure(ex) && ex is not RouterException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
        finally { applyLock.Release(); }
    }
}
