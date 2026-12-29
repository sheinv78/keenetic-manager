using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    // Возвращаем именно скачанный текст, не представление running-config из RCI.
    internal async Task<string> VerifiedStartupAsync(RouteDraft draft, CancellationToken token) =>
        (await VerifiedStartupPairAsync(draft, token)).Saved;

    private async Task<(string Saved, string Running)> VerifiedStartupPairAsync(RouteDraft draft, CancellationToken token)
    {
        if (draft.Address != baseAddress || draft.InitialDifference != null) throw Changed();
        var dns = draft.Transfer is { Dns.Count: > 0 };
        var stored = new ConfigurationState(draft.SavedBaseline, dns);
        var saved = await ReadForPlanAsync(PlanRead.Startup, RefreshStartupConfigurationAsync(token));
        if (!stored.Matches(saved)) throw Changed(read: PlanRead.Startup);
        var running = await ReadForPlanAsync(PlanRead.Running, ReadCurrentConfigurationAsync(token));
        if (!stored.Matches(running) || !new ConfigurationState(draft.Baseline, dns).Matches(running))
            throw Changed(read: PlanRead.Running);
        var timer = await ReadForPlanAsync(PlanRead.FailSafe, ReadFailSafeAsync(token));
        if (timer.CountingDown) throw new RouterException(RouterError.FailSafePending, "A countdown is active.");
        if (draft.Transfer is { } transfer && timer.Enabled != (transfer.Protection == TransferProtection.Existing))
            throw NoProtection();
        return (saved, running);
    }

    // Нельзя повторно отправлять ни файл, ни reboot. Возврат true означает лишь приём
    // запроса на перезагрузку. Сверка после загрузки устройства проходит через журнал.
    internal async Task<bool> ReplaceStartupAsync(RouteDraft draft, Action<string> backup,
        Action<string, string> uploading, CancellationToken token)
    {
        if (!RemoteManagement || baseAddress.Scheme != Uri.UriSchemeHttps || freshConnection == null ||
            draft.Address != baseAddress || draft.Transfer is not { ReplaceStartup: true, TemporaryRoute: null } transfer ||
            transfer.Protection is not (TransferProtection.Existing or TransferProtection.Temporary) ||
            !await applyLock.WaitAsync(0, token)) throw Changed();
        try
        {
            var changes = draft.Changes.ToArray();
            var inputs = await ReadTransferInputsAsync(transfer, changes, token);
            if (inputs.Probe)
            {
                var tunnel = draft.Tunnels.Single(t => t.Name == transfer.Target);
                if (!await IsProbeRoutedThroughAsync(tunnel, transfer.ProbeHost!, token) ||
                    !await ProbeTunnelAsync(tunnel, transfer.ProbeHost!, token))
                    throw new RouterException(RouterError.TunnelUnavailable, "Destination did not pass the probe.");
            }
            using var fresh = freshConnection();
            if (fresh == this || fresh.Address != baseAddress) throw NoProtection();
            fresh.RemoteManagement = true;
            var (saved, originalRunning) = await fresh.VerifiedStartupPairAsync(draft, token);
            var updated = draft.BuildTransferStartup(saved);
            var bytes = new UTF8Encoding(false, true).GetBytes(updated);
            if (updated == saved || bytes.Length > MaxConfigurationBytes || draft.Transfer != transfer) throw Changed();
            token.ThrowIfCancellationRequested();
            backup(saved);
            token.ThrowIfCancellationRequested();
            var port = await PrepareStartupUploadAsync(bytes.Length, token);
            using (var form = new MultipartFormDataContent())
            {
                form.Add(new StringContent(port), "port");
                using var file = new ByteArrayContent(bytes);
                file.Headers.ContentType = new("text/plain");
                form.Add(file, "Filedata", "startup-config.txt");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(RunningTimeout);
                await form.LoadIntoBufferAsync(deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                uploading(originalRunning, updated);
                using var response = await client.PostAsync(new Uri(baseAddress, "/fui/"), form, deadline.Token);
                EnsureSuccess(response);
            }

            var dns = transfer.Dns.Count > 0;
            var expected = new ConfigurationState(updated, dns);
            var original = new ConfigurationState(saved, dns);
            // Обновление flash может отставать от ответа. Повторяем только GET
            // и только пока роутер возвращает исходный снимок без изменений.
            for (var attempt = 0; ; attempt++)
            {
                var actual = await ReadForPlanAsync(PlanRead.Startup, RefreshStartupConfigurationAsync(token));
                if (expected.Matches(actual)) break;
                if (attempt >= 2 || !original.Matches(actual)) throw Changed(read: PlanRead.Startup);
                await Task.Delay(500, token);
            }
            var running = await ReadForPlanAsync(PlanRead.Running, ReadCurrentConfigurationAsync(token));
            if (expected.Matches(running)) return false;
            if (!original.Matches(running)) throw Changed(read: PlanRead.Running);
            if (await PlanTransferProtectionAsync(token) != transfer.Protection) throw NoProtection();
            // Чтение running-config через KeenDNS может занять десятки секунд.
            // За это время другой сеанс мог заменить файл.
            if (!expected.Matches(await ReadForPlanAsync(PlanRead.Startup, RefreshStartupConfigurationAsync(token))))
                throw Changed(read: PlanRead.Startup);
            using var reboot = CancellationTokenSource.CreateLinkedTokenSource(token);
            reboot.CancelAfter(timeout);
            using var reply = await client.PostAsJsonAsync(new Uri(baseAddress, "/rci/"),
                new { system = new { reboot = new { } } }, reboot.Token);
            EnsureSuccess(reply);
            using var message = await ReadUploadReplyAsync(reply, reboot.Token);
            if (message?.RootElement is not { ValueKind: JsonValueKind.Object } root ||
                !root.TryGetProperty("system", out var system) || system.ValueKind != JsonValueKind.Object ||
                !system.TryGetProperty("reboot", out var accepted) || accepted.ValueKind != JsonValueKind.Object ||
                !accepted.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Array ||
                status.GetArrayLength() == 0 || !status.EnumerateArray().All(item =>
                    item.ValueKind == JsonValueKind.Object && item.TryGetProperty("status", out var type) &&
                    type.ValueKind == JsonValueKind.String && type.ValueEquals("message")))
                throw new RouterException(RouterError.InvalidResponse, "Reboot not confirmed.");
            return true;
        }
        catch (JsonException) { throw new RouterException(RouterError.InvalidResponse, "Invalid upload response."); }
        catch (Exception ex) when (IsRouteFailure(ex) && ex is not RouterException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
        finally { applyLock.Release(); }
    }

    private static async Task<JsonDocument> ReadUploadReplyAsync(HttpResponseMessage response, CancellationToken token) =>
        JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token),
            new JsonDocumentOptions { AllowDuplicateProperties = false });

    private async Task<string> PrepareStartupUploadAsync(int size, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        using var response = await client.PostAsJsonAsync(new Uri(baseAddress, "/rci/"),
            new { put = new { filename = "flash:startup-config", size } }, limit.Token);
        EnsureSuccess(response);
        using var document = await ReadUploadReplyAsync(response, limit.Token);
        // Это идентификатор формы. URL и порт HTTPS остаются прежними.
        if (document?.RootElement is { ValueKind: JsonValueKind.Object } root &&
            root.TryGetProperty("put", out var put) && put.ValueKind == JsonValueKind.Object &&
            put.TryGetProperty("continued", out var more) && more.ValueKind == JsonValueKind.True &&
            put.TryGetProperty("port", out var slot) && slot.ValueKind == JsonValueKind.Object &&
            slot.TryGetProperty("direction", out var direction) && direction.ValueKind == JsonValueKind.String &&
            direction.ValueEquals("in") && slot.TryGetProperty("port", out var number) &&
            number.ValueKind is JsonValueKind.String or JsonValueKind.Number &&
            ushort.TryParse(number.ValueKind == JsonValueKind.String ? RouterText.ReadString(number) : number.GetRawText(),
                NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port > 0)
            return port.ToString(CultureInfo.InvariantCulture);
        throw new RouterException(RouterError.InvalidResponse, "Invalid upload slot.");
    }
}
