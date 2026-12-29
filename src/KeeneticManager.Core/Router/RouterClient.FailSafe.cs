using System.Net.Http.Json;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

internal enum TransferProtection { None, Temporary, Existing }
internal enum ProtectionStep { Access, Enable, CheckMode, Start, CheckTimer, CheckOriginal }
internal enum FailSafeIssue { Blocked, Rollback, Disabled, UnexpectedInterval, NoCountdown, TooShort, Inconsistent }
internal readonly record struct FailSafeState(bool Enabled, int Remaining)
{
    internal bool CountingDown => Enabled && Remaining > 0;
}

public sealed partial class RouterClient
{
    internal const string EnableTimer = "system configuration fail-safe timer reboot 300";
    internal const string DisableTimer = "no system configuration fail-safe timer";
    internal const string KeepTimer = "system configuration fail-safe keep-alive";
    internal const string CommitTimer = "system configuration fail-safe commit";

    private static RouterException NoProtection(FailSafeIssue? issue = null) =>
        new(RouterError.FailSafeUnavailable, "Cannot verify the fail-safe timer.") { FailSafeIssue = issue };

    internal async Task<FailSafeState> ReadFailSafeAsync(CancellationToken token) =>
        await ReadFailSafeSampleAsync(token) ?? throw NoProtection();

    private async Task<FailSafeState?> ReadFailSafeSampleAsync(CancellationToken token, TransferProtection? waitingFor = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            using var response = await ReadAsync("/rci/show/last-change", limit.Token);
            EnsureSuccess(response);
            using var data = await response.Content.ReadFromJsonAsync<JsonDocument>(limit.Token);
            if (data?.RootElement.ValueKind != JsonValueKind.Object ||
                !data.RootElement.TryGetProperty("fail-safe", out var state) || state.ValueKind != JsonValueKind.Object ||
                !state.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String ||
                action.GetString() is not ("" or "reboot") ||
                !state.TryGetProperty("time-left", out var time) || time.ValueKind != JsonValueKind.Number ||
                !time.TryGetInt32(out int seconds) || seconds is < 0 or > 86400 ||
                !state.TryGetProperty("unsaved", out var unsaved) ||
                unsaved.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !state.TryGetProperty("rollback", out var rollback) || rollback.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !state.TryGetProperty("blocked", out var blocked) || blocked.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                seconds > 0 && action.GetString() != "reboot") throw NoProtection();
            if (rollback.GetBoolean()) throw NoProtection(FailSafeIssue.Rollback);
            if (blocked.GetBoolean()) throw NoProtection(FailSafeIssue.Blocked);
            if (waitingFor == TransferProtection.Temporary && seconds > 300)
                throw NoProtection(FailSafeIssue.UnexpectedInterval);
            bool enabled = action.GetString() == "reboot";
            if (unsaved.GetBoolean() != (seconds > 0))
            {
                // Сразу после save/commit поля могут обновиться не одновременно.
                // Такой ответ разрешает только ещё одно чтение в пределах того же срока.
                if (waitingFor != null && enabled) return null;
                throw NoProtection(FailSafeIssue.Inconsistent);
            }
            return new FailSafeState(enabled, seconds);
        }
        catch (RouterException ex) when (ex.Kind is RouterError.UnsupportedProtocol or RouterError.InvalidResponse)
        { throw NoProtection(); }
        catch (JsonException) { throw NoProtection(); }
        catch (Exception ex) when (IsRouteFailure(ex) && ex is not RouterException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
    }

    internal async Task<TransferProtection> PlanTransferProtectionAsync(CancellationToken token)
    {
        if (!RemoteManagement) return TransferProtection.None;
        if (baseAddress.Scheme != Uri.UriSchemeHttps || freshConnection == null) throw NoProtection();
        var state = await ReadFailSafeAsync(token);
        if (state.CountingDown)
            throw new RouterException(RouterError.FailSafePending, "A fail-safe operation is already pending.");
        return state.Enabled ? TransferProtection.Existing : TransferProtection.Temporary;
    }

