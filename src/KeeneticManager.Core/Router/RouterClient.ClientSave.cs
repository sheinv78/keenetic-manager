using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    // В уже открытом сеансе локальный роутер не обязательно является шлюзом
    // по умолчанию. Для удалённой записи нужна отдельная проверка по HTTPS.
    internal bool SupportsClientSave => RemoteManagement
        ? baseAddress.Scheme == Uri.UriSchemeHttps && freshConnection != null
        : HasPrivateIPv4Address || baseAddress.Scheme == Uri.UriSchemeHttps;

    internal sealed partial class ConfigurationState
    {
        // Доказываем, что исходный снимок получается удалением ровно одной регистрации
        // и только её привязок. Весь остальной текст проверяем штатным сравнением.
        internal bool OnlyNewClient(string saved, string running, IReadOnlyList<SnapshotGroup> groups, out string? suffix)
        {
            suffix = null;
            var hosts = groups.FirstOrDefault(g => g.Command == "known host");
            if (hosts is not { SavedOnly: 0, RunningOnly: 1, RunningLine: int row }) return false;
            var lines = running.ReplaceLineEndings("\n").Split('\n');
            if (row <= 0 || row > lines.Length) return false;
            var entry = lines[row - 1].TrimEnd();
            if (!entry.StartsWith("known host ", StringComparison.Ordinal)) return false;
            const string address = @"(?:^|\s)((?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2})(?=\s|$)";
            var fields = Regex.Matches(entry, address);
            if (fields.Count != 1) return false;
            var mac = fields[0].Groups[1].Value;
            if (saved.Contains(mac, StringComparison.OrdinalIgnoreCase)) return false;

            var clientRows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var remainder = new StringBuilder(running.Length);
            bool hotspot = false;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd();
                if (line.Length > 0 && !char.IsWhiteSpace(line[0])) hotspot = line == "ip hotspot";
                if (i == row - 1) continue;
                if (!line.Contains(mac, StringComparison.OrdinalIgnoreCase))
                {
                    remainder.AppendLine(lines[i]);
                    continue;
                }
                if (!hotspot || !line.StartsWith("    host " + mac + " ", StringComparison.OrdinalIgnoreCase) ||
                    Regex.Count(line, address) != 1 || !clientRows.Add(line)) return false;
            }
            if (clientRows.Count + 1 != groups.Sum(g => g.RunningOnly) || !Matches(remainder.ToString())) return false;
            suffix = mac[^5..];
            return true;
        }
    }

    private async Task CheckClientSaveProtectionAsync(CancellationToken token)
    {
        var protection = await ReadForPlanAsync(PlanRead.FailSafe, ReadFailSafeAsync(token));
        if (protection != new FailSafeState(false, 0)) throw NoProtection();
    }

    private async Task<(RouteDraft Fresh, ConfigurationState Original, ConfigurationState Expected)>
        ReadClientSaveInputsAsync(RouteDraft draft, CancellationToken token)
    {
        var saved = await ReadForPlanAsync(PlanRead.Startup, RefreshStartupConfigurationAsync(token));
        var running = await ReadForPlanAsync(PlanRead.Running, ReadCurrentConfigurationAsync(token));
        var withDns = draft.Transfer is { Dns.Count: > 0 };
        var expected = new ConfigurationState(draft.Baseline, withDns);
        var original = new ConfigurationState(draft.SavedBaseline, withDns);
        if (!expected.Matches(running))
            throw Changed(read: PlanRead.Running, conflict: SnapshotConflict.UnsavedChanges,
                difference: expected.DescribeDifference(new(running, withDns)));
        var fresh = RouteDraft.FromRouter(baseAddress, saved, running);
        // Если роутер уже сохранил именно этот снимок, повторный save не нужен.
        if (fresh.InitialDifference == null && expected.Matches(saved))
        {
            var state = await ReadForPlanAsync(PlanRead.FailSafe, ReadFailSafeAsync(token));
            if (state.CountingDown)
                throw new RouterException(RouterError.FailSafePending, "A countdown is active.");
            return (fresh, original, expected);
        }
        if (!original.Matches(saved) || !fresh.CanSaveClientRegistration)
            throw Changed(read: PlanRead.Startup, conflict: SnapshotConflict.SavedChanged,
                difference: original.DescribeDifference(new(saved, withDns)));
        await CheckClientSaveProtectionAsync(token);
        return (fresh, original, expected);
    }

    internal async Task<RouteDraft> SaveClientRegistrationAsync(RouteDraft draft, Action<string> backup,
        Action submitting, CancellationToken token)
    {
        if (draft.Address != baseAddress || !draft.CanSaveClientRegistration || !SupportsClientSave ||
            !await applyLock.WaitAsync(0, token)) throw Changed();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (!RemoteManagement) deadline.CancelAfter(timeout);
            var (fresh, original, expected) = await ReadClientSaveInputsAsync(draft, deadline.Token);
            if (fresh.InitialDifference == null) return fresh;
            deadline.Token.ThrowIfCancellationRequested();
            backup(fresh.SavedBaseline);
            // Резервное копирование может занять время. Не сохраняем правки,
            // появившиеся в другом сеансе с момента подтверждения.
            if (RemoteManagement)
            {
                var other = freshConnection!();
                if (ReferenceEquals(other, this)) throw NoProtection();
                using var independent = other;
                if (independent.Address != baseAddress) throw NoProtection();
                independent.RemoteManagement = true;
                await independent.VerifyTransferSnapshotsAsync(original, expected.Matches, deadline.Token);
                await independent.CheckClientSaveProtectionAsync(deadline.Token);
            }
            await VerifyTransferSnapshotsAsync(original, expected.Matches, deadline.Token);
            await CheckClientSaveProtectionAsync(deadline.Token);
            if (!draft.CanSaveClientRegistration || !SupportsClientSave) throw Changed();
            deadline.Token.ThrowIfCancellationRequested();
            if (RemoteManagement) deadline.CancelAfter(timeout);
            submitting();
            var result = await SaveAndVerifyAsync(original, expected.Matches, deadline);
            if (RemoteManagement) deadline.CancelAfter(timeout);
            await CheckClientSaveProtectionAsync(deadline.Token);
            var confirmed = RouteDraft.FromRouter(baseAddress, result.Saved, result.Running);
            if (confirmed.InitialDifference != null) throw Changed();
            return confirmed;
        }
        catch (JsonException) { throw new RouterException(RouterError.InvalidResponse, "Invalid response."); }
        catch (Exception ex) when (ex is HttpRequestException or DecoderFallbackException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
        finally { applyLock.Release(); }
    }
}
