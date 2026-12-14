using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    private readonly SemaphoreSlim tunnelProbeLock = new(1, 1);
    public async Task<bool> IsProbeRoutedThroughAsync(WireGuardTunnel tunnel, IPAddress host, CancellationToken token)
    {
        var routes = await ReadActiveRoutesAsync(token).ConfigureAwait(false);
        int longest = -1;
        bool matches = false;
        foreach (var route in routes)
        {
            var network = IPNetwork.Parse(route.Network);
            if (network.PrefixLength < longest || !network.Contains(host)) continue;
            bool usesTunnel = string.Equals(route.Exit, tunnel.Name, StringComparison.OrdinalIgnoreCase);
            matches = network.PrefixLength > longest ? usesTunnel : matches && usesTunnel;
            longest = network.PrefixLength;
        }
        return matches;
    }

    public async Task<bool> ProbeTunnelAsync(WireGuardTunnel tunnel, IPAddress host, CancellationToken token)
    {
        if (host.AddressFamily != AddressFamily.InterNetwork || !tunnel.Covers(new IPNetwork(host, 32)))
            throw new ArgumentException("The probe requires an IPv4 address covered by the tunnel.");
        var uri = new Uri(baseAddress, "/rci/tools/ping");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        await tunnelProbeLock.WaitAsync(token).ConfigureAwait(false);
        deadline.CancelAfter(timeout);
        bool first = true, received = false;
        bool polling = false;
        try
        {
            while (true)
            {
                using var response = first
                    ? await client.PostAsJsonAsync(uri, new Dictionary<string, object>
                        { ["host"] = host.ToString(), ["source-interface"] = tunnel.Name, ["count"] = 2 }, deadline.Token)
                    : await client.GetAsync(uri, deadline.Token);
                EnsureSuccess(response);
                using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(deadline.Token);
                if (result?.RootElement.ValueKind != JsonValueKind.Object || result.RootElement.TryGetProperty("status", out _))
                    throw new RouterException(RouterError.InvalidResponse, "Unexpected tunnel probe response.");
                var root = result.RootElement;
                if (root.TryGetProperty("message", out var lines))
                {
                    if (lines.ValueKind != JsonValueKind.Array)
                        throw new RouterException(RouterError.InvalidResponse, "Unexpected tunnel probe output.");
                    foreach (var line in lines.EnumerateArray())
                    {
                        if (line.ValueKind != JsonValueKind.String) continue;
                        var message = RouterText.ReadString(line);
                        if (message.Contains($" bytes from {host}:", StringComparison.OrdinalIgnoreCase) &&
                            (message.Contains("icmp_req=") || message.Contains("icmp_seq="))) received = true;
                    }
                }
                polling = root.TryGetProperty("continued", out var continued) && continued.ValueKind == JsonValueKind.True;
                if (!polling)
                    return received;
                first = false;
                await Task.Delay(200, deadline.Token);
            }
        }
        catch (JsonException)
        {
            throw new RouterException(RouterError.InvalidResponse, "Unexpected tunnel probe response.");
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw TransportError(ex);
        }
        finally
        {
            try
            {
                if (polling)
                {
                    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var response = await client.DeleteAsync(uri, stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException) { }
            finally { tunnelProbeLock.Release(); }
        }
    }
}