    private TransferGuard? GuardFor(TransferProtection? mode, ConfigurationState original, Action<string>? executing = null)
    {
        if (mode == null || mode == TransferProtection.None && !RemoteManagement) return null;
        if (mode is not (TransferProtection.Existing or TransferProtection.Temporary) ||
            baseAddress.Scheme != Uri.UriSchemeHttps || freshConnection == null) throw NoProtection();
        return new(this, mode.Value, original, executing);
    }

    internal bool CanConfirmPendingSave(FailSafeState timer) =>
        RemoteManagement && baseAddress.Scheme == Uri.UriSchemeHttps && freshConnection != null &&
        timer.CountingDown && timer.Remaining > timeout.TotalSeconds + 5;

    // При активном управлении time-left может обновляться. Это остаток времени,
    // а не идентификатор операции. Принадлежность проверяем по журналу и снимкам.
    private void VerifyCommitTimer(FailSafeState timer, TransferProtection protection)
    {
        if (!timer.Enabled) throw NoProtection(FailSafeIssue.Disabled);
        if (!timer.CountingDown) throw NoProtection(FailSafeIssue.NoCountdown);
        if (protection == TransferProtection.Temporary && timer.Remaining > 300)
            throw NoProtection(FailSafeIssue.UnexpectedInterval);
        if (timer.Remaining <= timeout.TotalSeconds + 5) throw NoProtection(FailSafeIssue.TooShort);
    }

