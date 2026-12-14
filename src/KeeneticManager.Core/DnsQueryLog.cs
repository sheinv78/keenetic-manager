using System.Net;
using System.Net.Sockets;
using System.Text;

namespace KeeneticManager.Core;

public sealed record DnsObservation(string Domain, int Queries, int BackgroundQueries);

public sealed partial class DnsQueryLog
{
    public const int MaxBytes = 8 * 1024 * 1024;
    private readonly Dictionary<string, Dictionary<string, int>> clients = [];
    public IEnumerable<string> Clients => clients.Keys.Order(StringComparer.Ordinal);
    public int Accepted { get; private set; }
    public int Skipped { get; private set; }

    public static async Task<DnsQueryLog> ReadAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[MaxBytes + 1];
        int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: token);
        if (length > MaxBytes) throw new InvalidDataException("DNS log exceeds the size limit.");
        return await Task.Run(() =>
        {
            var log = new DnsQueryLog();
            using var reader = new StringReader(new UTF8Encoding(false, true).GetString(buffer, 0, length).TrimStart('\uFEFF'));
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                line = line.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (line.Length > 4096 || !log.Add(line)) log.Skipped++;
            }
            return log;
        }, token);
    }

    private bool Add(string line, bool router = false)
    {
        string client, name, type;
        int marker = line.IndexOf("query[", StringComparison.Ordinal);
        if (marker >= 0 && (marker == 0 || char.IsWhiteSpace(line[marker - 1])))
        {
            var parts = line[marker..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4 || !parts[0].EndsWith(']') || parts[2] != "from") return false;
            type = parts[0][6..^1];
            name = parts[1];
            client = parts[3];
        }
        else
        {
            // Простой экспорт с колонками адреса клиента, имени и необязательного типа запроса.
            var parts = line.Split(['\t', ',', ';'], StringSplitOptions.TrimEntries);
            if (parts.Length is < 2 or > 3) return false;
            client = parts[0];
            name = parts[1];
            type = parts.Length == 3 ? parts[2] : "A";
        }
        if (type is not ("A" or "AAAA" or "HTTPS" or "1" or "28" or "65")) return false;
        return AddQuery(client, name, router);
    }

    private bool AddQuery(string client, string name, bool router)
    {
        if (!IPAddress.TryParse(client, out var address) ||
            router && (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) ||
            address.AddressFamily == AddressFamily.InterNetwork && address.ToString() != client ||
            client.Contains('%')) return false;
        try { name = CustomServiceSnapshot.Normalize(name); }
        catch (InvalidDataException) { return false; }
        client = address.ToString();
        if (!clients.TryGetValue(client, out var counts)) clients.Add(client, counts = []);
        counts[name] = counts.GetValueOrDefault(name) + 1;
        Accepted++;
        return true;
    }

    internal DnsQueryLog ForClient(string client)
    {
        var result = new DnsQueryLog();
        if (clients.TryGetValue(client, out var counts))
        {
            result.clients.Add(client, counts);
            result.Accepted = counts.Values.Sum();
        }
        return result;
    }

    public IReadOnlyList<DnsObservation> Observe(string client, DnsQueryLog? background)
    {
        if (!clients.TryGetValue(client, out var counts)) return [];
        var idle = background?.clients.GetValueOrDefault(client);
        return counts.Select(pair => new DnsObservation(pair.Key, pair.Value, idle?.GetValueOrDefault(pair.Key) ?? 0))
            .OrderBy(row => row.BackgroundQueries > 0).ThenByDescending(row => row.Queries)
            .ThenBy(row => row.Domain, StringComparer.Ordinal).ToArray();
    }

    public static string AppendDomains(string existing, IEnumerable<string> selected)
    {
        var names = existing.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Concat(selected).Select(CustomServiceSnapshot.Normalize).Distinct().ToArray();
        if (names.Length > CustomServiceSnapshot.MaxDomains) throw new InvalidDataException("Too many domains.");
        return string.Join('\n', names);
    }
}
