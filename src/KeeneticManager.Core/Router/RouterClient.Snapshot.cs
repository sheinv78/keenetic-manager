namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    // В интерфейс передаём только известный этап, тип ошибки и код HTTP.
    private static async Task<T> ReadForPlanAsync<T>(PlanRead step, Task<T> read)
    {
        try { return await read; }
        catch (RouterException error)
        {
            error.ReadStep ??= step;
            throw;
        }
    }

    internal async Task<RouteDraft> ReadLiveDraftAsync(string saved, CancellationToken token, bool requireRunning = false)
    {
        try
        {
            var running = await ReadCurrentConfigurationAsync(token);
            if (!string.IsNullOrWhiteSpace(running) && !running.Contains('\0'))
                return RouteDraft.FromRouter(baseAddress, saved, running);
            if (requireRunning) throw new RouterException(RouterError.InvalidResponse, "Missing running configuration.");
        }
        catch (RouterException ex) when (!requireRunning && ex.Kind != RouterError.AuthenticationFailed)
        {
            // Сохраняем просмотр на прошивках без show running-config. Перед записью чтение обязательно.
        }
        return new RouteDraft(baseAddress, saved);
    }

    internal async Task<RouteDraft> RecheckClientRowsAsync(RouteDraft first, CancellationToken token)
    {
        if (RemoteManagement || first.Address != baseAddress || !first.HasExtraClientRows) return first;
        // Запись устройства могла появиться между двумя чтениями. Проверяем ещё одну
        // пару целиком, не исключая строки клиентов из сравнения и не выполняя save.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            var saved = await RefreshStartupConfigurationAsync(token);
            return await ReadLiveDraftAsync(saved, token, requireRunning: true);
        }
        catch (RouterException ex) when (ex.Kind is not (RouterError.AuthenticationFailed or RouterError.AccessDenied))
        {
            token.ThrowIfCancellationRequested();
            return first;
        }
    }

    // Проверка из окна плана не открывает журнал и не выполняет команды, даже для отмены импорта.
    internal async Task CheckPlanSnapshotAsync(RouteDraft draft, CancellationToken token)
    {
        if (draft.Address != baseAddress || draft.PlanCount == 0 || !await applyLock.WaitAsync(0, token))
            throw new RouterException(RouterError.InvalidResponse, "The plan cannot be checked in this session.");
        try
        {
            // Сверка плана может проверить подготовительный шаг, но не подтверждает
            // его и не снимает блокировку записи в самом плане.
            if (draft.CanPrepareClientSave && SupportsClientSave)
                await ReadClientSaveInputsAsync(draft, token);
            else
            {
                var expected = new ConfigurationState(draft.Baseline, draft.Transfer is { Dns.Count: > 0 });
                await VerifySnapshotAsync(draft, expected, token);
            }
            if (RemoteManagement && draft.Transfer is { } transfer)
            {
                // Только GET. Не запускаем ping, временный маршрут или таймер.
                await ReadTransferInputsAsync(transfer, draft.Changes, token);
                if (await ReadForPlanAsync(PlanRead.FailSafe, PlanTransferProtectionAsync(token)) != transfer.Protection)
                    throw NoProtection();
            }
        }
        finally { applyLock.Release(); }
    }

    private async Task<string> VerifySnapshotAsync(RouteDraft draft, ConfigurationState expected, CancellationToken token)
    {
        RouterException Conflict(string configuration, SnapshotConflict reason, ConfigurationState before, ConfigurationState after) =>
            draft.Import is { Pending: null } profile && profile.AlreadyConfigured(configuration)
                ? Changed(conflict: SnapshotConflict.DuplicateTunnel)
                : Changed(conflict: reason, difference: before.DescribeDifference(after));

        var savedText = await ReadForPlanAsync(PlanRead.Startup, RefreshStartupConfigurationAsync(token));
        var saved = new ConfigurationState(savedText, expected.Bindings != null);
        var stored = draft.SavedBaseline == draft.Baseline ? expected : new ConfigurationState(draft.SavedBaseline, expected.Bindings != null);
        if (!stored.Matches(saved)) throw Conflict(savedText, SnapshotConflict.SavedChanged, stored, saved);
        var runningText = await ReadForPlanAsync(PlanRead.Running, ReadCurrentConfigurationAsync(token));
        if (draft.InitialDifference != null)
        {
            var live = new ConfigurationState(runningText, expected.Bindings != null);
            if (!expected.Matches(live)) throw Conflict(runningText, SnapshotConflict.UnsavedChanges, expected, live);
            throw Changed(conflict: SnapshotConflict.InitialDifference, difference: draft.InitialDifference);
        }
        if (draft.DiscardImport is { } cancel)
        {
            if (PendingTunnel.Detect(cancel.Operation, cancel.JournalSteps, draft.Baseline, runningText) != cancel)
                throw Changed();
        }
        else if (draft.Import is { Pending: { } pending } existing)
        {
            if (!existing.MatchesPending(pending, runningText, expected)) throw Changed();
        }
        else
        {
            var running = new ConfigurationState(runningText, expected.Bindings != null);
            if (!expected.Matches(running)) throw Conflict(runningText, SnapshotConflict.UnsavedChanges, expected, running);
            // Стабильное различие ответов само по себе не доказывает эквивалентность настроек.
            if (!saved.Matches(running))
                throw Conflict(runningText, SnapshotConflict.InitialDifference, saved, running);
        }
        return runningText;
    }

    internal sealed partial class ConfigurationState
    {
        // При добавлении ip global Keenetic может исключить новый выход из существующих
        // политик. Сравниваем копию без этих строк, сам снимок и журнал оставляем целиком.
        internal bool MatchesImportRemainder(string text, string? newGlobal, out ConfigurationState actual,
            out int exclusions)
        {
            actual = new(text);
            exclusions = 0;
            if (Matches(actual)) return true;
            if (newGlobal == null || other.Any(line => line.Contains(newGlobal, StringComparison.OrdinalIgnoreCase) &&
                line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Any(word => word.Trim('"').Equals(newGlobal, StringComparison.OrdinalIgnoreCase)))) return false;

            var exclusion = $"    no permit global {newGlobal}";
            var policies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var filtered = new System.Text.StringBuilder(text.Length);
            bool inPolicy = false;
            using var reader = new StringReader(text);
            while (reader.ReadLine() is { } line)
            {
                var command = line.TrimEnd();
                if (command.Length > 0 && !command.StartsWith("    ", StringComparison.Ordinal))
                {
                    inPolicy = NamedSection(command, "ip policy ");
                    if (inPolicy && !policies.Add(command)) return false;
                }
                if (inPolicy && command == exclusion)
                {
                    // Всего один явный запрет на политику, без параметров и вложенных команд.
                    inPolicy = false;
                    exclusions++;
                    continue;
                }
                filtered.AppendLine(line);
            }
            return exclusions > 0 && Matches(filtered.ToString());
        }

        // В исключение попадают только позиции и известные названия команд. Параметры, имена
        // пользователей, сетей и интерфейсов, комментарии и неизвестные команды остаются в снимке.
        private static readonly string[] KnownCommands =
        [
            "ip dhcp client", "ip dhcp pool", "ip dhcp host", "ip name-server", "ip name-servers", "ip address", "ip global", "ip route",
            "ip policy", "permit global", "ip hotspot", "ip nat", "ipv6 name-server", "ipv6 address", "ipv6 route", "ipv6 subnet",
            "dns-proxy", "object-group fqdn", "route object-group", "wireguard peer", "wireguard private-key",
            "wireguard asc", "wireguard", "allow-ips", "endpoint", "keepalive-interval", "security-level",
            "mobile apn", "mobile name-servers", "mobile no name-servers", "mobile", "ipcp", "openvpn", "ipsec",
            "ipv6", "ip", "interface", "include",
            "exclude", "bind", "policy", "role", "rename", "description", "hostname", "system", "user", "password",
            "known host", "isolate-private", "ntce filter", "dyndns", "ndns", "ntp", "ppe",
            "access-list", "mws", "upnp", "service", "ssid", "down", "up", "exit", "!"
        ];

        internal static string CommandLabel(string line)
        {
            var text = line.TrimStart();
            bool negative = text.StartsWith("no ", StringComparison.Ordinal);
            if (negative) text = text[3..];
            if (text.StartsWith("interface ", StringComparison.Ordinal))
            {
                var name = text.AsSpan(10);
                int slash = name.IndexOf('/');
                if (slash >= 0) name = name[..slash];
                name = name.TrimEnd("0123456789");
                if (name is "UsbQmi" or "UsbLte" or "UsbModem" or "Mobile" or "Lte" or "Wireguard" or
                    "Bridge" or "GigabitEthernet" or "FastEthernet" or "PPPoE" or "OpenVPN" or "WifiMaster")
                    return "interface " + name.ToString();
            }
            var label = RolePrefix(text)?.TrimEnd() ?? KnownCommands.FirstOrDefault(command => text == command ||
                text.StartsWith(command + " ", StringComparison.Ordinal)) ?? "…";
            return negative ? "no " + label : label;
        }

        private SnapshotLocation Location(int index, ConfigurationState source, int? sectionIndex = null)
        {
            int section = sectionIndex ?? index;
            while (section > 0 && char.IsWhiteSpace(other[section][0])) section--;
            var command = CommandLabel(other[index]);
            if (section != index) command = CommandLabel(other[section]) + " › " + command;
            // Повторный разбор DNS получает строки без комментариев и глобальных маршрутов.
            int position = source == this ? index : lineNumbers[index] - 1;
            int? number = position < source.other.Count && source.other[position] == other[index]
                ? source.lineNumbers[position] : null;
            return new(number, command);
        }

        // Поясняем расхождение, не ослабляя сравнение и не передавая исходные строки в интерфейс.
        private static SnapshotDetail ExplainDifference(string before, string after)
        {
            static bool PolicyTarget(string text) => text.StartsWith("permit global ", StringComparison.Ordinal) &&
                text.Length > "permit global ".Length && !text.AsSpan("permit global ".Length).ContainsAny(' ', '\t');

            if (before == after) return SnapshotDetail.None;
            var left = before.TrimStart();
            var right = after.TrimStart();
            if (left == right) return SnapshotDetail.Indentation;
            if (left.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .SequenceEqual(right.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))) return SnapshotDetail.Spacing;
            if (RolePrefix(left) is { } first && RolePrefix(right) is { } second)
            {
                if (first != second) return SnapshotDetail.PortRole;
            }
            else if (!(left.StartsWith("bind ", StringComparison.Ordinal) && right.StartsWith("bind ", StringComparison.Ordinal)) &&
                     !(PolicyTarget(left) && PolicyTarget(right)))
                return SnapshotDetail.None;
            return left.Equals(right, StringComparison.OrdinalIgnoreCase) ? SnapshotDetail.LetterCase : SnapshotDetail.InterfaceReference;
        }

        internal SnapshotDifference DescribeDifference(ConfigurationState actual, SnapshotGroup? routeGroup = null)
        {
            static SnapshotDifference Group(string label) => new(new(null, label), new(null, label));
            if (!SameBindings(actual)) return Group("dns-proxy route object-group");
            var left = this;
            var right = actual;
            if (SeparateDnsBindings() is { } saved && actual.SeparateDnsBindings() is { } running)
            {
                if (!saved.SameBindings(running)) return Group("dns-proxy route object-group");
                left = saved;
                right = running;
            }
            var before = ResolveInterfaces(left.other).ToArray();
            var after = ResolveInterfaces(right.other).ToArray();
            int start = 0, end = Math.Min(before.Length, after.Length);
            while (start < end && before[start] == after[start]) start++;
            if (start == before.Length && start == after.Length)
                return routeGroup == null ? Group("ip route") :
                    new(routeGroup.SavedLine is int oldLine ? new(oldLine, "ip route") : null,
                        routeGroup.RunningLine is int newLine ? new(newLine, "ip route") : null);
            // При одиночной вставке или удалении не помечаем соседнюю неизменённую команду.
            int tail = 0;
            while (tail < end - start && before[^(tail + 1)] == after[^(tail + 1)]) tail++;
            var oldLocation = start < before.Length - tail ? left.Location(start, this) : null;
            var newLocation = start < after.Length - tail ? right.Location(start, actual) : null;
            return new(oldLocation, newLocation, oldLocation != null && newLocation != null
                ? ExplainDifference(left.other[start], right.other[start]) : SnapshotDetail.None);
        }
    }
}
