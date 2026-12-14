using System.Text.Json;

namespace KeeneticManager.Core;

public sealed record HarDomains(IReadOnlyList<DnsObservation> Domains, int Skipped)
{
    public const int MaxBytes = 32 * 1024 * 1024;

    public static async Task<HarDomains> ReadAsync(Stream stream, CancellationToken token)
    {
        var size = stream.CanSeek ? stream.Length - stream.Position : MaxBytes;
        if (size is < 0 or > MaxBytes) throw new InvalidDataException("HAR size limit exceeded.");
        var buffer = new byte[(int)size + 1];
        try
        {
            int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, token);
            if (count == buffer.Length) throw new InvalidDataException("Unexpected HAR size.");
            return await Task.Run(() => Read(buffer.AsMemory(0, count), token), token);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid HAR document.");
        }
        finally { Array.Clear(buffer); }
    }

    private static HarDomains Read(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (data.Span.StartsWith("\uFEFF"u8)) data = data[3..];
        using var document = JsonDocument.Parse(data);
        if (!TryField(document.RootElement, "log", out var log) ||
            !TryField(log, "entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Missing HAR entries.");

        var counts = new Dictionary<string, int>();
        int skipped = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            // Не обходим заголовки, cookies, перенаправления и тела ответов в поисках дополнительных адресов.
            if (!TryField(entry, "request", out var request) || !TryField(request, "url", out var url) ||
                url.ValueKind != JsonValueKind.String || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var address) ||
                address.Scheme is not ("http" or "https" or "ws" or "wss") ||
                address.HostNameType != UriHostNameType.Dns || address.IsLoopback)
            {
                skipped++;
                continue;
            }
            try
            {
                var domain = CustomServiceSnapshot.Normalize(address.IdnHost);
                counts[domain] = counts.GetValueOrDefault(domain) + 1;
            }
            catch (Exception ex) when (ex is InvalidDataException or UriFormatException) { skipped++; }
        }
        var domains = counts.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new DnsObservation(pair.Key, pair.Value, 0)).ToArray();
        return new(domains, skipped);
    }

    private static bool TryField(JsonElement item, string name, out JsonElement value)
    {
        value = default;
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out value);
    }
}
