namespace KeeneticManager.Core.Router;

public enum DnsMode { Unknown, Unprotected, Mixed, Strict }

public sealed class DnsStatus
{
    internal DnsStatus(RouteDraft source, ResolverConfiguration config, ProxyCounters proxy, ExternalDnsPlan? external, bool matchesSnapshot)
    {
        Source = source;
        MatchesSnapshot = matchesSnapshot;
        Proxy = proxy;
        Resolvers = config.Resolvers;
        Intercept = config.Intercept;
        Endpoints = proxy.Endpoints;
        PlainCount = proxy.Servers.Count - Resolvers.Count;
        Mode = (Resolvers.Count, PlainCount) switch
        {
            (0, 0) => DnsMode.Unknown,
            (0, _) => DnsMode.Unprotected,
            (_, 0) => DnsMode.Strict,
            _ => DnsMode.Mixed
        };
        Interfaces = external?.Changes.Where(change => change.StaticServer == null)
            .Select(change => change.Interface).Distinct().ToArray() ?? [];
        StaticCount = external?.Changes.Count(change => change.StaticServer != null) ?? 0;
        ProviderInterfaces = Mode == DnsMode.Strict && external?.Changes.All(change => change.StaticServer == null) == true
            ? external.Provider.Select(change => change.Interface).Distinct().ToArray() : [];
        if (matchesSnapshot && external != null && config.SupportsStrict)
        {
            StrictSettingsComplete = Mode == DnsMode.Strict && Intercept && external.Changes.Count == 0;
            CanSwitch = Resolvers.Count == 0 || external.Changes.Count > 0 || !Intercept && PlainCount == 0;
        }
    }

    internal RouteDraft Source { get; }
    internal ProxyCounters Proxy { get; }
    internal IReadOnlyList<string> Endpoints { get; }
    internal IReadOnlyList<EncryptedResolver> Resolvers { get; }
    public IEnumerable<string> Servers => Resolvers.Select(r => $"{r.Protocol} · {r.Label}");
    public IReadOnlyList<string> Interfaces { get; }
    public IReadOnlyList<string> ProviderInterfaces { get; }
    public bool MatchesSnapshot { get; }
    public EncryptedResolver? SuggestedResolver => Resolvers.FirstOrDefault(r =>
        r.Server != null || r.Url is { HostNameType: UriHostNameType.IPv4, AbsolutePath: "/dns-query" });
    public int StaticCount { get; }
    public DnsMode Mode { get; }
    public int PlainCount { get; }
    public bool Intercept { get; }
    public bool CanSwitch { get; }
    public bool StrictSettingsComplete { get; }
    public bool OnlyDisableInterfaceDns => CanSwitch && Mode == DnsMode.Strict && Intercept &&
        StaticCount == 0 && Interfaces.Count > 0;
}

internal sealed record ResolverConfiguration(IReadOnlyList<EncryptedResolver> Resolvers, bool Intercept)
{
    internal bool SupportsStrict => Resolvers.All(r => r.Url == null || r.Url.HostNameType == UriHostNameType.IPv4);

    internal static ResolverConfiguration Read(string baseline)
    {
        static RouterException Unsupported() => new(RouterError.ResolverUnsupported, "Unsupported DNS configuration.");
        var resolvers = new List<EncryptedResolver>();
        bool proxy = false, intercepted = false;
        using var reader = new StringReader(baseline);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!char.IsWhiteSpace(line[0])) proxy = line.TrimEnd() == "dns-proxy";
            var command = line.Trim();
            if (command.StartsWith("dns-proxy ", StringComparison.Ordinal)) command = command[10..];
            else if (!proxy)
            {
                if (command.Contains("tls upstream", StringComparison.OrdinalIgnoreCase) ||
                    command.Contains("https upstream", StringComparison.OrdinalIgnoreCase) ||
                    command.Contains("dns53 upstream", StringComparison.OrdinalIgnoreCase)) throw Unsupported();
                continue;
            }
            if (command == "intercept enable") intercepted = true;
            if (command.StartsWith("filter ", StringComparison.Ordinal)) throw Unsupported();
            if (!command.Contains(" upstream", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var resolver = command.Split(' ') switch
                {
                    ["https", "upstream", var url, "dnsm"] => EncryptedResolver.Https(url),
                    ["tls", "upstream", var ip, "sni", var name] => EncryptedResolver.Tls(ip, "853", name),
                    ["tls", "upstream", var ip, var port, "sni", var name] => EncryptedResolver.Tls(ip, port, name),
                    _ => throw Unsupported()
                };
                if (resolver.Upstream != command || resolvers.Any(r => r.Upstream == command)) throw Unsupported();
                resolvers.Add(resolver);
            }
            catch (InvalidDataException) { throw Unsupported(); }
        }
        return new(resolvers.AsReadOnly(), intercepted);
    }
}
