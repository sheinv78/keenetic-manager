using System.Security.Cryptography;
using System.Text;
using KeeneticManager.Core.Router;
using Microsoft.Data.Sqlite;

namespace KeeneticManager.Desktop;

internal sealed record ApplyReview(string Message, string? Id = null, string[]? Commands = null, string? Snapshot = null,
    PendingTunnel? Tunnel = null, bool Batched = false)
{
    internal bool Blocks => Message is not ("JournalOriginal" or "JournalSaved" or "JournalClosed");
}

// Одно незавершённое применение на адрес, в том числе при смене имени пользователя.
// Эксклюзивная блокировка SQLite живёт до закрытия соединения и снимается системой при аварии.
internal sealed class ApplyJournal : IDisposable
{
    private readonly SqliteConnection database;
    private string id = Guid.NewGuid().ToString("N");
    private bool dnsTransfer;

    internal static string FileFor(string settings, Uri address)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(address.GetLeftPart(UriPartial.Authority)));
        return Path.Combine(settings + ".operations", Convert.ToHexString(key) + ".db");
    }

    internal static bool StorageFailure(Exception ex) => ex is SqliteException or IOException or
        UnauthorizedAccessException or InvalidDataException or CryptographicException;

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
        insert.Parameters.AddWithValue("$steps", draft.Import is { } import ? PendingTunnel.ImportTag(import) :
            string.Join('\n', RouterClient.RouteStepHashes(draft)));
        insert.ExecuteNonQuery();
    }

    internal void Saving(string target)
    {
        using var update = database.CreateCommand();
        update.CommandText = "UPDATE pending SET saving=$target WHERE id=$id";
        update.Parameters.AddWithValue("$id", id);
        update.Parameters.AddWithValue("$target", new RouterClient.ConfigurationState(target, dnsTransfer).Fingerprint());
        if (update.ExecuteNonQuery() != 1) throw new InvalidDataException("Missing pending operation.");
    }

    private void Finish(string operation)
    {
        using var clear = database.CreateCommand();
        clear.CommandText = "DELETE FROM pending WHERE id=$id";
        clear.Parameters.AddWithValue("$id", operation);
        if (clear.ExecuteNonQuery() != 1) throw new InvalidDataException("Pending operation changed.");
    }

    internal static async Task<string> ApplyAsync(string path, RouterClient client, RouteDraft draft,
        Action<string> progress, CancellationToken token, Action<TransferProgress>? transferProgress = null,
        Action<string>? readback = null)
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
                    started = true;
                    progress(command);
                }, token, target =>
                {
                    try { journal.Saving(target); }
                    catch (Exception ex) when (StorageFailure(ex)) { throw JournalError(); }
                }, transferProgress, readback);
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
        CancellationToken token, ApplyReview? approved = null, Action<int>? verified = null)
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
        var running = await client.ReadCurrentConfigurationAsync(token);
        var hashes = steps.Split('\n');
        var state = new RouterClient.ConfigurationState(saved, RouterClient.IsDnsTransferJournal(hashes));
        // Снимок окна мог устареть до получения блокировки, в том числе во время сохранения в другом окне.
        if (!state.Matches(await client.RefreshStartupConfigurationAsync(token))) return new("JournalReadFailed");
        var fingerprint = state.Fingerprint();
        if (state.Matches(running))
        {
            string message;
            if (fingerprint == original) message = "JournalOriginal";
            // Перед сохранением записан отпечаток running. Запись масок в startup может отличаться.
            else if (fingerprint == saving || saving != null &&
                new RouterClient.ConfigurationState(running, RouterClient.IsDnsTransferJournal(hashes)).Fingerprint() == saving)
                message = "JournalSaved";
            else if (approved?.Id == operation && approved.Snapshot == fingerprint) message = "JournalClosed";
            else return new("JournalExternal", operation, Snapshot: fingerprint);
            Finish(operation);
            return new(message);
        }

        // После отправки save старый startup-config ещё не доказывает, что сохранение не выполняется.
        if (saving != null || fingerprint != original) return new("JournalConflict");
        if (steps.Length == 0 || steps.StartsWith("wg:", StringComparison.Ordinal))
        {
            if (PendingTunnel.Detect(operation, steps, saved, running) is { } pending)
                return new("JournalTunnel", Tunnel: pending);
            return new("JournalConflict");
        }
        var commands = RouterClient.PreviewInterruptedRoutes(saved, running, hashes);
        if (commands == null) return new("JournalConflict");
        if (approved?.Id != operation || approved.Commands == null || !approved.Commands.SequenceEqual(commands))
            return new("JournalRollback", operation, commands, Batched: RouterClient.IsBatchJournal(hashes));
        await client.RestoreInterruptedRoutesAsync(saved, running, hashes, approved.Commands, approved.Batched, token, verified);
        Finish(operation);
        return new("JournalOriginal");
    }
}
