using System.Security.Cryptography;
using System.Text;
using KeeneticManager.Core.Router;
using Microsoft.Data.Sqlite;

namespace KeeneticManager.Desktop;

internal sealed record PendingSave(Uri Address, string Original, string Target);

internal sealed record ApplyReview(string Message, string? Id = null, string[]? Commands = null, string? Snapshot = null,
    PendingTunnel? Tunnel = null, bool Batched = false, RouterClient.RouteContinuation? Resume = null,
    TransferProtection Protection = TransferProtection.None, bool CheckTimer = false,
    SnapshotDifference? Difference = null, RouterError? ReadError = null, PendingSave? Confirmation = null,
    FailSafeIssue? TimerIssue = null)
{
    internal bool Blocks => Message is not ("JournalOriginal" or "JournalSaved" or "JournalClosed" or
        "JournalFirmwareInstalled" or "JournalFileApplied");
}

// Одно незавершённое применение на адрес, в том числе при смене имени пользователя.
// Эксклюзивная блокировка SQLite живёт до закрытия соединения и снимается системой при аварии.
internal sealed class ApplyJournal : IDisposable
{
    private readonly SqliteConnection database;
    private string id = Guid.NewGuid().ToString("N");
    private bool dnsTransfer;
    private string? saveTarget;
    private const string TemporaryTimer = "vpn-timer:temporary";
    private const string ExistingTimer = "vpn-timer:existing";
    private const string RequestedCommit = "vpn-commit-requested";
    private const string TunnelSwitch = "vpn-switch";
    private const string ClientSave = "client-save";
    private const string StartupFile = "startup-replacement";
    private const string Firmware = "firmware:";

