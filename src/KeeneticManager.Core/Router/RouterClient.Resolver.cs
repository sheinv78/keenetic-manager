using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    public const string InterceptCommand = "dns-proxy intercept enable";
    internal ResolverPlan? DnsPlan { get; private set; }
    public bool SecureDnsOnly => DnsPlan?.SecureOnly == true;
    public bool AddDnsIntercept => DnsPlan?.Intercept == true;
    public EncryptedResolver? Resolver => DnsPlan?.Resolver;
    public IEnumerable<string> ResolverCommands => DnsPlan?.Steps.Select(step => step.Command) ?? [];
    public IReadOnlyList<string> PreviousResolvers { get; private set; } = [];
    internal bool CanAddResolver => PlanCount == 0 && !Baseline.Split('\n').Any(line =>
        line.Contains("tls upstream", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("https upstream", StringComparison.OrdinalIgnoreCase));

    internal void StageResolver(ResolverPlan plan, ProxyCounters current)
    {
        if (PlanCount != 0) throw new RouterException(RouterError.ResolverUnsupported, "Plan changed.");
        PreviousResolvers = current.Endpoints;
        DnsPlan = plan;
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
        if (!SupportsLocalDnsCheck || !CanUseUpstream(resolver) || draft.Address != baseAddress)
            throw new RouterException(RouterError.ResolverUnsupported, "Cannot verify the DNS proxy.");
        var plan = new ResolverPlan(draft, resolver, secureOnly);
        var result = await CheckResolver(resolver, token);
        if (result.Error != null) return result;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            var current = await ReadProxyAsync(plan.AddResolver ? null : resolver, deadline.Token);
            token.ThrowIfCancellationRequested();
            draft.StageResolver(plan, current);
            return result;
        }
        catch (JsonException) { throw new RouterException(RouterError.ResolverUnsupported, "Unknown DNS proxy response."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !token.IsCancellationRequested) { throw TransportError(ex); }
    }

    private async Task InstallResolverAsync(ResolverPlan plan, IReadOnlyList<string> previous, ConfigurationState original,
        Action<string>? executing, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = limit.Token;
        var resolver = plan.Resolver;
        if (!SupportsLocalDnsCheck || !CanUseUpstream(resolver) || (await CheckResolver(resolver, ct)).Error != null)
            throw new RouterException(RouterError.ResolverPreflight, "Encrypted DNS check failed.");
        limit.CancelAfter(timeout);
        var prior = plan.AddResolver ? null : resolver;
        if (!(await ReadProxyAsync(prior, ct)).Endpoints.SequenceEqual(previous)) throw Changed();

        async Task<string> Running(CancellationToken cancellation)
        {
            if (!original.Matches(await DownloadStartupAsync(cancellation))) throw Changed();
            return await ReadRunningAsync(cancellation);
        }

        if (!original.Matches(await Running(ct))) throw Changed();
        int confirmed = 0;
        bool sent = false;
        try
        {
            foreach (var step in plan.Steps)
            {
                if (step.Command == RouteDraft.InterceptCommand && (await ReadProxyAsync(resolver, ct)).Servers.Count != 1)
                    throw Changed();
                limit.CancelAfter(timeout);
                executing?.Invoke(step.Command);
                sent = true;
                await ExecuteAsync(step.Command, ct, plan);
                if (!plan.Matches(await Running(ct), confirmed + 1, original)) throw Changed();
                confirmed++;
                sent = false;
                // До отключения источников проверяем, что роутер распознал защищённый сервер.
                if (confirmed == 1 && plan.AddResolver && plan.Steps.Count > 1)
                    await ReadProxyAsync(resolver, ct);
            }
            var before = await ReadProxyAsync(resolver, ct);
            if (before.Servers.Keys.Any(endpoint => !IPAddress.IsLoopback(endpoint.Address))) throw Changed();
            await QueryProxy(IPAddress.Parse(baseAddress.Host), ct);
            var after = await ReadProxyAsync(resolver, ct);
            if (!before.ConfirmsSingleAnswer(after) || !plan.Matches(await Running(ct), confirmed, original)) throw Changed();
        }
        catch (Exception ex) when (ex is RouterException or JsonException or IOException or InvalidDataException or
            SocketException or HttpRequestException or OperationCanceledException)
        {
            using var recovery = new CancellationTokenSource(timeout);
            var current = await Running(recovery.Token);
            // Ответ мог потеряться после исполнения. Откатываем только распознанное состояние.
            if (sent && plan.Matches(current, confirmed + 1, original)) confirmed++;
            else if (!plan.Matches(current, confirmed, original)) throw Changed();
            while (confirmed > 0)
            {
                recovery.CancelAfter(timeout);
                var undo = plan.Steps[confirmed - 1].Undo;
                executing?.Invoke(undo);
                await ExecuteAsync(undo, recovery.Token, plan);
                confirmed--;
                if (!plan.Matches(await Running(recovery.Token), confirmed, original)) throw Changed();
            }
            var restored = await ReadProxyAsync(prior, recovery.Token);
            if (!restored.Endpoints.SequenceEqual(previous)) throw Changed();
            token.ThrowIfCancellationRequested();
            throw new RouterException(RouterError.ResolverRestored, "Unconfirmed upstream. Original settings verified.");
        }
    }
}
