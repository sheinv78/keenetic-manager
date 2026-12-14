using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    public const string InterceptCommand = "dns-proxy intercept enable";
    public bool SecureDnsOnly { get; private set; }
    public bool AddDnsIntercept { get; private set; }

    public EncryptedResolver? Resolver { get; private set; }
    public IReadOnlyList<string> PreviousResolvers { get; private set; } = [];
    internal bool CanAddResolver => PlanCount == 0 && !Baseline.Split('\n').Any(line =>
        line.Contains("tls upstream", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("https upstream", StringComparison.OrdinalIgnoreCase));

    internal void StageResolver(EncryptedResolver resolver, ProxyCounters current, bool secureOnly)
    {
        if (!CanAddResolver) throw new RouterException(RouterError.ResolverUnsupported, "Cannot add this upstream.");
        bool hasIntercept = false;
        if (secureOnly)
        {
            bool proxy = false;
            using var reader = new StringReader(Baseline);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (!char.IsWhiteSpace(line[0])) proxy = line.TrimEnd() == "dns-proxy";
                var command = line.Trim();
                if (command == InterceptCommand || proxy && command == "intercept enable")
                    hasIntercept = true;
                if (proxy && command.StartsWith("filter ", StringComparison.Ordinal) ||
                    command.StartsWith("dns-proxy filter ", StringComparison.Ordinal) ||
                    command.Contains("dns53 upstream", StringComparison.Ordinal) ||
                    command.StartsWith("ip name-server ", StringComparison.Ordinal) ||
                    command.StartsWith("ipv6 name-server ", StringComparison.Ordinal))
                    throw new RouterException(RouterError.ResolverUnsupported, "Conflicting DNS policy.");
            }
        }
        SecureDnsOnly = secureOnly;
        AddDnsIntercept = secureOnly && !hasIntercept;
        PreviousResolvers = current.Endpoints;
        Resolver = resolver;
    }
}

public sealed partial class RouterClient
{
    internal Func<EncryptedResolver, CancellationToken, Task<ResolverCheck>> CheckResolver { get; init; } =
        (resolver, token) => resolver.CheckAsync(token);

