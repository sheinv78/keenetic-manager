using System.Net.Http.Json;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    public async Task<RouterDnsSnapshot> ReadDnsLogAsync(RouterDnsSnapshot? after, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            // Однократный запрос системного журнала без изменения уровня диагностики.
            async Task<HttpResponseMessage> ReadLogAsync()
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseAddress, "/rci/show"))
                {
                    Content = JsonContent.Create(new[] { new { log = new { once = true } } })
                };
                return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            }
            using var response = await ReadWithSessionAsync(ReadLogAsync, token).ConfigureAwait(false);
            EnsureSuccess(response);
            if (response.Content.Headers.ContentLength > DnsQueryLog.MaxBytes) throw InvalidLog();
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var bytes = new byte[DnsQueryLog.MaxBytes + 1];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
            if (count == bytes.Length) throw InvalidLog();
            var data = bytes.AsMemory(0, count);
            if (data.Span.StartsWith("\uFEFF"u8)) data = data[3..];
            using var json = JsonDocument.Parse(data);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 1 ||
                root[0].ValueKind != JsonValueKind.Object || !root[0].TryGetProperty("log", out var log) ||
                log.ValueKind != JsonValueKind.Object)
                throw InvalidLog();
            return DnsQueryLog.FromRouter(log, after, token);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw InvalidLog(); }
        catch (Exception ex) when (ex is IOException or HttpRequestException ||
            ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw TransportError(ex);
        }
    }

    private static RouterException InvalidLog() =>
        new(RouterError.InvalidResponse, "Invalid or oversized log response.");
}
