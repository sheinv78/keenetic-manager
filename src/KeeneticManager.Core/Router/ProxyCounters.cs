using System.Net;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

internal sealed record ProxyCounters(long Incoming, long Forwarded,
    Dictionary<IPEndPoint, (long Sent, long Received, long Negative)> Servers)
{
    internal IReadOnlyList<string> Endpoints => Array.AsReadOnly(Servers.Keys.Select(server => server.ToString())
        .Order(StringComparer.Ordinal).ToArray());

    private static RouterException Unsupported() =>
        new(RouterError.ResolverUnsupported, "Cannot attribute a DNS answer to one upstream.");

    private static IEnumerable<JsonElement> Items(JsonElement root, string key)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
                foreach (var found in Items(item, key)) yield return found;
        }
        if (root.ValueKind != JsonValueKind.Object) yield break;
        foreach (var field in root.EnumerateObject())
        {
            if (field.Name == key)
            {
                if (field.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var value in field.Value.EnumerateArray()) yield return value;
                }
                else yield return field.Value;
            }
            else foreach (var child in Items(field.Value, key)) yield return child;
        }
    }

    internal static ProxyCounters Read(JsonElement root, IReadOnlyList<EncryptedResolver> expected)
    {
        var tls = Items(root, "server-tls").ToArray();
        var https = Items(root, "server-https").ToArray();
        if (tls.Length + https.Length != expected.Count) throw Unsupported();
        static string Field(JsonElement item, string key)
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var value)) return "";
            return value.ValueKind == JsonValueKind.String ? RouterText.ReadString(value) : value.ToString();
        }
        foreach (var resolver in expected)
        {
            if (resolver.Url != null && https.Count(item => Field(item, "uri") == resolver.Url.AbsoluteUri &&
                Field(item, "format") == "dnsm") != 1) throw Unsupported();
            if (resolver.Server is { } endpoint && tls.Count(item => Field(item, "address") == endpoint.Address.ToString() &&
                Field(item, "port") == endpoint.Port.ToString() && Field(item, "sni") == resolver.Name) != 1) throw Unsupported();
        }

        var stats = Items(root, "proxy-stat").ToArray();
        if (stats.Length == 0 || stats.Any(item => item.ValueKind != JsonValueKind.String)) throw Unsupported();
        var lines = string.Join('\n', stats.Select(RouterText.ReadString)).Split('\n', StringSplitOptions.TrimEntries);
        long Counter(string prefix)
        {
            var matches = lines.Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            return matches.Length == 1 && long.TryParse(matches[0][prefix.Length..], out var number) && number >= 0
                ? number : throw Unsupported();
        }
        var servers = new Dictionary<IPEndPoint, (long, long, long)>();
        bool table = false;
        foreach (var line in lines)
        {
            if (line.Contains("R.Sent") && line.Contains("A.Rcvd") && line.Contains("NX.Rcvd")) { table = true; continue; }
            if (!table || line.Length == 0) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5 || !IPAddress.TryParse(parts[0], out var ip) ||
                !ushort.TryParse(parts[1], out var port) || port == 0 ||
                !long.TryParse(parts[2], out var sent) || sent < 0 ||
                !long.TryParse(parts[3], out var answers) || answers < 0 ||
                !long.TryParse(parts[4], out var negative) || negative < 0 ||
                !servers.TryAdd(new(ip, port), (sent, answers, negative))) throw Unsupported();
        }
        if (!table || servers.Keys.Count(s => IPAddress.IsLoopback(s.Address)) != expected.Count)
            throw Unsupported();
        return new(Counter("Total incoming requests:"), Counter("Proxy requests sent:"), servers);
    }

    internal bool SameSample(ProxyCounters other) =>
        Incoming == other.Incoming && Forwarded == other.Forwarded && Servers.Count == other.Servers.Count &&
        Servers.All(pair => other.Servers.TryGetValue(pair.Key, out var current) && current == pair.Value);

    internal bool HasConcurrentSecureRequests(ProxyCounters after) =>
        after.Incoming - Incoming > 1 && after.Forwarded >= Forwarded && after.Servers.Count == Servers.Count &&
        Servers.All(pair => IPAddress.IsLoopback(pair.Key.Address) &&
            after.Servers.TryGetValue(pair.Key, out var current) && current.Sent >= pair.Value.Sent &&
            current.Received >= pair.Value.Received && current.Negative == pair.Value.Negative);

    internal bool HasCachedAnswer(ProxyCounters after) =>
        after.Incoming - Incoming == 1 && after.Forwarded == Forwarded && after.Servers.Count == Servers.Count &&
        Servers.All(pair => IPAddress.IsLoopback(pair.Key.Address) &&
            after.Servers.TryGetValue(pair.Key, out var current) && current == pair.Value);

    internal bool ConfirmsSingleAnswer(ProxyCounters after, bool allowPlain = false)
    {
        if (after.Incoming - Incoming != 1 || after.Forwarded - Forwarded != 1 ||
            after.Servers.Count != Servers.Count) return false;
        bool confirmed = false;
        foreach (var (server, before) in Servers)
        {
            if (!after.Servers.TryGetValue(server, out var current)) return false;
            if (current == before) continue;
            if (!allowPlain && !IPAddress.IsLoopback(server.Address)) return false;
            if (confirmed || current.Sent - before.Sent != 1 || current.Received - before.Received != 1 ||
                current.Negative != before.Negative) return false;
            confirmed = true;
        }
        return confirmed;
    }
}