    internal static string FileFor(string settings, Uri address)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(address.GetLeftPart(UriPartial.Authority)));
        return Path.Combine(settings + ".operations", Convert.ToHexString(key) + ".db");
    }

    internal static bool StorageFailure(Exception ex) => ex is SqliteException or IOException or
        UnauthorizedAccessException or InvalidDataException or CryptographicException;

    internal enum PendingKind { None, FirmwareUpdate, Other }

    internal static bool HasPending(string path) => ReadPendingKind(path) != PendingKind.None;

    // До входа показываем только тип операции. Запись создаётся перед отправкой
    // запроса и сама по себе не подтверждает, что роутер его принял.
    internal static PendingKind ReadPendingKind(string path)
    {
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
                DefaultTimeout = 1, Cache = SqliteCacheMode.Private
            }.ToString());
            connection.Open();
            using var query = connection.CreateCommand();
            query.CommandText = "PRAGMA trusted_schema=OFF; SELECT instr(steps, $firmware) = 1 FROM pending WHERE slot=1";
            query.Parameters.AddWithValue("$firmware", Firmware);
            return query.ExecuteScalar() switch
            {
                null => PendingKind.None,
                1L => PendingKind.FirmwareUpdate,
                _ => PendingKind.Other
            };
        }
        catch (Exception ex) when (StorageFailure(ex)) { return PendingKind.None; }
    }

    internal ApplyJournal(string path)
    {
        PrivateFile.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) PrivateFile.Create(path).Dispose();
        database = new(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 1, Cache = SqliteCacheMode.Private
        }.ToString());
        try
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "PRAGMA locking_mode=EXCLUSIVE; PRAGMA synchronous=FULL; PRAGMA trusted_schema=OFF;";
            command.ExecuteNonQuery();
            using var tx = database.BeginTransaction();
            command.Transaction = tx;
            command.CommandText = "PRAGMA user_version";
            var version = (long)command.ExecuteScalar()!;
            if (version == 0)
            {
                command.CommandText = """
                    CREATE TABLE pending (
                        slot INTEGER PRIMARY KEY CHECK(slot = 1),
                        id TEXT NOT NULL, original TEXT NOT NULL, steps TEXT NOT NULL, saving TEXT
                    );
                    PRAGMA user_version=1;
                    """;
                command.ExecuteNonQuery();
            }
            else if (version != 1) throw new InvalidDataException("Unknown apply journal version.");
            tx.Commit();
        }
        catch { database.Dispose(); throw; }
    }

    public void Dispose() => database.Dispose();

    internal void EnsureNoPending()
    {
        using var check = database.CreateCommand();
        check.CommandText = "SELECT 1 FROM pending WHERE slot=1";
        if (check.ExecuteScalar() != null) throw JournalError();
    }

    // В журнал попадают только отпечатки конфигураций и номер версии. Не строим
    // обратные команды по промежуточному состоянию при перезагрузке устройства.
    internal void BeginMaintenance(string original, string? replacement, RouterFirmware? update)
    {
        if ((replacement == null) == (update == null)) throw JournalError();
        BeginSnapshot(original, replacement, update == null ? StartupFile : Firmware + update.Available, true);
    }

    internal void BeginClientSave(RouteDraft draft)
    {
        if (draft.Address == null || !draft.CanSaveClientRegistration) throw JournalError();
        BeginSnapshot(draft.SavedBaseline, draft.Baseline, ClientSave, false);
    }

    internal void FinishClientSave() => Finish(id, ClientSave);

    // Оба отпечатка и тип операции записываются одним запросом до отправки команды.
    private void BeginSnapshot(string original, string? replacement, string steps, bool separateBindings)
    {
        using var insert = database.CreateCommand();
        insert.CommandText = "INSERT INTO pending(slot,id,original,steps,saving) VALUES(1,$id,$original,$steps,$target)";
        insert.Parameters.AddWithValue("$id", id);
        insert.Parameters.AddWithValue("$original", new RouterClient.ConfigurationState(original, separateBindings).Fingerprint());
        insert.Parameters.AddWithValue("$steps", steps);
        insert.Parameters.AddWithValue("$target", replacement == null ? DBNull.Value :
            new RouterClient.ConfigurationState(replacement, separateBindings).Fingerprint());
        insert.ExecuteNonQuery();
    }

    internal void Begin(RouteDraft draft)
    {
        dnsTransfer = draft.Transfer is { Dns.Count: > 0 };
        var original = new RouterClient.ConfigurationState(draft.SavedBaseline, dnsTransfer).Fingerprint();
        if (draft.PendingImport is { } pending)
        {
            // Под эксклюзивной блокировкой проверяем, что операция по-прежнему ждёт сохранения.
            using var check = database.CreateCommand();
            check.CommandText = "SELECT 1 FROM pending WHERE slot=1 AND id=$id AND original=$original AND steps=$steps AND saving IS NULL";
            check.Parameters.AddWithValue("$steps", pending.JournalSteps);
            check.Parameters.AddWithValue("$id", pending.Operation);
            check.Parameters.AddWithValue("$original", original);
            if (check.ExecuteScalar() == null) throw new InvalidDataException("Pending tunnel operation changed.");
            id = pending.Operation;
            return;
        }
        using var insert = database.CreateCommand();
        insert.CommandText = "INSERT INTO pending(slot,id,original,steps) VALUES(1,$id,$original,$steps)";
        insert.Parameters.AddWithValue("$id", id);
        insert.Parameters.AddWithValue("$original", original);
        var prefix = draft.Protection switch
        {
            TransferProtection.Temporary => TemporaryTimer + "\n",
            TransferProtection.Existing => ExistingTimer + "\n",
            _ => ""
        };
        insert.Parameters.AddWithValue("$steps", draft.Import is { } import ? PendingTunnel.ImportTag(import) :
            draft.TunnelState != null ? TunnelSwitch :
            prefix + string.Join('\n', RouterClient.RouteStepHashes(draft)));
        insert.ExecuteNonQuery();
    }

    internal void Saving(string target)
    {
        using var update = database.CreateCommand();
        update.CommandText = "UPDATE pending SET saving=$target WHERE id=$id";
        update.Parameters.AddWithValue("$id", id);
        var fingerprint = new RouterClient.ConfigurationState(target, dnsTransfer).Fingerprint();
        update.Parameters.AddWithValue("$target", fingerprint);
        if (update.ExecuteNonQuery() != 1) throw new InvalidDataException("Missing pending operation.");
        saveTarget = fingerprint;
    }

    private void Finish(string operation, string? expectedSteps = null)
    {
        using var clear = database.CreateCommand();
        clear.CommandText = "DELETE FROM pending WHERE id=$id";
        if (expectedSteps != null)
        {
            clear.CommandText += " AND steps=$steps";
            clear.Parameters.AddWithValue("$steps", expectedSteps);
        }
        clear.Parameters.AddWithValue("$id", operation);
        if (clear.ExecuteNonQuery() != 1) throw new InvalidDataException("Pending operation changed.");
    }

    // Устанавливаем отметку до отправки. Даже если процесс завершится между
    // командой и ответом, следующий запуск сможет только сверить результат.
    private void MarkCommit(string operation, string target)
    {
        using var update = database.CreateCommand();
        update.CommandText = """
            UPDATE pending SET steps=steps || char(10) || $marker
            WHERE slot=1 AND id=$id AND saving=$target AND instr(steps, $marker)=0
            """;
        update.Parameters.AddWithValue("$marker", RequestedCommit);
        update.Parameters.AddWithValue("$id", operation);
        update.Parameters.AddWithValue("$target", target);
        if (update.ExecuteNonQuery() != 1) throw JournalError();
    }

    private void BeforeCommand(string command)
    {
        // Отдельное подтверждение таймера после возврата исходных настроек
        // не относится к сохранению переноса.
        if (command != RouterClient.CommitTimer || saveTarget == null) return;
        try { MarkCommit(id, saveTarget); }
        catch (Exception ex) when (StorageFailure(ex)) { throw JournalError(); }
    }

    internal static async Task<string> ApplyAsync(string path, RouterClient client, RouteDraft draft,
        Action<string> progress, CancellationToken token, Action<TransferProgress>? transferProgress = null,
        Action<string>? readback = null, Action<TunnelStage>? tunnelProgress = null)
    {
        try
        {
            using var journal = new ApplyJournal(path);
            journal.Begin(draft);
            bool started = false;
            try
            {
                var saved = await client.ApplyRoutesAsync(draft, command =>
                {
                    journal.BeforeCommand(command);
                    started = true;
                    progress(command);
                }, token, target =>
                {
                    try { journal.Saving(target); }
                    catch (Exception ex) when (StorageFailure(ex)) { throw JournalError(); }
                }, transferProgress, readback, tunnelProgress);
                journal.Finish(journal.id);
                return saved;
            }
            catch (RouterException ex) when ((!started && draft.PendingImport == null) || ex.Kind is RouterError.RoutesRestored or
                RouterError.ResolverRestored or RouterError.TransferRestored or RouterError.ZoneRestored or
                RouterError.DnsRoutesRestored or RouterError.TunnelRemovalRestored)
            {
                journal.Finish(journal.id);
                throw;
            }
        }
        catch (Exception ex) when (StorageFailure(ex)) { throw JournalError(); }
    }

    private static RouterException JournalError() => new(RouterError.JournalUnavailable, "Cannot update the apply journal.");

    internal async Task<ApplyReview?> InspectAsync(RouterClient client, string saved,
        CancellationToken token, ApplyReview? approved = null, Action<int>? verified = null,
        bool resume = false, Action<RouteDraft>? readback = null)
    {
        using var query = database.CreateCommand();
        query.CommandText = "SELECT id,original,steps,saving FROM pending WHERE slot=1";
        string operation, original, steps;
        string? saving;
        using (var row = query.ExecuteReader())
        {
            if (!row.Read()) return null;
            operation = row.GetString(0);
            original = row.GetString(1);
            steps = row.GetString(2);
            saving = row.IsDBNull(3) ? null : row.GetString(3);
        }
        var hashes = steps.Split('\n');
        var protection = hashes[0] switch
        {
            TemporaryTimer => TransferProtection.Temporary,
            ExistingTimer => TransferProtection.Existing,
            _ => TransferProtection.None
        };
        var commitRequested = hashes[^1] == RequestedCommit;
        if (commitRequested) hashes = hashes[..^1];
        var dns = RouterClient.IsDnsTransferJournal(hashes);
        var guardedTransfer = protection != TransferProtection.None && hashes.Skip(1).Any(h => h.Length > 0);
        if (approved?.Confirmation is { } confirmation)
        {
            if (approved.Message != "JournalAwaitingCommit" || approved.Id != operation || commitRequested || resume ||
                !guardedTransfer || protection != approved.Protection || confirmation.Address != client.Address ||
                saving == null || saving != confirmation.Target || original != confirmation.Original || saving == original)
                return new("JournalCommitChanged");
            var baseline = new RouterClient.ConfigurationState(saved, dns);
            if (baseline.Fingerprint() != approved.Snapshot) return new("JournalCommitChanged");
            bool submitted = false;
            try
            {
                var confirmed = await client.ConfirmPendingSaveAsync(baseline, saving, dns, protection, () =>
                {
                    MarkCommit(operation, saving);
                    submitted = true;
                }, token);
                Finish(operation);
                readback?.Invoke(confirmed);
                return new("JournalSaved", CheckTimer: protection == TransferProtection.Temporary);
            }
            catch (RouterException error) when (error.Kind != RouterError.AuthenticationFailed)
            {
                return new(submitted ? "JournalCommitUnconfirmed" : "JournalCommitChanged", ReadError: error.Kind,
                    TimerIssue: error.FailSafeIssue);
            }
        }
        var running = await client.ReadCurrentConfigurationAsync(token);
        var timer = default(FailSafeState);
        if (protection != TransferProtection.None)
        {
            if (client.Address.Scheme != Uri.UriSchemeHttps) return new("JournalConflict");
            hashes = hashes[1..];
            timer = await client.ReadFailSafeAsync(token);
            if (protection == TransferProtection.Temporary && timer.Remaining > 300) return new("JournalConflict");
        }
        bool firmware = steps.StartsWith(Firmware, StringComparison.Ordinal);
        bool maintenance = firmware || steps == StartupFile;
        var state = new RouterClient.ConfigurationState(saved, maintenance || dns);
        // Снимок окна мог устареть до получения блокировки, в том числе во время сохранения в другом окне.
        if (!state.Matches(await client.RefreshStartupConfigurationAsync(token)))
            return new("JournalReadFailed", ReadError: RouterError.StateMismatch);
        var fingerprint = state.Fingerprint();
        if (maintenance)
        {
            if (firmware && !await client.FirmwareIdleAsync(token)) return new("JournalFirmwareBusy");
            if ((await client.ReadFailSafeAsync(token)).CountingDown) return new("FailSafePending");
            if (!state.Matches(running))
            {
                if (!firmware && fingerprint == saving &&
                    new RouterClient.ConfigurationState(running, true).Fingerprint() == original)
                    return new("JournalFilePending");
                return new("JournalConflict");
            }
            var message = firmware
                ? (await client.ReadFirmwareVersionAsync(token) == steps[Firmware.Length..] ? "JournalFirmwareInstalled" : null)
                : (fingerprint == saving ? "JournalFileApplied" : null);
            if (message == null)
            {
                if (approved?.Id != operation || approved.Snapshot != fingerprint)
                    return new(firmware ? "JournalFirmwarePending" : "JournalFileUnconfirmed", operation, Snapshot: fingerprint);
                message = "JournalClosed";
            }
            Finish(operation);
            readback?.Invoke(RouteDraft.FromRouter(client.Address, saved, running));
            return new(message);
        }
        var same = state.Matches(running);
        if (steps == ClientSave)
        {
            if (saving == null || saving == original) return new("JournalReadFailed");
            var guard = await client.ReadFailSafeAsync(token);
            if (guard.CountingDown) return new("FailSafePending");
            if (guard.Enabled) return new("JournalReadFailed", ReadError: RouterError.FailSafeUnavailable);
            if (!same)
            {
                var live = new RouterClient.ConfigurationState(running);
                if (fingerprint != original || live.Fingerprint() != saving)
                    return new("JournalSaveUnconfirmed", Difference: state.DescribeDifference(live));
                // Сохранилась исходная пара. Возвращаем расхождение в окно для нового
                // решения пользователя, без повторного save или попытки отката.
                var snapshot = RouteDraft.FromRouter(client.Address, saved, running);
                Finish(operation, ClientSave);
                readback?.Invoke(snapshot);
                return null;
            }
        }
        if (timer.CountingDown && saving != null && (same || fingerprint == original) &&
            new RouterClient.ConfigurationState(running, dns).Fingerprint() == saving)
        {
            // Даже когда startup уже отражает план, активный отсчёт ещё не
            // подтверждает сохранение. Переподключение только читает состояние.
            if (commitRequested) return new("JournalCommitUnconfirmed");
            if (!guardedTransfer || saving == original || !client.CanConfirmPendingSave(timer))
                return new("JournalCommitWeb");
            return new("JournalAwaitingCommit", operation, Snapshot: fingerprint, Protection: protection,
                Confirmation: new(client.Address, original, saving));
        }
        if (same)
        {
            if (timer.CountingDown) return new("FailSafePending");
            string message;
            if (fingerprint == original) message = "JournalOriginal";
            // Перед сохранением записан отпечаток running. Запись масок в startup может отличаться.
            else if (fingerprint == saving || saving != null &&
                new RouterClient.ConfigurationState(running, dns).Fingerprint() == saving)
                message = "JournalSaved";
            else if (approved?.Id == operation && approved.Snapshot == fingerprint) message = "JournalClosed";
            else return new("JournalExternal", operation, Snapshot: fingerprint);
            Finish(operation);
            if (approved == null) readback?.Invoke(RouteDraft.FromRouter(client.Address, saved, running));
            return new(message, CheckTimer: protection == TransferProtection.Temporary && timer.Enabled);
        }

        // После отправки save старый startup-config ещё не доказывает, что сохранение не выполняется.
        if (saving != null && steps.StartsWith("wg:", StringComparison.Ordinal))
            return new("JournalTunnelSaving", Difference: state.DescribeDifference(new(running)));
        // В старых журналах переключения не было отдельной метки. После попытки
        // сохранения также не предлагаем отмену импорта или автоматический откат.
        if (steps == TunnelSwitch || steps.Length == 0 && saving != null)
            return new(saving != null ? "JournalSaveUnconfirmed" : "JournalConflict",
                Difference: state.DescribeDifference(new(running)));
        if (saving != null || fingerprint != original || protection != TransferProtection.None && !timer.CountingDown)
            return new("JournalConflict");
        if (steps.Length == 0 || steps.StartsWith("wg:", StringComparison.Ordinal))
        {
            if (PendingTunnel.Detect(operation, steps, saved, running) is { } pending)
                return new("JournalTunnel", Tunnel: pending);
            return new("JournalConflict");
        }
        var (commands, continuation) = client.ReviewRoutes(saved, running, hashes);
        if (commands == null) return new("JournalConflict");
        if (continuation?.Transfer is { } transfer)
        {
            if (protection != TransferProtection.None)
                continuation = new(transfer with { Protection = protection }, continuation.Changes, continuation.Requests);
            else if (client.RemoteManagement) continuation = null;
        }
        if (approved?.Id != operation || approved.Protection != protection ||
            approved.Commands == null || !approved.Commands.SequenceEqual(commands) ||
            resume && (approved.Resume == null || continuation == null ||
                !approved.Resume.Commands.SequenceEqual(continuation.Commands)))
            return new("JournalRollback", operation, commands, Batched: RouterClient.IsBatchJournal(hashes),
                Resume: continuation, Protection: protection);
        if (resume)
        {
            id = operation;
            dnsTransfer = RouterClient.IsDnsTransferJournal(hashes);
            var snapshot = await client.ResumeRoutesAsync(saved, running, continuation!, Saving, verified, token, BeforeCommand);
            Finish(operation);
            readback?.Invoke(snapshot);
            return new("JournalSaved");
        }
        await client.RestoreInterruptedRoutesAsync(saved, running, hashes, approved.Commands, approved.Batched, token,
            verified, protection);
        Finish(operation);
        return new("JournalOriginal");
    }
}
