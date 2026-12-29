using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    internal sealed partial class ConfigurationState
    {
        // Различаем повторяющиеся строки. Порядок маршрутов и псевдонимы могут меняться при сохранении.
        internal string Fingerprint()
        {
            using var data = new MemoryStream();
            using var writer = new BinaryWriter(data, Encoding.UTF8, true);
            if (bindings != null)
            {
                writer.Write(bindings.Count);
                foreach (var (id, binding) in bindings.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    writer.Write(id);
                    writer.Write(binding.ToString());
                }
            }
            writer.Write(other.Count);
            // Сохраняем формат отпечатков для незавершённых операций предыдущих версий.
            foreach (var line in ResolveInterfaces(other, normalizeInterfaceCommands: false)) writer.Write(line);
            foreach (var (route, count) in routes.OrderBy(pair => pair.Key.Network, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Parameters, StringComparer.Ordinal))
            {
                writer.Write(route.Network);
                writer.Write(route.Parameters);
                writer.Write(count);
            }
            return Convert.ToHexString(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
        }
    }

    private static string StepHash(TransferStep step) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{(step.Adding ? '+' : '-')}{step.Route.Network}\n{step.Route.Parameters}")));

    private const string BatchPrefix = "vpn-batch:";
    private const string RouteBatchPrefix = "ip-batch:";
    private const string DnsPrefix = "vpn-dns:";
    private const string ProbePrefix = "probe-before-remove:";
    private const string LegacyProbePrefix = "probe:";

    internal static bool IsBatchJournal(string[] hashes) =>
        hashes.Any(h => h.StartsWith(BatchPrefix, StringComparison.Ordinal) || h.StartsWith(RouteBatchPrefix, StringComparison.Ordinal));

    internal static bool IsDnsTransferJournal(string[] hashes) =>
        hashes.Any(h => h.StartsWith(DnsPrefix, StringComparison.Ordinal));

    // Хеш снятия включает исходные auto и reject, хотя в команде удаления их нет.
    private static string DnsHash(DnsTransferStep step) => DnsPrefix +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{(step.Adding ? '+' : '-')}{step.Id}\n{step.Binding}")));

    private static string RouteStepHash(RouteStep step) =>
        step is DnsTransferStep dns ? DnsHash(dns) : StepHash((TransferStep)step);

    internal static IEnumerable<string> RouteStepHashes(RouteDraft draft)
    {
        // До первой правки DNS возможен обычный откат добавленных IPv4-маршрутов.
        // После изменения списка сверка всей конфигурации запретит частичный откат.
        if (draft.DnsRoutes?.Move is { ToDns: false } move)
        {
            foreach (var step in move.Steps) yield return StepHash(step);
            yield break;
        }
        if (draft.Transfer is { } transfer)
        {
            if (transfer.TemporaryRoute is { } temporary) yield return ProbePrefix + StepHash(new(temporary, true));
            // Одна строка на запрос. Старые журналы и одиночные команды сохраняют прежний формат.
            foreach (var request in PlannedRequests(draft))
                yield return transfer.Batched && request[0] is TransferStep
                    ? BatchPrefix + string.Join(',', request.Select(RouteStepHash)) : RouteStepHash(request[0]);
            yield break;
        }
        if (draft.BatchRoutes && draft.CanBatchRoutes)
        {
            foreach (var batch in draft.RouteBatches())
                yield return RouteBatchPrefix + string.Join(',', batch.Select(StepHash));
            yield break;
        }
        foreach (var change in draft.Merge == null ? draft.Changes.SelectMany(c => c.Steps()) : draft.MergeSteps)
        {
            if (!change.IsAddition) yield return StepHash(new(change.Route, false));
            if (change.Result is { } added) yield return StepHash(new(added, true));
        }
    }

    // Из журнала нельзя получить команды. Строим их заново по двум конфигурациям устройства.
    private static Stack<RouteStep>? InterruptedSteps(string saved, string running, string[] hashes)
    {
        if (hashes.Length == 0) return null;
        var before = RouteReport.Read(new StringReader(saved)).Routes;
        var after = RouteReport.Read(new StringReader(running)).Routes;
        static (string, string) Key(StaticRoute r) => (r.Network, r.Parameters);
        var removed = before.ExceptBy(after.Select(Key), Key).Select(route => new TransferStep(route, false));
        var added = after.ExceptBy(before.Select(Key), Key).Select(route => new TransferStep(route, true));
        // Маршрут по умолчанию не бывает шагом плана. Его сверяет итоговый Matches,
        // в том числе когда за одним шлюзом в файле указан rename, а в RCI — имя.
        var differences = removed.Concat(added).Where(step => step.Route.Network != "0.0.0.0/0")
            .ToDictionary(StepHash, step => (RouteStep)step);
        var expected = new ConfigurationState(saved, IsDnsTransferJournal(hashes));
        if (expected.Bindings is { } bindings)
        {
            var current = new ConfigurationState(running, true).Bindings!;
            foreach (var (id, binding) in bindings.Except(current))
            {
                var step = new DnsTransferStep(id, binding, false);
                differences.Add(DnsHash(step), step);
            }
            foreach (var (id, binding) in current.Except(bindings))
            {
                var step = new DnsTransferStep(id, binding, true);
                differences.Add(DnsHash(step), step);
            }
        }
        if (differences.Count == 0) return null;

        // Команда удаления указывает только сеть и выход. Проверяем, что они однозначно задают правило.
        static IEnumerable<(string, string)> Ambiguous(IEnumerable<StaticRoute> routes) =>
            routes.GroupBy(route => (route.Network, route.Fields.Exit)).Where(group => group.Count() > 1)
                .Select(group => group.Key);
        var ambiguous = Ambiguous(before).Concat(Ambiguous(after)).ToHashSet();
        var steps = new Stack<RouteStep>();
        var interfaces = new RouteDraft(null, saved).Interfaces.ToHashSet();
        // Старые планы допускали пробу только до переноса и перед сохранением.
        bool probeBeforeRemoval = hashes[0].StartsWith(ProbePrefix, StringComparison.Ordinal);
        var temporary = probeBeforeRemoval ? hashes[0][ProbePrefix.Length..] :
            hashes[0].StartsWith(LegacyProbePrefix, StringComparison.Ordinal) ? hashes[0][LegacyProbePrefix.Length..] : null;
        bool routesOnly = hashes[0].StartsWith(RouteBatchPrefix, StringComparison.Ordinal);
        if (routesOnly && hashes.Any(line => !line.StartsWith(RouteBatchPrefix, StringComparison.Ordinal))) return null;
        var prefix = routesOnly ? RouteBatchPrefix : BatchPrefix;
        var requests = hashes.Skip(temporary == null ? 0 : 1).Select(line =>
            line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..].Split(',') : [line]).ToArray();
        int limit = routesOnly ? TunnelTransfer.DefaultBatchSize : Math.Max(1, before.Count);
        if (requests.Any(request => request.Length > limit)) return null;
        if (temporary != null && differences.ContainsKey(temporary))
        {
            // Проба выполняется после полного пакета добавлений IPv4 или перед парой команд DNS.
            // Убираем временное правило первым отдельным запросом.
            int remaining = differences.Count - 1, sent = 0;
            while (remaining > 0 && sent < requests.Length) remaining -= requests[sent++].Length;
            bool checkpoint = sent == 0 || sent == requests.Length || probeBeforeRemoval &&
                (requests[sent][0].StartsWith(DnsPrefix, StringComparison.Ordinal) ? sent % 2 == 0 : sent % 2 == 1);
            if (remaining != 0 || !checkpoint) return null;
            requests = [.. requests.Take(sent), [temporary]];
        }
        foreach (var request in requests)
        {
            if (differences.Count == 0) break;
            // Только последний запрос мог выполниться частично. Для одиночных команд
            // по-прежнему требуется точное совпадение с началом последовательности.
            bool partial = false;
            foreach (var hash in request)
            {
                if (!differences.Remove(hash, out var step)) { partial = true; continue; }
                if (step is DnsTransferStep dns)
                {
                    if (!dns.Valid || !interfaces.Contains(dns.Binding.Interface) ||
                        dns.Adding == expected.Bindings!.ContainsKey(dns.Id)) return null;
                }
                else if (step is TransferStep ip)
                {
                    if (!SupportsLiveCommand(ip.Reverse().Command) ||
                        ambiguous.Contains((ip.Route.Network, ip.Route.Fields.Exit)) ||
                        !interfaces.Contains(ip.Route.Fields.Exit) ||
                        ip.Route.Network == "0.0.0.0/0" || ip.Route.Fields.Options is not ("" or "auto" or "auto reject"))
                        return null;
                    if (hash == temporary) step = ip with { IsProbe = true };
                }
                else return null;
                step.Apply(expected);
                steps.Push(step);
            }
            if (partial) break;
        }
        return differences.Count == 0 && expected.Matches(running) ? steps : null;
    }

    internal static string[]? PreviewInterruptedRoutes(string saved, string running, string[] hashes) =>
        InterruptedSteps(saved, running, hashes)?.Select(step => step.Reverse().Command).ToArray();

    internal async Task<string> ReadCurrentConfigurationAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(RunningTimeout);
        try { return await ReadRunningAsync(limit.Token); }
        catch (JsonException) { throw new RouterException(RouterError.UnsupportedProtocol, "Invalid configuration."); }
        catch (Exception ex) when (IsRouteFailure(ex) && ex is not RouterException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
    }

    internal async Task RestoreInterruptedRoutesAsync(string saved, string running, string[] hashes,
        IReadOnlyList<string> approved, bool batched, CancellationToken token, Action<int>? verified = null,
        TransferProtection protection = TransferProtection.None)
    {
        if (!await applyLock.WaitAsync(0, token)) throw Changed();
        try
        {
            var steps = InterruptedSteps(saved, running, hashes);
            if (steps == null || !approved.SequenceEqual(steps.Select(step => step.Reverse().Command))) throw Changed();
            token.ThrowIfCancellationRequested();
            int size = batched && IsBatchJournal(hashes) ? TunnelTransfer.DefaultBatchSize : 1;
            bool dns = IsDnsTransferJournal(hashes);
            var original = new ConfigurationState(saved, dns);
            var guard = protection == TransferProtection.None ? null : new TransferGuard(this, protection, original, null);
            if (guard != null)
                await guard.VerifyAccessAsync(new ConfigurationState(running, dns).Matches, token);
            await RestoreRoutesAsync(steps, false, original, new(running, dns), null, null, verified, size, guard);
            if (guard != null) await guard.RestoredAsync(resumed: true);
        }
        catch (JsonException) { throw new RouterException(RouterError.UnsupportedProtocol, "Invalid configuration."); }
        catch (Exception ex) when (IsRouteFailure(ex) && ex is not RouterException && !token.IsCancellationRequested)
        { throw TransportError(ex); }
        finally { applyLock.Release(); }
    }
}
