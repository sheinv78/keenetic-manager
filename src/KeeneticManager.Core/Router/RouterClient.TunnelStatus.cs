using System.Net;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

internal readonly record struct TunnelStatus(bool? Online, bool IndependentPath);

public sealed partial class RouterClient
{
    internal async Task<TunnelStatus> ReadTunnelStatusAsync(string source, string target, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await ReadAsync("/rci/show/interface", deadline.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return default;
            EnsureSuccess(response);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: deadline.Token).ConfigureAwait(false);
            return ReadTunnelStatus(document.RootElement, source, target);
        }
        catch (JsonException)
        {
            throw new RouterException(RouterError.InvalidResponse, "Invalid interface status.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw TransportError(ex);
        }
    }

    private static TunnelStatus ReadTunnelStatus(JsonElement interfaces, string source, string target)
    {
        static JsonElement Field(JsonElement node, string key) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;
        static string? Text(JsonElement node, string key) =>
            Field(node, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

        var item = Field(interfaces, target);
        if (Text(item, "id") != target || Text(item, "type") != "Wireguard") return default;
        var wg = Field(item, "wireguard");
        var connected = Text(item, "connected");
        var state = Text(item, "state");
        var link = Text(item, "link");
        var status = Text(wg, "status");
        if (connected == "no" || state == "down" || link == "down" || status == "down") return new(false, false);

        // Включённый интерфейс сам по себе не подтверждает связь с удалённым пиром.
        var peers = Field(wg, "peer");
        if (peers.ValueKind != JsonValueKind.Array) return default;
        bool confirmed = connected == "yes" && state == "up" && link == "up" && status == "up";
        bool active = false, independent = true;
        foreach (var peer in peers.EnumerateArray())
        {
            if (Field(peer, "enabled").ValueKind == JsonValueKind.False) continue;
            active = true;
            var online = Field(peer, "online").ValueKind;
            if (online == JsonValueKind.False) return new(false, false);
            confirmed &= online == JsonValueKind.True;
            var via = Text(peer, "via");
            independent &= via != null && RouteDraft.IsInterface(via) &&
                !via.Equals(source, StringComparison.OrdinalIgnoreCase) && !via.Equals(target, StringComparison.OrdinalIgnoreCase);
        }
        return active ? new(confirmed ? true : null, independent) : new(false, false);
    }
}