    internal Func<IPAddress, CancellationToken, Task<IPAddress>> QueryProxy { get; init; } = async (address, token) =>
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(address, 53, token);
        return await DnsCheckMessage.ExchangeAsync(tcp.GetStream(), token);
    };

    public Task<ResolverCheck> CheckFromComputerAsync(EncryptedResolver resolver, CancellationToken token) =>
        CheckResolver(resolver, token);

    public bool SupportsLocalDnsCheck
    {
        get
        {
            if (!IPAddress.TryParse(baseAddress.Host, out var address)) return false;
            return address.GetAddressBytes() is [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _];
        }
    }

    private bool CanUseUpstream(EncryptedResolver resolver)
    {
        var host = resolver.Server?.Address.ToString() ?? resolver.Url!.Host;
        if (!IPAddress.TryParse(host, out var ip)) return true;
        return !IPAddress.IsLoopback(ip) && ip.ToString() != baseAddress.Host &&
            ip.GetAddressBytes()[0] is not (0 or >= 224);
    }

    private async Task<ProxyCounters> ReadProxyAsync(EncryptedResolver? resolver, CancellationToken token)
    {
        using var response = await client.GetAsync(new Uri(baseAddress, "/rci/show/dns-proxy"), token);
        EnsureSuccess(response);
        using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        return ProxyCounters.Read(document!.RootElement, resolver);
    }

    public async Task<ResolverCheck> PrepareResolverAsync(RouteDraft draft, EncryptedResolver resolver, CancellationToken token, bool secureOnly = false)
    {
        if (secureOnly && resolver.Url is { HostNameType: not UriHostNameType.IPv4 } ||
            !SupportsLocalDnsCheck || !CanUseUpstream(resolver) || draft.Address != baseAddress || !draft.CanAddResolver)
            throw new RouterException(RouterError.ResolverUnsupported, "Cannot verify the DNS proxy.");
        var result = await CheckResolver(resolver, token);
        if (result.Error != null) return result;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            var current = await ReadProxyAsync(null, deadline.Token);
            token.ThrowIfCancellationRequested();
            draft.StageResolver(resolver, current, secureOnly);
            return result;
        }
        catch (JsonException) { throw new RouterException(RouterError.ResolverUnsupported, "Unknown DNS proxy response."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !token.IsCancellationRequested) { throw TransportError(ex); }
    }

    private static bool ResolverInstalled(EncryptedResolver resolver, string config, ConfigurationState baseline, bool intercept)
    {
        var lines = config.ReplaceLineEndings("\n").Split('\n').ToList();
        if (intercept && !lines.Remove(RouteDraft.InterceptCommand))
        {
            int start = lines.IndexOf("dns-proxy");
            if (start < 0) return false;
            var command = lines.Skip(start + 1).TakeWhile(line => line.StartsWith(' '))
                .FirstOrDefault(line => line.Trim() == "intercept enable");
            if (command == null) return false;
            lines.RemoveAt(lines.IndexOf(command, start + 1));
        }
        if (lines.Remove(resolver.AddCommand)) return baseline.Matches(string.Join('\n', lines));
        int section = lines.IndexOf("dns-proxy");
        if (section < 0) return false;
        for (int i = section + 1; i < lines.Count && lines[i].StartsWith(' '); i++)
        {
            if (lines[i].Trim() != resolver.Upstream) continue;
            lines.RemoveAt(i);
            if (baseline.Matches(string.Join('\n', lines))) return true;
            if (section + 1 >= lines.Count || lines[section + 1] is not ("exit" or "!")) return false;
            lines.RemoveRange(section, 2);
            return baseline.Matches(string.Join('\n', lines));
        }
        return false;
    }

    private async Task InstallResolverAsync(EncryptedResolver resolver, IReadOnlyList<string> previous, ConfigurationState original, bool intercept,
        Action<string>? executing, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = limit.Token;
        if (!SupportsLocalDnsCheck || !CanUseUpstream(resolver) || (await CheckResolver(resolver, ct)).Error != null)
            throw new RouterException(RouterError.ResolverPreflight, "Encrypted DNS check failed.");
        limit.CancelAfter(timeout);
        var current = await ReadProxyAsync(null, ct);
        if (!current.Endpoints.SequenceEqual(previous)) throw Changed();
        async Task<int> State(CancellationToken cancellation)
        {
            if (!original.Matches(await DownloadStartupAsync(cancellation))) throw Changed();
            var running = await ReadRunningAsync(cancellation);
            if (original.Matches(running)) return 0;
            if (ResolverInstalled(resolver, running, original, false)) return 1;
            return intercept && ResolverInstalled(resolver, running, original, true) ? 2 : throw Changed();
        }
        if (await State(ct) != 0) throw Changed();
        try
        {
            executing?.Invoke(resolver.Protocol + " · " + resolver.Label);
            await ExecuteAsync(resolver.AddCommand, ct, resolver);
            if (await State(ct) != 1) throw Changed();
            if (intercept)
            {
                if ((await ReadProxyAsync(resolver, ct)).Servers.Count != 1) throw Changed();
                executing?.Invoke(RouteDraft.InterceptCommand);
                await ExecuteAsync(RouteDraft.InterceptCommand, ct, resolver);
                if (await State(ct) != 2) throw Changed();
            }
            var before = await ReadProxyAsync(resolver, ct);
            if (before.Servers.Keys.Any(endpoint => !IPAddress.IsLoopback(endpoint.Address))) throw Changed();
            await QueryProxy(IPAddress.Parse(baseAddress.Host), ct);
            var after = await ReadProxyAsync(resolver, ct);
            if (!before.ConfirmsSingleAnswer(after) || await State(ct) != (intercept ? 2 : 1)) throw Changed();
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is RouterException or JsonException or
            IOException or InvalidDataException or SocketException or HttpRequestException or OperationCanceledException)
        {
            using var recovery = CancellationTokenSource.CreateLinkedTokenSource(token);
            recovery.CancelAfter(timeout);
            var state = await State(recovery.Token);
            if (state == 2)
            {
                const string disable = "no " + RouteDraft.InterceptCommand;
                executing?.Invoke(disable);
                await ExecuteAsync(disable, recovery.Token, resolver);
                state = await State(recovery.Token);
                if (state != 1) throw Changed();
            }
            if (state == 1)
            {
                executing?.Invoke("− " + resolver.Protocol + " · " + resolver.Label);
                await ExecuteAsync(resolver.RemoveCommand, recovery.Token, resolver);
                if (await State(recovery.Token) != 0) throw Changed();
                var restored = await ReadProxyAsync(null, recovery.Token);
                if (!restored.Endpoints.SequenceEqual(previous)) throw Changed();
            }
            throw new RouterException(RouterError.ResolverRestored, "Unconfirmed upstream. Original settings verified.");
        }
    }
}
