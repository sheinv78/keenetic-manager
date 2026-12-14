using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Core;

public sealed record RouterDnsSnapshot(DnsQueryLog Queries, long LastId, string LastDigest);

public sealed partial class DnsQueryLog
{
    private static string Digest(JsonElement entry) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.GetRawText())));

    internal static RouterDnsSnapshot FromRouter(JsonElement log, RouterDnsSnapshot? after, CancellationToken token)
    {
        var rows = new SortedDictionary<long, JsonElement>();
        foreach (var item in log.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (!long.TryParse(item.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                item.Value.ValueKind != JsonValueKind.Object || !rows.TryAdd(id, item.Value))
                throw new RouterException(RouterError.InvalidResponse, "Invalid system log entry.");
        }

        // Если граница исчезла после ротации или перезапуска, сравнение было бы неполным.
        if (after is { LastId: >= 0 } && (!rows.TryGetValue(after.LastId, out var anchor) ||
            Digest(anchor) != after.LastDigest))
            throw new RouterException(RouterError.StateMismatch, "The earlier log boundary is no longer available.");

        var result = new DnsQueryLog();
        var pending = new Dictionary<string, (string Domain, string Time, long Id)>();
        foreach (var (id, entry) in rows)
        {
            token.ThrowIfCancellationRequested();
            if (after != null && id <= after.LastId) continue;
            var ident = Field(entry, "ident");
            if (ident is not ("ndnproxy" or "dnsmasq")) continue;
            if (!entry.TryGetProperty("message", out var message)) continue;
            var text = message.ValueKind == JsonValueKind.String ? message.GetString() : Field(message, "message");
            if (string.IsNullOrWhiteSpace(text) || text.Length > 4096) continue;
            text = text.Trim();
            if (ident == "dnsmasq")
            {
                if (text.StartsWith("query[", StringComparison.Ordinal) && !result.Add(text, router: true)) result.Skipped++;
                continue;
            }

            // Домен и источник ndnproxy связываем только по одному идентификатору в пределах одной секунды.
            if (text.Length < 8 || text[0] != '[' || text[5] != ']' || text[6] != ' ' ||
                !ushort.TryParse(text.AsSpan(1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))
                continue;
            var key = text[1..5];
            var body = text[7..];
            var time = Field(entry, "timestamp");
            if (body.StartsWith("domain '", StringComparison.Ordinal))
            {
                if (pending.Remove(key)) result.Skipped++;
                if (body.Length > 10 && body.EndsWith("'.", StringComparison.Ordinal) && !string.IsNullOrEmpty(time))
                    pending[key] = (body[8..^2], time, id);
                else result.Skipped++;
            }
            else if (pending.Remove(key, out var pair))
            {
                var parts = body.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
                if (time != pair.Time || id - pair.Id > 16 || parts.Length != 4 || parts[0] != "from" ||
                    parts[2] != "to" ||
                    pair.Domain.TrimEnd('.').EndsWith(".arpa", StringComparison.OrdinalIgnoreCase) ||
                    !result.AddQuery(parts[1], pair.Domain, router: true))
                    result.Skipped++;
            }
        }
        result.Skipped += pending.Count;
        if (rows.Count == 0) return new(result, -1, "");
        var last = rows.Last();
        return new(result, last.Key, Digest(last.Value));
    }

    private static string? Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
