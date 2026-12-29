using System.Text.Json;

namespace KeeneticManager.Core.Router;

internal enum FirmwareBlock { None, ChannelUnknown, ChannelMismatch, Version, ComponentChange, ComponentData }

internal sealed record RouterFirmware(string Current, string Available, string Channel, bool Busy, string? Components,
    string OutsideCatalog = "", FirmwareBlock Block = FirmwareBlock.None)
{
    internal bool UpdateAvailable => !Busy && Current != Available;
    internal bool CanInstall => UpdateAvailable && Block == FirmwareBlock.None && !string.IsNullOrEmpty(Components);
    internal int SelectedCount => CountNames(Components);
    internal int OutsideCatalogCount => CountNames(OutsideCatalog);
    private static int CountNames(string? names) => string.IsNullOrEmpty(names) ? 0 : names.Count(c => c == ',') + 1;
}

public sealed partial class RouterClient
{
    // Чтение каталога может занять десятки секунд. Оно не занимает блокировку
    // применения планов, но не должно идти одновременно с установкой прошивки.
    private readonly SemaphoreSlim firmwareLock = new(1, 1);
    private RouterFirmware? checkedFirmware;
    private bool firmwareSubmitted;

    internal async Task<string> ReadFirmwareVersionAsync(CancellationToken token)
    {
        try { return FirmwareField(await FirmwareRequestAsync("/rci/show/version", null, token), "release"); }
        catch (JsonException) { throw InvalidFirmware(); }
    }

    internal async Task<RouterFirmware> CheckFirmwareAsync(CancellationToken token, bool background = false)
    {
        await firmwareLock.WaitAsync(token);
        try
        {
            checkedFirmware = null;
            var offer = await ReadFirmwareOfferAsync(token, background);
            token.ThrowIfCancellationRequested();
            return checkedFirmware = offer;
        }
        catch (JsonException) { throw InvalidFirmware(); }
        finally { firmwareLock.Release(); }
    }

    internal async Task InstallFirmwareAsync(RouterFirmware approved, RouteDraft draft,
        CancellationToken token, Action submitting)
    {
        if (!await applyLock.WaitAsync(0, token)) throw Changed();
        bool acquired = false;
        try
        {
            acquired = await firmwareLock.WaitAsync(0, token);
            if (!acquired) throw Changed();
            if (firmwareSubmitted || !ReferenceEquals(approved, checkedFirmware) || !approved.CanInstall ||
                draft.PlanCount != 0 || draft.Address != baseAddress) throw Changed();
            checkedFirmware = null;
            await VerifiedStartupAsync(draft, token);
            if (approved != await ReadFirmwareOfferAsync(token) || draft.PlanCount != 0) throw Changed();
            token.ThrowIfCancellationRequested();
            submitting();
            firmwareSubmitted = true;
            // Один commit на сеанс. Даже при потере ответа установка уже могла начаться.
            var reply = await FirmwareRequestAsync("/rci/components/commit", new { reason = "manual" }, token);
            if (reply.TryGetProperty("continued", out var pending) && pending.ValueKind is not (JsonValueKind.False or JsonValueKind.True) ||
                !reply.TryGetProperty("status", out var statuses) || statuses.ValueKind != JsonValueKind.Array ||
                statuses.GetArrayLength() == 0 || statuses.EnumerateArray().Any(item =>
                    item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("status", out var state) ||
                    state.ValueKind != JsonValueKind.String || !state.ValueEquals("message")) ||
                !statuses.EnumerateArray().Any(ConfirmsUpdateStart))
                throw new RouterException(RouterError.CommandFailed, "The router did not confirm the update request.");
        }
        catch (JsonException) { throw InvalidFirmware(); }
        finally
        {
            if (acquired) firmwareLock.Release();
            applyLock.Release();
        }
    }

    // Установка — фоновая операция. Само continued:true ещё не подтверждает её запуск.
    private static bool ConfirmsUpdateStart(JsonElement item) =>
        item.TryGetProperty("ident", out var source) && source.ValueKind == JsonValueKind.String &&
        source.ValueEquals("Components::Manager") && item.TryGetProperty("code", out var code) &&
        code.ValueKind is JsonValueKind.String or JsonValueKind.Number && code.ToString() == "24249020";

