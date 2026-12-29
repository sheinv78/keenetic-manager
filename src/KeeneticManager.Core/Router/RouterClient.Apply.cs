using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    private readonly SemaphoreSlim applyLock = new(1, 1);

    public Task<string> ApplyRoutesAsync(RouteDraft draft, Action<string>? executing, CancellationToken token) =>
        ApplyRoutesAsync(draft, executing, token, null);

    internal async Task<string> ApplyRoutesAsync(RouteDraft draft, Action<string>? executing, CancellationToken token,
        Action<string>? beforeSave, Action<TransferProgress>? transferProgress = null, Action<string>? readback = null,
        Action<TunnelStage>? tunnelProgress = null)
    {
        if (draft.Address != baseAddress || draft.PlanCount == 0 || draft.Transfer?.ReplaceStartup == true ||
            !await applyLock.WaitAsync(0, token))
            throw new RouterException(RouterError.InvalidResponse, "The plan cannot be applied to this session.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var dnsPlan = draft.DnsPlan;
            var resolver = dnsPlan?.Resolver;
            var zone = draft.Zone;
            var dnsRoutes = draft.DnsRoutes;
            var rebuild = draft.Rebuild;
            var cleanup = draft.Cleanup;
            var merge = draft.Merge;
            List<ActiveRoute>? expectedPaths = null;
            var changes = merge == null ? draft.Changes.SelectMany(change => change.Steps()).ToArray() : RouteDraft.BuildMergeSteps(merge);
            var transfer = draft.IsTunnelTransfer;
            var batches = draft.RouteBatches().ToArray();
            var undo = !transfer && merge == null && cleanup == null &&
                (batches.Length > 0 || rebuild != null || changes.Any(change => change.SplitAdditions.Count > 0 ||
                    !change.IsAddition && change.Target != null))
                ? new Stack<RouteStep>() : null;

            // При удалении комментарий отсутствует в команде, но понадобится для восстановления.
            bool CanSend(TransferStep step) => SupportsLiveCommand(step.Command) &&
                (!transfer && undo == null || SupportsLiveCommand(step.Reverse().Command));

            if (draft.Transfer?.TemporaryRoute is { } temporary && (!CanSend(new(temporary, true)) ||
                !CanSend(new(temporary, false)) || changes.Any(c => c.Target != temporary.Fields.Exit ||
                    $"{draft.Transfer.ProbeHost}/32" != temporary.Network || c.Route.Network == temporary.Network)))
                throw new RouterException(RouterError.RouteCommandUnsupported, "Invalid temporary probe route.");
            if (draft.Transfer is { } migration && migration.Dns.Any(change =>
                !change.Remove.Valid || !change.Add.Valid || change.Before.Interface != migration.Source ||
                change.After != (change.Before with { Interface = migration.Target })))
                throw new RouterException(RouterError.RouteCommandUnsupported, "Invalid DNS route transfer.");

            foreach (var change in changes)
            {
                if (!change.IsAddition && !CanSend(new(change.Route, false)) ||
                    change.Result is { } result && !CanSend(new(result, true)))
                    throw new RouterException(RouterError.RouteCommandUnsupported, "Unsupported route command or rollback.");
            }

            // Через KeenDNS передача каждого из двух снимков может занимать большую
            // часть тайм-аута. В VerifySnapshotAsync оба чтения уже ограничены отдельно.
            var remoteTunnel = RemoteManagement &&
                (draft.TunnelState != null || draft.Import != null || draft.DiscardImport != null ||
                 draft.Protection is TransferProtection.Temporary or TransferProtection.Existing);
            if (!remoteTunnel) deadline.CancelAfter(timeout);
            var expected = new ConfigurationState(draft.Baseline, draft.Transfer is { Dns.Count: > 0 });
            var initialRunning = await VerifySnapshotAsync(draft, expected, deadline.Token);
            if (remoteTunnel) deadline.CancelAfter(timeout);
            var original = new ConfigurationState(draft.Baseline, draft.Transfer is { Dns.Count: > 0 });
            var guard = GuardFor(draft.Protection, original, executing);
            if (draft.DiscardImport is { } cancel)
            {
                deadline.Token.ThrowIfCancellationRequested();
                executing?.Invoke(cancel.RemoveCommand);
                await ExecuteAsync(cancel.RemoveCommand, deadline.Token);
                // Отмена возвращает исходное состояние. Сохранять конфигурацию при этом нельзя.
                deadline.CancelAfter(timeout);
                var restored = await DownloadStartupAsync(deadline.Token);
                if (!expected.Matches(restored)) throw Changed();
                if (remoteTunnel) deadline.CancelAfter(RunningTimeout);
                var current = await ReadRunningAsync(deadline.Token);
                if (!expected.Matches(current)) throw Changed();
                readback?.Invoke(current);
                return restored;
            }

            if (changes.LastOrDefault() is { ExcludedHost: not null } exclusion &&
                !RouteDraft.IsIsolatedHostRule(exclusion.Route, await ReadActiveRoutesAsync(deadline.Token)))
                throw Changed();

            if (merge != null)
            {
                var active = await ReadActiveRoutesAsync(deadline.Token);
                expectedPaths = PathsWithin(merge, active).ToList();
                var report = AdjacentRouteReport.Read(new StringReader(draft.Baseline), active);
                if (!report.Rows.Any(row => row.Reason == MergeReason.MergeCandidate && row.Network == merge.Network &&
                    row.Gateway == merge.Gateway && row.Metric == merge.Metric && row.Sources.SequenceEqual(merge.Sources)))
                    throw Changed();
            }

            if (rebuild != null)
            {
                var current = await ReadActiveRoutesAsync(deadline.Token);
                VerifyPaths(rebuild.Active, current);
                expectedPaths = current.ToList();
            }

            if (cleanup != null)
            {
                var active = await ReadActiveRoutesAsync(deadline.Token);
                VerifyPaths(cleanup.Active, active);
                var preview = RouteCleanup.Simulate(draft.Baseline, changes.Select(change => change.Route.Line).ToArray(), active, true);
                if (preview == null || !preview.Items.SequenceEqual(cleanup.Items)) throw Changed();
                expectedPaths = active.ToList();
            }

            if (draft.TunnelState is { } toggle)
            {
                expected = toggle.Expected(draft.Baseline);
                deadline.CancelAfter(timeout);
                executing?.Invoke(toggle.Command);
                await ExecuteAsync(toggle.Command, deadline.Token);
            }

            if (draft.Rename is { } rename)
            {
                expected = rename.Expected(draft.Baseline);
                deadline.CancelAfter(timeout);
                executing?.Invoke(rename.Command);
                await ExecuteAsync(rename.Command, deadline.Token);
            }

            if (draft.Removal is { } removal)
            {
                // Действующая конфигурация может ссылаться на тот же интерфейс через псевдоним.
                var name = removal.Tunnel.Name;
                if (TunnelRemoval.Inspect(initialRunning, name, out var current).Issue != null ||
                    current?.Tunnel.Enabled != removal.Tunnel.Enabled) throw Changed();
                if (guard != null)
                {
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    tunnelProgress?.Invoke(TunnelStage.CheckAccess);
                    await guard.StartAsync(deadline.Token, tunnelProgress);
                    await guard.CheckAsync(deadline.Token);
                }
                if (removal.Disable is { } disable)
                {
                    deadline.CancelAfter(timeout);
                    deadline.Token.ThrowIfCancellationRequested();
                    tunnelProgress?.Invoke(TunnelStage.Disable);
                    executing?.Invoke(disable.Command);
                    await ExecuteAsync(disable.Command, deadline.Token);
                    tunnelProgress?.Invoke(TunnelStage.CheckDisabled);
                    // Сначала убеждаемся, что изменилось только состояние выбранного интерфейса.
                    // Сохранять промежуточную конфигурацию с отключённым туннелем не нужно.
                    if (guard != null) deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (!expected.Matches(await RefreshStartupConfigurationAsync(deadline.Token))) throw Changed();
                    var disabled = await ReadCurrentConfigurationAsync(deadline.Token);
                    if (!disable.Expected(draft.Baseline).Matches(disabled) ||
                        TunnelRemoval.Inspect(disabled, name, out var checkedRemoval).Issue != null ||
                        checkedRemoval?.Tunnel.Enabled != false) throw Changed();
                    if (guard != null) await guard.VerifyAccessAsync(disable.Expected(draft.Baseline).Matches, deadline.Token);
                }
                deadline.CancelAfter(timeout);
                deadline.Token.ThrowIfCancellationRequested();
                tunnelProgress?.Invoke(TunnelStage.Remove);
                executing?.Invoke(removal.Command);
                try { await ExecuteAsync(removal.Command, deadline.Token); }
                catch (RouterException ex) when (ex.Kind == RouterError.CommandFailed && removal.Disable != null)
                {
                    tunnelProgress?.Invoke(TunnelStage.Restore);
                    await RestoreDisabledTunnelAsync(removal.Disable, draft.Baseline, expected, executing, token, guard);
                    throw;
                }
                tunnelProgress?.Invoke(TunnelStage.CheckRemoval);
                expected = removal.Expected;
                if (guard != null)
                {
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    await guard.VerifyAccessAsync(expected.Matches, deadline.Token);
                }
            }

            var defaults = new WireGuardImport.CreationDefaults();
            ConfigurationState? verifiedOutside = null;
            string? importMismatch = null;
            SnapshotDifference? importDifference = null;

            bool MatchesImport(WireGuardImport profile, string configuration,
                WireGuardImport.CreationDefaults? initial = null, bool beforeEnable = false)
            {
                importDifference = null;
                var rest = profile.VerifyAndRemoveInterface(configuration, out importMismatch, initial,
                    beforeEnable, defaults.IgnoresDns);
                if (rest == null) return false;
                // После первой проверки настроенного туннеля фиксируем также запреты в политиках.
                // При включении и сохранении они уже не должны исчезать, добавляться или перемещаться.
                var outside = verifiedOutside ?? expected;
                var newGlobal = initial == null && verifiedOutside == null ? profile.Name : null;
                if (!outside.MatchesImportRemainder(rest, newGlobal, out var actual, out _))
                {
                    importDifference = outside.DescribeDifference(actual);
                    return false;
                }
                if (initial == null) verifiedOutside ??= actual;
                return true;
            }

            RouterException VerificationFailed() => Changed(importMismatch, difference: importDifference);

            if (draft.Import is { SaveOnly: false } import)
            {
                if (import.Asc != null)
                    await CheckAscVersionAsync(import.Asc.Extended, deadline.Token);
                foreach (var step in import.SetupSteps())
                {
                    if (step.Purpose == "WgIgnoreDns" && defaults.IgnoresDns) continue;
                    deadline.CancelAfter(timeout);
                    if (step.Purpose == "WgUp")
                    {
                        // Роутер может подтвердить команду и проигнорировать часть настроек.
                        var configured = await ReadRunningAsync(deadline.Token);
                        if (!MatchesImport(import, configured, beforeEnable: true)) throw VerificationFailed();
                    }
                    executing?.Invoke(step.Preview.Replace(import.PeerKey, "•••", StringComparison.Ordinal));
                    await ExecuteAsync(step.Command, deadline.Token);
                    if (step.Purpose == "WgCreate")
                    {
                        var created = await ReadRunningAsync(deadline.Token);
                        if (!MatchesImport(import, created, defaults)) throw VerificationFailed();
                    }
                }
            }

            if (dnsPlan != null)
            {
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                deadline.Token.ThrowIfCancellationRequested();
                await InstallResolverAsync(dnsPlan, draft.PreviousResolvers, expected, executing, token);
            }
            if (zone != null)
            {
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                deadline.Token.ThrowIfCancellationRequested();
                await InstallZoneAsync(draft, zone, expected, executing, token);
            }
            if (transfer)
            {
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                deadline.Token.ThrowIfCancellationRequested();
                await TransferTunnelAsync(draft, changes, expected, executing, token, transferProgress, guard);
            }
            bool MatchesResult(string config) => dnsPlan != null ? dnsPlan.Matches(config, dnsPlan.Steps.Count, expected) :
                dnsRoutes != null ? dnsRoutes.Matches(config, dnsRoutes.After) :
                zone != null ? ZoneState(zone, config, expected) == 2 :
                draft.Rename is { } edit ? edit.Matches(config, expected) :
                draft.Import is { } wg ? MatchesImport(wg, config) : expected.Matches(config);

            bool pending = false;
            TransferStep[]? pendingBatch = null;

            async Task VerifyRebuild(IEnumerable<StaticRoute> additions)
            {
                var active = await ReadActiveRoutesAsync(deadline.Token);
                var paths = active.ToLookup(path => path.Network);
                foreach (var route in additions)
                {
                    var matching = paths[route.Network].ToArray();
                    if (matching.Length != 1 || matching[0].Exit != route.Fields.Exit || matching[0].Metric == null ||
                        rebuild!.ExpectedPaths.TryGetValue(route.Network, out var prior) && prior != matching[0])
                        throw Changed();
                    expectedPaths!.Add(matching[0]);
                }
                VerifyPaths(expectedPaths!, active);
            }

            async Task SendRoute(TransferStep step)
            {
                executing?.Invoke(step.Command);
                deadline.Token.ThrowIfCancellationRequested();
                // При потере ответа сверим состояние до и после последней команды.
                step.Apply(expected);
                undo?.Push(step);
                pending = true;
                await ExecuteAsync(step.Command, deadline.Token);
            }

            int dnsSent = 0;
            try
            {
                foreach (var batch in batches)
                {
                    deadline.CancelAfter(timeout);
                    pendingBatch = batch;
                    await ExecuteRouteBatchAsync(batch, executing, deadline.Token);
                    deadline.CancelAfter(timeout);
                    if (!original.Matches(await DownloadStartupAsync(deadline.Token)) ||
                        !expected.WithSteps(batch).Matches(await ReadRunningAsync(deadline.Token))) throw Changed();
                    foreach (var step in batch)
                    {
                        step.Apply(expected);
                        undo!.Push(step);
                        if (!step.Adding) expectedPaths?.RemoveAll(path => path.Network == step.Route.Network);
                    }
                    pendingBatch = null;
                    if (rebuild != null) await VerifyRebuild(batch.Where(step => step.Adding).Select(step => step.Route));
                }
                for (int i = 0; !transfer && batches.Length == 0 && i < changes.Length; i++)
                {
                    var change = changes[i];
                    deadline.CancelAfter(timeout);
                    if (change.SplitAdditions.Count > 0 && !expected.Matches(await ReadRunningAsync(deadline.Token)))
                        throw Changed();
                    if (!change.IsAddition)
                    {
                        await SendRoute(new(change.Route, false));
                        expectedPaths?.RemoveAll(path => path.Network == change.Route.Network);
                        if (cleanup != null)
                        {
                            if (!expected.Matches(await ReadRunningAsync(deadline.Token))) throw Changed();
                            VerifyPaths(expectedPaths!, await ReadActiveRoutesAsync(deadline.Token));
                        }
                    }
                    if (change.Result is { } result)
                    {
                        await SendRoute(new(result, true));
                        if (merge != null)
                        {
                            if (!expected.Matches(await ReadRunningAsync(deadline.Token))) throw Changed();
                            expectedPaths!.Add(new ActiveRoute(merge.Network, merge.Sources[0].Fields.Exit, merge.Gateway!, merge.Metric));
                            await VerifyMergedPathAsync(merge, expectedPaths, deadline.Token);
                        }
                    }
                    // Не удаляем исходные правила, пока не подтверждены новое покрытие и точная подпись.
                    if (rebuild != null || cleanup == null && i + 1 < changes.Length && (undo != null || (i + 1) % 16 == 0))
                    {
                        if (!expected.Matches(await ReadRunningAsync(deadline.Token))) throw Changed();
                        pending = false;
                    }
                    if (rebuild != null) await VerifyRebuild(change.Result is { } added ? [added] : []);
                }
                if (dnsRoutes != null)
                {
                    // Сверяем DNS с учётом уже проверенных изменений IPv4. Сохраняем обе части один раз.
                    if (rebuild != null) dnsRoutes = dnsRoutes.AfterServiceRoutes(undo!.Reverse());
                    foreach (var step in dnsRoutes.Steps)
                    {
                        deadline.CancelAfter(timeout);
                        deadline.Token.ThrowIfCancellationRequested();
                        executing?.Invoke(step.Command);
                        dnsSent++;
                        await ExecuteAsync(step.Command, deadline.Token, dnsRoutes: dnsRoutes);
                        if (!dnsRoutes.MatchesProgress(await ReadRunningAsync(deadline.Token), dnsSent)) throw Changed();
                    }
                }
                deadline.CancelAfter(timeout);
                string? verified = null;
                if (beforeSave != null || !transfer && resolver == null && zone == null)
                {
                    if (!original.Matches(await DownloadStartupAsync(deadline.Token))) throw Changed();
                    if (remoteTunnel) deadline.CancelAfter(RunningTimeout);
                    verified = await ReadRunningAsync(deadline.Token);
                    if (!MatchesResult(verified))
                    {
                        if (draft.Removal?.Disable is { } disabled)
                        {
                            tunnelProgress?.Invoke(TunnelStage.Restore);
                            await RestoreDisabledTunnelAsync(disabled, draft.Baseline, original, executing, token, guard);
                        }
                        throw VerificationFailed();
                    }
                    if (draft.Import is { SaveOnly: true, Pending: { } resume } &&
                        resume.Fingerprint != new ConfigurationState(verified).Fingerprint()) throw Changed();
                    if (draft.Import is { IgnoreDns: true })
                    {
                        var secure = ResolverConfiguration.Read(draft.Baseline).Resolvers;
                        var proxy = await ReadProxyAsync(secure, deadline.Token);
                        if (proxy.Servers.Count != secure.Count) throw Changed();
                    }
                }
                pending = false;
                if (merge != null) await VerifyMergedPathAsync(merge, expectedPaths!, deadline.Token);
                if (cleanup != null || rebuild != null) VerifyPaths(expectedPaths!, await ReadActiveRoutesAsync(deadline.Token));
                if (guard != null)
                {
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    await guard.CheckAsync(deadline.Token);
                }
                if (remoteTunnel || guard != null) deadline.CancelAfter(timeout);
                deadline.Token.ThrowIfCancellationRequested();
                if (beforeSave != null) beforeSave(verified!);
                executing?.Invoke(SaveCommand);
                deadline.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (dnsRoutes != null && dnsSent > 0 && IsRouteFailure(ex))
            {
                await RestoreDnsRoutesAsync(dnsRoutes, dnsSent, original, expected, executing);
                if (undo is { Count: > 0 })
                {
                    await RestoreRoutesAsync(undo, false, original, expected, rebuild!.Active, executing,
                        batchSize: batches.Length == 0 ? 1 : TunnelTransfer.DefaultBatchSize);
                    token.ThrowIfCancellationRequested();
                    throw new RouterException(RouterError.RoutesRestored, "Original IPv4 and DNS routes were restored.");
                }
                token.ThrowIfCancellationRequested();
                throw new RouterException(RouterError.DnsRoutesRestored, "Original DNS routes verified.");
            }
            catch (Exception ex) when (undo != null && (undo.Count > 0 || pendingBatch != null) && IsRouteFailure(ex))
            {
                if (pendingBatch != null)
                {
                    // При обрыве RCI мог принять любые команды последнего пакета, в том числе с пропусками.
                    using var recovery = new CancellationTokenSource(timeout);
                    var running = new ConfigurationState(await ReadRunningAsync(recovery.Token));
                    // Два правила с одинаковыми сетью и выходом нельзя адресно отменить через no ip route.
                    if (draft.OnlyExclusivityChanges)
                        for (int i = 0; i < pendingBatch.Length; i += 2)
                            if (pendingBatch[i].PresentIn(running) && pendingBatch[i + 1].PresentIn(running)) throw Changed();
                    foreach (var step in pendingBatch)
                    {
                        if (step.PresentIn(running) != step.Adding) continue;
                        step.Apply(expected);
                        undo.Push(step);
                    }
                    if (!expected.Matches(running)) throw Changed();
                }
                if (!await RestoreRoutesAsync(undo, pending, original, expected, rebuild?.Active, executing,
                        batchSize: batches.Length == 0 ? 1 : TunnelTransfer.DefaultBatchSize)) throw;
                token.ThrowIfCancellationRequested();
                throw new RouterException(RouterError.RoutesRestored, "Original routes were restored.");
            }

            // После отправки save его результат может быть неизвестен. Откат уже небезопасен.
            var confirmed = await SaveAndVerifyAsync(original, MatchesResult, deadline, guard, VerificationFailed, transfer,
                draft.Removal == null ? null : tunnelProgress);
            if (dnsPlan != null && !dnsPlan.Accepts(await ReadProxyAsync(dnsPlan.Resolvers, deadline.Token)))
                throw Changed();
            if (zone != null && !await zone.VerifyAsync(draft, this, true, deadline.Token)) throw Changed();
            if (transfer && changes.Length > 0) VerifyTransferPaths(changes, await ReadActiveRoutesAsync(deadline.Token));
            if (cleanup != null || rebuild != null) VerifyPaths(expectedPaths!, await ReadActiveRoutesAsync(deadline.Token));
            readback?.Invoke(confirmed.Running);
            return confirmed.Saved;
        }
        catch (JsonException)
        {
            throw new RouterException(RouterError.UnsupportedProtocol, "Unexpected RCI response format.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or DecoderFallbackException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw TransportError(ex);
        }
        finally { applyLock.Release(); }
    }

    internal const string SaveCommand = "system configuration save";

    private async Task<(string Saved, string Running)> SaveAndVerifyAsync(ConfigurationState original,
        Func<string, bool> matches, CancellationTokenSource deadline, TransferGuard? guard = null,
        Func<RouterException>? mismatch = null, bool transfer = false, Action<TunnelStage>? tunnelProgress = null)
    {
        // Оба вызывающих метода проверяют таймер перед отметкой о сохранении в журнале.
        tunnelProgress?.Invoke(TunnelStage.SaveResult);
        await ExecuteAsync(SaveCommand, deadline.Token);
        if (guard != null)
        {
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            tunnelProgress?.Invoke(TunnelStage.Confirm);
            await guard.CommitAsync(matches, deadline.Token, afterTransferSave: transfer);
        }
        // После подтверждения команды Keenetic ещё несколько секунд может отдавать прежний startup-config.
        tunnelProgress?.Invoke(TunnelStage.CheckSaved);
        deadline.CancelAfter(timeout);
        const int maxAttempts = 24;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var saved = await DownloadStartupAsync(deadline.Token);
            if (matches(saved))
            {
                // Ожидание обновления startup ограничено прежним сроком. На одно
                // финальное чтение running даём свой срок без продления Fail-safe.
                if (RemoteManagement || guard != null) deadline.CancelAfter(RunningTimeout);
                var current = await ReadRunningAsync(deadline.Token);
                if (!matches(current)) throw mismatch?.Invoke() ?? Changed();
                if (guard != null)
                {
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    await guard.FinishAsync(matches, deadline.Token);
                }
                return (saved, current);
            }
            if (!original.Matches(saved)) throw mismatch?.Invoke() ?? Changed();
            if (attempt < maxAttempts) await Task.Delay(500, deadline.Token);
        }
        throw Changed();
    }

    private async Task RestoreDisabledTunnelAsync(TunnelStateChange disable, string baseline,
        ConfigurationState original, Action<string>? executing, CancellationToken token, TransferGuard? guard)
    {
        // Команда up допустима только для прежнего туннеля. Не создаём заново удалённый интерфейс.
        if (!original.Matches(await RefreshStartupConfigurationAsync(token))) return;
        var current = await ReadCurrentConfigurationAsync(token);
        if (!disable.Expected(baseline).Matches(current) ||
            TunnelRemoval.Inspect(current, disable.Tunnel.Name, out var existing).Issue != null ||
            existing?.Tunnel.Enabled != false) return;
        var command = new TunnelStateChange(disable.Tunnel, true).Command;
        if (guard != null) await guard.CheckAsync(token);
        using var recovery = CancellationTokenSource.CreateLinkedTokenSource(token);
        recovery.CancelAfter(timeout);
        recovery.Token.ThrowIfCancellationRequested();
        executing?.Invoke(command);
        await ExecuteAsync(command, recovery.Token);
        if (!original.Matches(await ReadCurrentConfigurationAsync(token)) ||
            !original.Matches(await RefreshStartupConfigurationAsync(token))) throw Changed();
        if (guard != null) await guard.RestoredAsync();
        throw new RouterException(RouterError.TunnelRemovalRestored, "Tunnel removal failed. Original state restored.");
    }

    private static bool IsRouteFailure(Exception ex) => ex is RouterException or HttpRequestException or
        IOException or JsonException or DecoderFallbackException or OperationCanceledException;

    private async Task<bool> RestoreRoutesAsync(Stack<RouteStep> undo, bool pending, ConfigurationState original, ConfigurationState expected,
        IReadOnlyList<ActiveRoute>? active, Action<string>? executing, Action<int>? verified = null, int batchSize = 1,
        TransferGuard? guard = null)
    {
        // Отмена пользователем прерывает план, но не восстановление уже изменённых маршрутов.
        async Task<string> ReadState()
        {
            if (!original.Matches(await ReadForPlanAsync(PlanRead.Startup, RefreshStartupConfigurationAsync(CancellationToken.None))))
                throw Changed(read: PlanRead.Startup);
            return await ReadForPlanAsync(PlanRead.Running, ReadCurrentConfigurationAsync(CancellationToken.None));
        }

        var running = await ReadState();
        if (!expected.Matches(running))
        {
            // Последняя команда не применилась. Любое другое расхождение исключает обратную запись.
            if (!pending) throw Changed();
            undo.Pop().Reverse().Apply(expected);
            if (!expected.Matches(running)) throw Changed();
            if (undo.Count == 0) return false;
        }
        int completed = 0;
        while (undo.TryPop(out var step))
        {
            // Сначала восстанавливаем исходные пути, затем отдельным запросом снимаем новые.
            var reverse = new List<RouteStep>(batchSize) { step.Reverse() };
            while (step is TransferStep { IsProbe: false } && reverse.Count < batchSize &&
                undo.TryPeek(out var next) && next is TransferStep { IsProbe: false } && next.Adding == step.Adding)
                reverse.Add(undo.Pop().Reverse());
            if (guard != null) await guard.CheckAsync(CancellationToken.None);
            try
            {
                using var command = new CancellationTokenSource(timeout);
                await ExecuteRouteBatchAsync(reverse, executing, command.Token);
            }
            catch (Exception ex) when (IsRouteFailure(ex))
            {
                // Потерянный ответ проверяем чтением, повторно команду не отправляем.
            }
            foreach (var change in reverse) change.Apply(expected);
            running = await ReadState();
            if (!expected.Matches(running)) throw Changed();
            completed += reverse.Count;
            verified?.Invoke(completed);
        }
        if (!original.Matches(running)) throw Changed();
        if (active != null)
        {
            using var verification = new CancellationTokenSource(timeout);
            VerifyPaths(active, await ReadActiveRoutesAsync(verification.Token));
        }
        return true;
    }

    private static RouterException Changed(string? setting = null, SnapshotConflict? conflict = null,
        SnapshotDifference? difference = null, PlanRead? read = null) =>
        new(RouterError.StateMismatch, "Configuration differs from the expected state.")
            { WireGuardSetting = setting, Conflict = conflict, Difference = difference, ReadStep = read };

    private async Task CheckAscVersionAsync(bool extended, CancellationToken token)
    {
        using var response = await ReadAsync("/rci/show/version", token);
        EnsureSuccess(response);
        using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        if (result?.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (string property in new[] { "release", "title" })
            {
                if (!result.RootElement.TryGetProperty(property, out var field) || field.ValueKind != JsonValueKind.String) continue;
                var parts = RouterText.ReadString(field).Split('.');
                if (parts.Length < 2 || !int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out int minor)) continue;
                if (extended && major == 5 && minor == 1 && parts.Length >= 4 && parts[2] == "A" &&
                    int.TryParse(parts[3], out int alpha) && alpha < 3) break;
                if (extended ? major > 5 || major == 5 && minor >= 1 : major > 4 || major == 4 && minor >= 2) return;
                break;
            }
        }
        throw new RouterException(RouterError.WireGuardAscUnsupported, "Cannot confirm WireGuard ASC support.");
    }

    private async Task<string> ReadRunningAsync(CancellationToken token)
    {
        using var response = await ReadAsync("/rci/show/running-config", token);
        EnsureSuccess(response);
        using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        if (result?.RootElement.ValueKind != JsonValueKind.Object ||
            !result.RootElement.TryGetProperty("message", out var lines) || lines.ValueKind != JsonValueKind.Array ||
            lines.GetArrayLength() == 0 || lines.EnumerateArray().Any(l => l.ValueKind != JsonValueKind.String))
            throw new RouterException(RouterError.UnsupportedProtocol, "Cannot verify the running configuration.");
        return string.Join('\n', lines.EnumerateArray().Select(RouterText.ReadString));
    }

    private static IEnumerable<ActiveRoute> PathsWithin(RouteMerge merge, IReadOnlyList<ActiveRoute> active)
    {
        var target = System.Net.IPNetwork.Parse(merge.Network);
        foreach (var path in active)
        {
            var network = System.Net.IPNetwork.Parse(path.Network);
            if (network.PrefixLength >= target.PrefixLength && target.Contains(network.BaseAddress))
                yield return path;
        }
    }

    private async Task VerifyMergedPathAsync(RouteMerge merge, List<ActiveRoute> expected, CancellationToken token)
    {
        // Проверяем также более узкие исключения и появление промежуточных маршрутов.
        var active = await ReadActiveRoutesAsync(token);
        VerifyPaths(expected, PathsWithin(merge, active));
    }

    private static void VerifyPaths(IEnumerable<ActiveRoute> expected, IEnumerable<ActiveRoute> actual)
    {
        var remaining = expected.GroupBy(path => path).ToDictionary(group => group.Key, group => group.Count());
        foreach (var path in actual)
        {
            if (!remaining.TryGetValue(path, out int count)) throw Changed();
            if (count == 1) remaining.Remove(path);
            else remaining[path] = count - 1;
        }
        if (remaining.Count != 0) throw Changed();
    }

    private async Task ExecuteAsync(string command, CancellationToken token, ResolverPlan? plan = null,
        DnsRoutePlan? dnsRoutes = null, DnsTransferStep? binding = null, bool verifySourceRemoval = false)
    {
        using var response = await SendLiveCommandAsync(command, token, plan, dnsRoutes, binding);
        EnsureSuccess(response);
        using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        VerifyCommandResponse(result?.RootElement ?? default, 0, verifySourceRemoval);
    }

    private static void VerifyCommandResponse(JsonElement result, int index, bool verifySourceRemoval)
    {
        RouterException Failure(CommandIssue issue, string? code = null) =>
            new(RouterError.CommandFailed, "The router did not confirm the command.")
            { CommandFailure = new(issue, index, Code: code) };

        // Текст ответа может содержать параметры команды. Показываем только числовой код.
        static string? ErrorCode(JsonElement item)
        {
            if (!item.TryGetProperty("code", out var code) || code.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                return null;
            var text = code.ToString();
            return text.Length is > 0 and <= 10 && text.All(char.IsAsciiDigit) ? text : null;
        }

        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("parse", out var parse) || parse.ValueKind != JsonValueKind.Object ||
            !parse.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Array ||
            status.GetArrayLength() == 0) throw Failure(CommandIssue.InvalidStatus);

        JsonElement warning = default;
        bool invalid = false;
        foreach (var item in status.EnumerateArray())
        {
            var value = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("status", out var kind) &&
                kind.ValueKind == JsonValueKind.String ? RouterText.ReadString(kind) : null;
            if (value == "error")
            {
                var code = ErrorCode(item);
                // При двух выходах одной сети Io::Netlink может вернуть EEXIST после снятия
                // старого правила. Результат определят сверка обоих снимков и проверка путей.
                if (verifySourceRemoval && code == "268239279" &&
                    item.TryGetProperty("ident", out var ident) && ident.ValueKind == JsonValueKind.String &&
                    ident.ValueEquals("Io::Netlink") &&
                    item.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
                    RouterText.ReadString(message).TrimEnd().EndsWith(": file exists.", StringComparison.OrdinalIgnoreCase))
                    continue;
                throw Failure(CommandIssue.Rejected, code);
            }
            if (value == "warning") warning = item;
            else if (value != "message") invalid = true;
        }
        if (invalid) throw Failure(CommandIssue.InvalidStatus);
        if (warning.ValueKind != JsonValueKind.Undefined) throw Failure(CommandIssue.Warning, ErrorCode(warning));
    }

    internal sealed partial class ConfigurationState
    {
        private readonly List<string> other = [];
        private readonly List<int> lineNumbers = [];
        private readonly Dictionary<(string Network, string Parameters), int> routes = [];
        private readonly Dictionary<string, DnsRouteBinding>? bindings;
        internal IReadOnlyDictionary<string, DnsRouteBinding>? Bindings => bindings;

        private ConfigurationState(ConfigurationState source)
        {
            other = source.other;
            lineNumbers = source.lineNumbers;
            routes = new(source.routes);
            if (source.bindings != null) bindings = new(source.bindings);
        }

        internal ConfigurationState WithSteps(IEnumerable<RouteStep> steps)
        {
            var copy = new ConfigurationState(this);
            foreach (var step in steps) step.Apply(copy);
            return copy;
        }

        internal void ChangeBinding(DnsTransferStep step)
        {
            if (bindings == null || (step.Adding ? !bindings.TryAdd(step.Id, step.Binding) :
                !step.PresentIn(this) || !bindings.Remove(step.Id))) throw Changed();
        }

        public ConfigurationState(string configuration, bool separateBindings = false)
            : this(configuration, out _, separateBindings) { }

        internal ConfigurationState(string configuration, out RouteReport report, bool separateBindings = false)
        {
            if (separateBindings)
            {
                var dns = new DnsRouteTable(configuration, separateBindings: true);
                bindings = dns.Lists.Where(l => l.Unsupported == null && l.Route != null)
                    .ToDictionary(l => l.Id, l => l.Route!, StringComparer.Ordinal);
                configuration = dns.Remainder;
            }
            report = RouteReport.Read(new StringReader(configuration));
            var parsed = report.Routes.ToDictionary(r => r.Line);
            using var reader = new StringReader(configuration);
            int number = 0;
            while (reader.ReadLine() is { } line)
            {
                if (parsed.TryGetValue(++number, out var route))
                    Add(route.Network, route.Parameters);
                else if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith('!'))
                {
                    other.Add(line.TrimEnd());
                    lineNumbers.Add(number);
                }
            }
        }

        // В startup-config ссылки могут использовать rename, а в running-config — имя интерфейса.
        internal static Dictionary<string, string?> ReadAliases(IReadOnlyList<string> lines,
            Action<string, string>? onAlias = null)
        {
            var interfaces = lines.Where(line => line.StartsWith("interface ", StringComparison.Ordinal))
                .Select(line => line[10..]).ToHashSet(StringComparer.Ordinal);
            var aliases = new Dictionary<string, string?>(StringComparer.Ordinal);
            for (int i = 0; i < lines.Count; i++)
            {
                if (!lines[i].StartsWith("interface ", StringComparison.Ordinal)) continue;
                var id = lines[i][10..];
                var names = new List<string>();
                for (int j = i + 1; j < lines.Count && lines[j].StartsWith(' '); j++)
                    if (lines[j].StartsWith("    rename ", StringComparison.Ordinal))
                        names.Add(lines[j][11..]);
                foreach (var name in names)
                {
                    onAlias?.Invoke(name, id);
                    if (names.Count != 1 || name.Any(char.IsWhiteSpace) || id.Any(char.IsWhiteSpace) ||
                        interfaces.Contains(name) || !aliases.TryAdd(name, id))
                        aliases[name] = null;
                }
            }

            return aliases;
        }

        // После for допускаются и имя интерфейса, и его псевдоним из rename.
        private static readonly string[] RolePrefixes = ["role inet for ", "role iptv for ", "role voip for ", "role misc for "];

        private static string? RolePrefix(ReadOnlySpan<char> command)
        {
            if (!command.StartsWith("role ", StringComparison.Ordinal)) return null;
            foreach (var prefix in RolePrefixes)
                if (command.StartsWith(prefix, StringComparison.Ordinal)) return prefix;
            return null;
        }

        internal static bool NamedSection(string line, string prefix) =>
            line.StartsWith(prefix, StringComparison.Ordinal) && line.Length > prefix.Length &&
            !line.AsSpan(prefix.Length).ContainsAny(' ', '\t');

        private static IEnumerable<string> ResolveInterfaces(List<string> lines, bool normalizeInterfaceCommands = true)
        {
            var aliases = ReadAliases(lines);
            string section = "";
            bool inInterface = false, inIpv6Subnet = false, inIpPolicy = false;
            foreach (var line in lines)
            {
                if (!line.StartsWith(' '))
                {
                    section = line;
                    inInterface = normalizeInterfaceCommands && NamedSection(section, "interface ");
                    inIpv6Subnet = normalizeInterfaceCommands && NamedSection(section, "ipv6 subnet ");
                    inIpPolicy = normalizeInterfaceCommands && NamedSection(section, "ip policy ");
                }
                else if (!line.StartsWith("    ", StringComparison.Ordinal)) inInterface = inIpv6Subnet = inIpPolicy = false;
                // Только известные команды первого уровня интерфейса. Для журнала оставляем исходную запись.
                if (inInterface &&
                    line is "    ip no name-servers" or "    ip dhcp client no name-servers" or
                        "    ipcp no name-servers" or "    openvpn no name-servers" or "    ipsec no name-servers" or
                        "    mobile no name-servers" or "    ipv6 no name-servers auto" or
                        "    ipv6 no name-servers" or "    no ipv6 name-servers")
                {
                    yield return "    " + ExternalDnsPlan.Canonical(line[4..]);
                    continue;
                }
                // Один и тот же адрес интерфейса может быть записан с префиксом или с маской.
                if (inInterface)
                {
                    var command = line.StartsWith("    ip address ", StringComparison.Ordinal) ? "    ip address " :
                        section.StartsWith("interface Wireguard", StringComparison.Ordinal) &&
                        line.StartsWith("        allow-ips ", StringComparison.Ordinal) ? "        allow-ips " : null;
                    if (command != null && WireGuardImport.TryCidr(line[command.Length..], out _, out _))
                    {
                        yield return command + WireGuardImport.WithMask(line[command.Length..]);
                        continue;
                    }
                }
                if (line.StartsWith("dns-proxy route object-group ", StringComparison.Ordinal) ||
                    section == "dns-proxy" && line.StartsWith("    route object-group ", StringComparison.Ordinal))
                {
                    var start = line.IndexOf("object-group ", StringComparison.Ordinal) + "object-group ".Length;
                    int end = line.IndexOf(' ', start);
                    if (end > start && DnsRouteBinding.Parse(line[(end + 1)..], aliases) is { } binding)
                    {
                        yield return line[..(end + 1)] + binding;
                        continue;
                    }
                }
                var prefix = line switch
                {
                    _ when line.StartsWith("ip nat ", StringComparison.Ordinal) => "ip nat ",
                    _ when line.StartsWith("upnp lan ", StringComparison.Ordinal) => "upnp lan ",
                    _ when inInterface && RolePrefix(line.AsSpan(4)) is { } role => "    " + role,
                    _ when section.StartsWith("interface Bridge", StringComparison.Ordinal) => "    include ",
                    _ when inIpv6Subnet || section.StartsWith("ip dhcp pool ", StringComparison.Ordinal) ||
                           section.StartsWith("mws wlan ", StringComparison.Ordinal) => "    bind ",
                    // Сопоставляем весь аргумент с одним rename. Порядок выходов остаётся значимым.
                    _ when inIpPolicy => "    permit global ",
                    _ when section == "ip hotspot" => "    policy ",
                    _ => ""
                };
                var suffix = prefix == "    policy " ? " permit" : "";
                if (prefix.Length > 0 && line.StartsWith(prefix, StringComparison.Ordinal) &&
                    line.EndsWith(suffix, StringComparison.Ordinal) && line.Length > prefix.Length + suffix.Length &&
                    aliases.TryGetValue(line[prefix.Length..^suffix.Length], out var resolved) && resolved != null)
                    yield return prefix + resolved + suffix;
                else
                    yield return line;
            }
        }

        public void Add(string network, string parameters)
        {
            var key = (network, parameters);
            routes[key] = routes.GetValueOrDefault(key) + 1;
        }

        public void Remove(StaticRoute route)
        {
            var key = (route.Network, route.Parameters);
            if (--routes[key] == 0)
                routes.Remove(key);
        }

        internal bool Contains(StaticRoute route) => routes.ContainsKey((route.Network, route.Parameters));

        public bool Matches(string text) => Matches(new ConfigurationState(text, bindings != null));

        private bool SameBindings(ConfigurationState actual) =>
            bindings?.Count == actual.bindings?.Count &&
            (bindings == null || bindings.All(pair => actual.bindings!.GetValueOrDefault(pair.Key) == pair.Value));

        // В файле привязки могут находиться внутри блока dns-proxy и ссылаться на rename.
        // В RCI те же привязки приходят отдельными командами, иногда в другом порядке.
        // Выделяем только однозначные правила известных списков, как при переносе VPN.
        private ConfigurationState? SeparateDnsBindings()
        {
            if (bindings != null || !other.Any(line => line == "dns-proxy" ||
                line.StartsWith("dns-proxy route object-group ", StringComparison.Ordinal))) return null;
            var separated = new ConfigurationState(string.Join('\n', other), separateBindings: true);
            return separated.bindings is { Count: > 0 } && separated.routes.Count == 0 ? separated : null;
        }

        private bool SameSettings(ConfigurationState actual) =>
            other.SequenceEqual(actual.other) || ResolveInterfaces(other).SequenceEqual(ResolveInterfaces(actual.other));

        internal bool Matches(ConfigurationState actual)
        {
            if (!SameBindings(actual) || !SameRoutes(actual)) return false;
            if (SameSettings(actual)) return true;
            return SeparateDnsBindings() is { } before && actual.SeparateDnsBindings() is { } after &&
                before.SameBindings(after) && before.SameSettings(after);
        }

        internal string DnsFingerprint(Uri address) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(address.AbsoluteUri + "\n" + string.Join('\n', other))));
    }
}
