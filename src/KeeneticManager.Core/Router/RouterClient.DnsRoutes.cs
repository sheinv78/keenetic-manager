using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

internal sealed record DnsListStatus(int? IPv4, int? IPv6, IReadOnlyList<string> Entries)
{
    internal static Dictionary<string, DnsListStatus> Read(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("group", out var groups)) root = groups;
        if (root.ValueKind != JsonValueKind.Array) throw new JsonException();
        var result = new Dictionary<string, DnsListStatus>(StringComparer.Ordinal);
        foreach (var group in root.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("group-name", out var key) ||
                key.ValueKind != JsonValueKind.String) throw new JsonException();
            int? Count(string property)
            {
                if (!group.TryGetProperty(property + "-count", out var value) && !group.TryGetProperty(property, out value))
                    return null;
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) && n >= 0 ? n : null;
            }
            var entries = new List<string>();
            if (group.TryGetProperty("entry", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in items.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var fqdn = entry.TryGetProperty("fqdn", out var name) && name.ValueKind == JsonValueKind.String ?
                        RouterText.ReadString(name) : "";
                    var addresses = new List<string>();
                    foreach (var family in new[] { "ipv4", "ipv6" })
                    {
                        if (!entry.TryGetProperty(family, out var values) || values.ValueKind != JsonValueKind.Array) continue;
                        foreach (var value in values.EnumerateArray())
                        {
                            var field = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("address", out var address)
                                ? address : value;
                            if (field.ValueKind == JsonValueKind.String && IPAddress.TryParse(RouterText.ReadString(field), out var ip) &&
                                ip.AddressFamily == (family == "ipv4" ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6))
                                addresses.Add(ip.ToString());
                        }
                    }
                    if (addresses.Count > 0) entries.Add((fqdn.Length == 0 ? "" : fqdn + " · ") + string.Join(", ", addresses));
                }
            }
            if (!result.TryAdd(RouterText.ReadString(key), new(Count("ipv4-addresses"), Count("ipv6-addresses"), entries)))
                throw new JsonException();
        }
        return result;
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
            throw new RouterException(RouterError.UnsupportedProtocol, "Unknown FQDN group status.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw TransportError(ex);
        }
    }

    private async Task RestoreDnsRoutesAsync(DnsRoutePlan plan, int sent, ConfigurationState original,
        Action<string>? executing)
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
        if (!original.Matches(running)) throw Changed();
    }
}