    internal async Task<bool> FirmwareIdleAsync(CancellationToken token, bool background = false)
    {
        var status = await FirmwareRequestAsync("/rci/show/components/status", null, token, background: background);
        if (!status.TryGetProperty("update", out var update)) throw InvalidFirmware();
        return FirmwareField(update, "state") == "idle";
    }

    private async Task<RouterFirmware> ReadFirmwareOfferAsync(CancellationToken token, bool background = false)
    {
        var stage = PlanRead.FirmwareVersion;
        try
        {
            var version = await FirmwareRequestAsync("/rci/show/version", null, token, background: background);
            var current = FirmwareField(version, "release");
            stage = PlanRead.ComponentStatus;
            if (firmwareSubmitted || !await FirmwareIdleAsync(token, background))
                return new(current, "", "", true, null);

            // Запрос каталога текущего канала не меняет очередь компонентов.
            stage = PlanRead.ComponentList;
            var list = await FirmwareRequestAsync("/rci/components/list", new { }, token, poll: true, background: background);
            return ParseFirmwareOffer(version, current, list);
        }
        catch (RouterException error)
        {
            error.ReadStep ??= stage;
            throw;
        }
    }

    private static RouterFirmware ParseFirmwareOffer(JsonElement version, string current, JsonElement list)
    {
        if (!list.TryGetProperty("firmware", out var firmware)) throw InvalidFirmware();
        var channel = FirmwareField(list, "sandbox");
        var available = FirmwareField(firmware, "version");
        // На части версий local содержит только sandbox. Действующий релиз уже
        // прочитан из show/version. Если оба источника сообщают поле, сверяем их.
        var source = version.TryGetProperty("sandbox", out _) ? FirmwareField(version, "sandbox") : null;
        if (list.TryGetProperty("local", out var local))
        {
            if (local.ValueKind != JsonValueKind.Object) throw InvalidFirmware();
            if (local.TryGetProperty("version", out _) && current != FirmwareField(local, "version")) throw Changed();
            if (local.TryGetProperty("sandbox", out _))
            {
                var localChannel = FirmwareField(local, "sandbox");
                if (source != null && source != localChannel) throw Changed();
                source = localChannel;
            }
        }
        var offer = new RouterFirmware(current, available, channel, false, null);
        if (source == null) return offer with { Block = FirmwareBlock.ChannelUnknown };
        if (source != channel) return offer with { Block = FirmwareBlock.ChannelMismatch };
        if (current == available) return offer;
        if (!IsNewerFirmware(current, available)) return offer with { Block = FirmwareBlock.Version };
        return VerifyComponents(offer, version, list);
    }

    // Устанавливаем только однозначно более новый релиз вида 5.02.C.3.0-0.
    private static bool IsNewerFirmware(string current, string available)
    {
        static int[]? Parts(string release)
        {
            var fields = release.Split('.', '-');
            if (fields.Length != 6 || fields[2] is not ("A" or "B" or "C") ||
                string.Join('.', fields[..5]) + "-" + fields[5] != release) return null;
            var result = new int[6];
            for (int i = 0; i < fields.Length; i++)
                if (i == 2) result[i] = fields[i][0];
                else if (!int.TryParse(fields[i], out result[i])) return null;
            return result;
        }
        return Parts(current) is { } old && Parts(available) is { } next && next.AsSpan().SequenceCompareTo(old) > 0;
    }

