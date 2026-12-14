using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed record ActiveRoute(string Network, string Exit, string Gateway, int? Metric)
{
    public string DisplayExit => RouterText.ForDisplay(Exit);
    public string DisplayGateway => RouterText.ForDisplay(Gateway);
}

public sealed partial class RouterClient
{
    public async Task<IReadOnlyList<ActiveRoute>> ReadActiveRoutesAsync(CancellationToken cancellationToken = default)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestTimeout.CancelAfter(timeout);
        var token = requestTimeout.Token;
        try
        {
            using var response = await client.GetAsync(new Uri(baseAddress, "/rci/show/ip/route"), token)
                .ConfigureAwait(false);
            EnsureSuccess(response);
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw InvalidRouteTable();

            var routes = new List<ActiveRoute>(document.RootElement.GetArrayLength());
            foreach (var row in document.RootElement.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object)
                    throw InvalidRouteTable();
                var destination = ReadRouteText(row, "destination");
                routes.Add(new ActiveRoute(ReadActiveNetwork(destination, ReadRouteText(row, "mask")),
                    ReadRouteText(row, "interface"), ReadRouteText(row, "gateway"), ReadRouteMetric(row)));
            }
            return routes;
        }
        catch (JsonException)
        {
            throw InvalidRouteTable();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw TransportError(exception);
        }
    }

    private static string ReadActiveNetwork(string destination, string mask)
    {
        if (destination == "default")
            return "0.0.0.0/0";

        if (!destination.Contains('/'))
        {
            var prefix = 32;
            if (mask.Length > 0)
            {
                if (!IPAddress.TryParse(mask, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
                    throw InvalidRouteTable();
                var bits = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
                prefix = BitOperations.LeadingZeroCount(~bits);
                if (prefix != BitOperations.PopCount(bits))
                    throw InvalidRouteTable();
            }
            destination = $"{destination}/{prefix}";
        }
        if (!IPNetwork.TryParse(destination, out var network) ||
            network.BaseAddress.AddressFamily != AddressFamily.InterNetwork)
            throw InvalidRouteTable();
        return network.ToString();
    }

    private static string ReadRouteText(JsonElement row, string property)
    {
        if (!row.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
            return string.Empty;
        return RouterText.ReadString(value);
    }

    private static int? ReadRouteMetric(JsonElement row)
    {
        if (!row.TryGetProperty("metric", out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var metric) ||
            value.ValueKind == JsonValueKind.String && int.TryParse(RouterText.ReadString(value), NumberStyles.None,
                CultureInfo.InvariantCulture, out metric))
            return metric;
        throw InvalidRouteTable();
    }

    private static RouterException InvalidRouteTable() =>
        new(RouterError.InvalidResponse, "The router returned an unexpected IPv4 routing table format.");
}