    // Подтверждение после переподключения не возобновляет применение плана.
    // Проверяем тот же файл, точный отпечаток действующих настроек и активный
    // отсчёт на новом HTTPS-соединении. Единственная допустимая запись — commit.
    internal async Task<RouteDraft> ConfirmPendingSaveAsync(ConfigurationState saved, string target,
        bool separateDns, TransferProtection protection, Action submitting, CancellationToken token)
    {
        if (!RemoteManagement || freshConnection == null || !await applyLock.WaitAsync(0, token)) throw NoProtection();
        try
        {
            bool Planned(string text) => new ConfigurationState(text, separateDns).Fingerprint() == target;
            using var fresh = freshConnection();
            if (ReferenceEquals(fresh, this) || fresh.Address != baseAddress) throw NoProtection();
            fresh.RemoteManagement = true;
            var guard = GuardFor(protection, saved, _ => submitting()) ?? throw NoProtection();
            await fresh.VerifyTransferSnapshotsAsync(saved, Planned, token);
            var timer = await ReadForPlanAsync(PlanRead.FailSafe, fresh.ReadFailSafeAsync(token));
            VerifyCommitTimer(timer, protection);
            token.ThrowIfCancellationRequested();
            await guard.ConfirmAsync(token);
            var startup = await ReadForPlanAsync(PlanRead.Startup, RefreshStartupConfigurationAsync(token));
            var running = await ReadForPlanAsync(PlanRead.Running, ReadCurrentConfigurationAsync(token));
            if (!Planned(running) || !new ConfigurationState(startup, separateDns).Matches(running)) throw Changed();
            if (await ReadFailSafeAsync(token) != new FailSafeState(true, 0)) throw NoProtection();
            return RouteDraft.FromRouter(baseAddress, startup, running);
        }
        catch (JsonException) { throw NoProtection(); }
        catch (Exception ex) when (IsRouteFailure(ex) && ex is not RouterException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
        finally { applyLock.Release(); }
    }

    // Команды таймера не входят в общий список команд плана. Нет команды перезагрузки или изменения WAN.
    private sealed class TransferGuard(RouterClient router, TransferProtection mode,
        ConfigurationState original, Action<string>? executing)
    {
        private bool enableSent;
        private bool enabledHere;
        private bool requested;
        private bool longTimer;
        internal bool Started => enableSent || requested;
        internal ProtectionStep? Preparing { get; private set; }

        private async Task Command(string command, CancellationToken token)
        {
            if (command is not (EnableTimer or DisableTimer or KeepTimer or CommitTimer or SaveCommand))
                throw NoProtection();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            request.CancelAfter(router.timeout);
            request.Token.ThrowIfCancellationRequested();
            executing?.Invoke(command);
            using var response = await router.client.PostAsJsonAsync(new Uri(router.baseAddress, "/rci/"),
                new { parse = command }, request.Token);
            EnsureSuccess(response);
            using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(request.Token);
            VerifyCommandResponse(result?.RootElement ?? default, 0, false);
        }

        private async Task FreshConnection(Func<string, bool> matches, bool pending, CancellationToken token)
        {
            try
            {
                using var fresh = router.freshConnection!();
                if (fresh.baseAddress != router.baseAddress || ReferenceEquals(fresh, router)) throw NoProtection();
                fresh.RemoteManagement = router.RemoteManagement;
                await fresh.VerifyTransferSnapshotsAsync(original, matches, token);
                var state = await ReadForPlanAsync(PlanRead.FailSafe, fresh.ReadFailSafeAsync(token));
                if (pending ? !state.CountingDown : state.Enabled != (mode == TransferProtection.Existing) || state.CountingDown)
                    throw NoProtection();
            }
            catch (Exception ex) when (IsRouteFailure(ex) && !token.IsCancellationRequested &&
                ex is not RouterException { Kind: RouterError.StateMismatch or RouterError.FailSafeUnavailable })
            {
                var failure = ex as RouterException ?? TransportError(ex);
                throw new RouterException(RouterError.RemoteCheckFailed, "New HTTPS connection failed.")
                    { ReadStep = failure.ReadStep, HttpStatus = failure.HttpStatus, RemoteFailure = failure.Kind };
            }
        }

        internal async Task StartAsync(CancellationToken token, Action<TunnelStage>? tunnelProgress = null)
        {
            Preparing = ProtectionStep.Access;
            await FreshConnection(original.Matches, false, token);
            if (await ReadForPlanAsync(PlanRead.FailSafe, router.PlanTransferProtectionAsync(token)) != mode) throw NoProtection();
            if (mode == TransferProtection.Temporary)
            {
                Preparing = ProtectionStep.Enable;
                enableSent = true;
                await Command(EnableTimer, token);
                enabledHere = true;
            }
            // Само включение режима ещё не запускает отсчёт. Первая команда save допустима
            // только на сверенной исходной конфигурации до любого изменения маршрутов.
            Preparing = ProtectionStep.CheckMode;
            await router.VerifyTransferSnapshotsAsync(original, original.Matches, token);
            if (await ReadForPlanAsync(PlanRead.FailSafe, router.ReadFailSafeAsync(token)) != new FailSafeState(true, 0)) throw NoProtection();
            Preparing = ProtectionStep.Start;
            requested = true;
            tunnelProgress?.Invoke(TunnelStage.SaveOriginal);
            await Command(SaveCommand, token);
            Preparing = ProtectionStep.CheckTimer;
            tunnelProgress?.Invoke(TunnelStage.CheckTimer);
            await WaitForTimer(true, token);
            Preparing = ProtectionStep.CheckOriginal;
            tunnelProgress?.Invoke(TunnelStage.CheckOriginal);
            await router.VerifyTransferSnapshotsAsync(original, original.Matches, token);
            Preparing = null;
        }

        private async Task WaitForTimer(bool active, CancellationToken token)
        {
            // Срок общий для всех чтений, включая время в сети. Число быстрых
            // ответов не должно сокращать время, отведённое на обработку save.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(router.RunningTimeout);
            for (int attempt = 0; ; attempt++)
            {
                var sample = await router.ReadFailSafeSampleAsync(wait.Token, mode);
                wait.Token.ThrowIfCancellationRequested();
                if (sample is { } state)
                {
                    if (!state.Enabled) throw NoProtection(FailSafeIssue.Disabled);
                    longTimer |= state.Remaining > 90;
                    if (state.CountingDown == active) return;
                }
                await Task.Delay(attempt < 4 ? 250 : attempt < 20 ? 500 : 1000, wait.Token);
            }
        }

        internal async Task CheckAsync(CancellationToken token)
        {
            var state = await ReadForPlanAsync(PlanRead.FailSafe, router.ReadFailSafeAsync(token));
            if (!state.CountingDown || mode == TransferProtection.Temporary && state.Remaining > 300)
                throw NoProtection();
            // При длинном отсчёте оставляем запас на команду и чтение running-config.
            // Не пытаемся продлить короткий таймер сразу после его запуска.
            longTimer |= state.Remaining > 90;
            if (state.Remaining > (longTimer ? 90 : 50)) return;
            // Продлеваем таймер только между проверенными шагами, пока есть связь с устройством.
            try { await Command(KeepTimer, token); }
            catch (RouterException ex) when (ex.CommandFailure?.Issue == CommandIssue.InvalidStatus)
            {
                // keep-alive может ответить без сообщения. Доказательством служит рост счётчика.
            }
            if ((await ReadForPlanAsync(PlanRead.FailSafe, router.ReadFailSafeAsync(token))).Remaining <= Math.Max(30, state.Remaining))
                throw NoProtection();
        }

        internal async Task VerifyAccessAsync(Func<string, bool> matches, CancellationToken token)
        {
            await CheckAsync(token);
            await FreshConnection(matches, true, token);
        }

        internal async Task CommitAsync(Func<string, bool> matches, CancellationToken token, bool afterTransferSave = false)
        {
            try
            {
                await router.VerifyTransferSnapshotsAsync(original, matches, token, afterTransferSave);
            }
            catch (RouterException error) when (afterTransferSave && router.RemoteManagement && !token.IsCancellationRequested &&
                error is { Kind: RouterError.Timeout, ReadStep: PlanRead.Running })
            {
                // Только повторное чтение. Не продлеваем таймер и не повторяем save.
                // Резервируем время на startup, running, проверку таймера и commit.
                var required = router.RunningTimeout.TotalSeconds + 3 * router.timeout.TotalSeconds + 5;
                var state = await ReadForPlanAsync(PlanRead.FailSafe, router.ReadFailSafeAsync(token));
                if (!state.CountingDown || state.Remaining <= required ||
                    mode == TransferProtection.Temporary && state.Remaining > 300) throw;
                using var fresh = router.freshConnection!();
                if (fresh == router || fresh.baseAddress != router.baseAddress) throw NoProtection();
                fresh.RemoteManagement = true;
                await fresh.VerifyTransferSnapshotsAsync(original, matches, token, afterTransferSave: true);
                var checkedTimer = await ReadForPlanAsync(PlanRead.FailSafe, fresh.ReadFailSafeAsync(token));
                router.VerifyCommitTimer(checkedTimer, mode);
                await ConfirmAsync(token);
                return;
            }
            await CheckAsync(token);
            await ConfirmAsync(token);
        }

        internal async Task ConfirmAsync(CancellationToken token)
        {
            await Command(CommitTimer, token);
            await WaitForTimer(false, token);
        }

        internal async Task FinishAsync(Func<string, bool> matches, CancellationToken token)
        {
            if (mode != TransferProtection.Temporary) return;
            if (!matches(await router.RefreshStartupConfigurationAsync(token)) ||
                !matches(await router.ReadCurrentConfigurationAsync(token)) ||
                await router.ReadFailSafeAsync(token) != new FailSafeState(true, 0)) throw NoProtection();
            await Command(DisableTimer, token);
            if (await router.ReadFailSafeAsync(token) != new FailSafeState(false, 0)) throw NoProtection();
        }

        // Используем только после доказанного возврата исходных правил. При потере связи
        // или чужом изменении не подтверждаем новые настройки и не гасим отсчёт.
        internal async Task RestoredAsync(bool resumed = false)
        {
            // Как и возврат маршрутов, завершение восстановления не зависит от отмены
            // исходного плана. Каждая команда и каждое чтение имеют свой тайм-аут.
            if (!requested && !enabledHere && !resumed)
            {
                // Потеря ответа на включение не даёт права выключить чужой таймер.
                // Оставляем запись журнала, если исходный режим не подтверждён.
                if (enableSent && await router.ReadFailSafeAsync(CancellationToken.None) != new FailSafeState(false, 0))
                    throw NoProtection();
                return;
            }
            if (requested || resumed) await CommitAsync(original.Matches, CancellationToken.None);
            await FinishAsync(original.Matches, CancellationToken.None);
        }
    }
}