    private static RouterFirmware VerifyComponents(RouterFirmware offer, JsonElement version, JsonElement list)
    {
        var unknown = offer with { Block = FirmwareBlock.ComponentData };
        if (!list.TryGetProperty("component", out var components)) return unknown;
        HashSet<string>? reported = null;
        if (version.TryGetProperty("ndw", out var ndw) && ndw.ValueKind == JsonValueKind.Object &&
            ndw.TryGetProperty("components", out var names))
        {
            if (names.ValueKind != JsonValueKind.String) return unknown;
            reported = new(StringComparer.Ordinal);
            foreach (var name in RouterText.ReadString(names).Split(',', StringSplitOptions.TrimEntries))
                if (name.Length == 0 || !reported.Add(name)) return unknown;
        }
        var installed = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        bool allQueueFlagsPresent = true;
        bool Add(string name, JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object || !seen.Add(name) || name.Length == 0 ||
                name.Trim() != name || name.Contains(',')) return false;
            if (item.TryGetProperty("installed", out var package))
            {
                if (package.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(RouterText.ReadString(package))) return false;
                installed.Add(name);
            }
            if (!item.TryGetProperty("queued", out var queued))
            {
                allQueueFlagsPresent = false;
                return !installed.Contains(name) && reported?.Contains(name) != true;
            }
            if (queued.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            if (queued.GetBoolean()) selected.Add(name);
            return true;
        }
        if (components.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in components.EnumerateObject())
                if (!Add(item.Name, item.Value)) return unknown;
        }
        else if (components.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in components.EnumerateArray())
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var id) ||
                    id.ValueKind != JsonValueKind.String || !Add(RouterText.ReadString(id), item)) return unknown;
        }
        else return unknown;

        if (installed.Count > 0 && !installed.SetEquals(selected))
            return offer with { Block = FirmwareBlock.ComponentChange };
        if (!selected.Contains("base") || installed.Count == 0 && reported == null) return unknown;

        // show/version может перечислять и то, для чего в каталоге нет выбора.
        // Отличаем отсутствие строки от явного queued:false. Для исключения нужны
        // независимая сверка installed и явный выбор для каждой строки каталога.
        string outside = "";
        if (reported != null)
        {
            if (!selected.SetEquals(reported.Where(seen.Contains))) return unknown;
            if (reported.Count != selected.Count)
            {
                if (installed.Count == 0 || !allQueueFlagsPresent) return unknown;
                outside = string.Join(',', reported.Except(seen).Order(StringComparer.Ordinal));
            }
        }
        // В повторной проверке перед commit сравниваются оба точных набора имён.
        return offer with { Components = string.Join(',', selected.Order(StringComparer.Ordinal)), OutsideCatalog = outside };
    }

    private static string FirmwareField(JsonElement data, string key)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out var value) ||
            value.ValueKind != JsonValueKind.String) throw InvalidFirmware();
        var text = RouterText.ReadString(value);
        return text.Length is > 0 and <= 64 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            ? text : throw InvalidFirmware();
    }

    private static RouterException InvalidFirmware() =>
        new(RouterError.InvalidResponse, "The router returned an invalid firmware response.");

    private async Task<JsonElement> FirmwareRequestAsync(string path, object? body, CancellationToken token,
        bool poll = false, bool background = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(poll ? RunningTimeout : timeout);
        try
        {
            while (true)
            {
                // Отказ в доступе к компонентам при автопроверке не должен запускать
                // повторный вход или завершать рабочий сеанс управления роутером.
                limit.Token.ThrowIfCancellationRequested();
                using var response = body != null
                    ? await PostBufferedJsonAsync(new Uri(baseAddress, path), body, limit.Token)
                    : background ? await client.GetAsync(new Uri(baseAddress, path), limit.Token)
                    : await ReadAsync(path, limit.Token);
                EnsureSuccess(response);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(limit.Token),
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw InvalidFirmware();
                if (path != "/rci/components/commit" && root.TryGetProperty("status", out var statuses))
                {
                    // При получении списка принимаем только служебные сообщения.
                    // Предупреждение и отказ нельзя принимать за результат проверки.
                    if (!poll || statuses.ValueKind != JsonValueKind.Array || statuses.GetArrayLength() == 0 ||
                        statuses.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Object ||
                            !item.TryGetProperty("status", out var state) || state.ValueKind != JsonValueKind.String ||
                            !state.ValueEquals("message"))) throw InvalidFirmware();
                }
                if (!poll || !root.TryGetProperty("continued", out var more) || more.ValueKind == JsonValueKind.False)
                    return root.Clone();
                if (more.ValueKind != JsonValueKind.True) throw InvalidFirmware();
                body = null;
                await Task.Delay(250, limit.Token);
            }
        }
        catch (JsonException) { throw InvalidFirmware(); }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
    }
}
