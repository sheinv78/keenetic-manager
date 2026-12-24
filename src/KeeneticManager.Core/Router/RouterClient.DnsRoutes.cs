using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

internal sealed record DnsAddressEntry(string Domain, IReadOnlyList<string> IPv4, IReadOnlyList<string> IPv6);

internal sealed record DnsListStatus(int? IPv4, int? IPv6, IReadOnlyList<DnsAddressEntry> Entries)
{
    // У глобального списка могут быть одноимённые группы с другим кэшем в политиках клиентов.
    // Без выбора политики показываем только данные политики по умолчанию.
    private static JsonElement ReadGroups(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException();
        if (root.TryGetProperty("group", out var direct)) return direct;
        if (!root.TryGetProperty("policy", out var policies) || policies.ValueKind != JsonValueKind.Array)
            throw new JsonException();

        JsonElement groups = default;
        foreach (var policy in policies.EnumerateArray())
        {
            if (policy.ValueKind != JsonValueKind.Object || !policy.TryGetProperty("policy-name", out var name) ||
                name.ValueKind != JsonValueKind.String) throw new JsonException();
            var id = RouterText.ReadString(name);
            if (!id.Equals("default", StringComparison.OrdinalIgnoreCase) &&
                !id.Equals("system", StringComparison.OrdinalIgnoreCase)) continue;
            if (groups.ValueKind != JsonValueKind.Undefined || !policy.TryGetProperty("group", out groups))
                throw new JsonException();
        }
        return groups;
    }

    internal static Dictionary<string, DnsListStatus> Read(JsonElement root)
    {
        var groups = ReadGroups(root);
        if (groups.ValueKind != JsonValueKind.Array) throw new JsonException();
        var result = new Dictionary<string, DnsListStatus>(StringComparer.Ordinal);
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("group-name", out var key) ||
                key.ValueKind != JsonValueKind.String) throw new JsonException();
            int? Count(string property)
            {
                if (!group.TryGetProperty(property + "-count", out var value) && !group.TryGetProperty(property, out value))
                    return null;
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) && n >= 0 ? n : null;
            }
            if (!result.TryAdd(RouterText.ReadString(key), new(Count("ipv4-addresses"), Count("ipv6-addresses"), ReadEntries(group))))
                throw new JsonException();
        }
        return result;
    }

    private static IReadOnlyList<DnsAddressEntry> ReadEntries(JsonElement group)
    {
        if (!group.TryGetProperty("entry", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        // Одно имя может встречаться в нескольких записях. Общий IP разных доменов
        // сохраняем под каждым из них. Счётчики всего списка берём отдельно у роутера.
        var domains = new Dictionary<string, (List<string> V4, List<string> V6)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in items.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var domain = entry.TryGetProperty("fqdn", out var name) && name.ValueKind == JsonValueKind.String
                ? RouterText.ReadString(name).TrimEnd('.') : "";
            if (!domains.TryGetValue(domain, out var addresses))
                domains[domain] = addresses = ([], []);
            ReadFamily("ipv4", AddressFamily.InterNetwork, addresses.V4);
            ReadFamily("ipv6", AddressFamily.InterNetworkV6, addresses.V6);

            void ReadFamily(string property, AddressFamily family, List<string> output)
            {
                if (!entry.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return;
                foreach (var value in values.EnumerateArray())
                {
                    var field = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("address", out var address)
                        ? address : value;
                    if (field.ValueKind == JsonValueKind.String && IPAddress.TryParse(RouterText.ReadString(field), out var ip) &&
                        ip.AddressFamily == family)
                        output.Add(ip.ToString());
                }
            }
        }
        return domains.Where(d => d.Value.V4.Count > 0 || d.Value.V6.Count > 0)
            .OrderBy(d => d.Key.Length == 0).ThenBy(d => d.Key, StringComparer.OrdinalIgnoreCase)
            .Select(d => new DnsAddressEntry(d.Key, d.Value.V4.Distinct().ToArray(), d.Value.V6.Distinct().ToArray()))
            .ToArray();
    }
}

public sealed partial class RouterClient
{
    internal async Task<Dictionary<string, DnsListStatus>> ReadDnsListsAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await ReadAsync("/rci/show/object-group/fqdn", deadline.Token).ConfigureAwait(false);
            EnsureSuccess(response);
            using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(deadline.Token).ConfigureAwait(false);
            return DnsListStatus.Read(json?.RootElement ?? throw new JsonException());
        }
        catch (JsonException)
        {
            throw new RouterException(RouterError.InvalidResponse, "Unknown FQDN group status.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw TransportError(ex);
        }
    }

    private async Task RestoreDnsRoutesAsync(DnsRoutePlan plan, int sent, ConfigurationState original,
        ConfigurationState beforeDns, Action<string>? executing)
    {
        using var recovery = new CancellationTokenSource(timeout);
        async Task<string> ReadState()
        {
            if (!original.Matches(await DownloadStartupAsync(recovery.Token))) throw Changed();
            return await ReadRunningAsync(recovery.Token);
        }

        // При потере ответа допустимы только состояния до и после последнего шага.
        // Любое постороннее изменение исключает обратную запись.
        var running = await ReadState();
        if (!plan.MatchesProgress(running, sent))
        {
            sent--;
            if (!plan.MatchesProgress(running, sent)) throw Changed();
        }
        if (sent > 0)
        {
            var reverse = plan.Restore(sent);
            int restored = 0;
            foreach (var step in reverse.Steps)
            {
                recovery.CancelAfter(timeout);
                executing?.Invoke(step.Command);
                await ExecuteAsync(step.Command, recovery.Token, dnsRoutes: reverse);
                running = await ReadState();
                if (!reverse.MatchesProgress(running, ++restored)) throw Changed();
            }
        }
        if (!beforeDns.Matches(running)) throw Changed();
    }
}
