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
    public IEnumerable<string> ResolverLabels => DnsPlan?.Resolvers.Select(r => $"{r.Protocol} · {r.Label}") ?? [];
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

    internal Func<IPAddress, string, CancellationToken, Task<IPAddress>> QueryProxy { get; init; } = async (address, host, token) =>
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(address, 53, token);
        return await DnsCheckMessage.ExchangeAsync(tcp.GetStream(), token, host);
    };

    public Task<ResolverCheck> CheckFromComputerAsync(EncryptedResolver resolver, CancellationToken token) =>
        CheckResolver(resolver, token);

    public async Task<ResolverCheck> CheckRouterDnsAsync(CancellationToken token)
    {
        if (!SupportsLocalDnsCheck) throw new RouterException(RouterError.ResolverUnsupported, "Not a local router.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var timer = System.Diagnostics.Stopwatch.StartNew();
        ResolverCheck Result(string? error, IPAddress? answer = null) =>
            new(error, baseAddress.Host, answer, timer.ElapsedMilliseconds);
        try
        {
            var answer = await QueryProxy(IPAddress.Parse(baseAddress.Host), DnsCheckMessage.Host, deadline.Token);
            token.ThrowIfCancellationRequested();
            return Result(null, answer);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Result("ResolverTimeout"); }
        catch (InvalidDataException) { return Result("ResolverAnswer"); }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            token.ThrowIfCancellationRequested();
            return Result("DnsProbeFailed");
        }
    }

    public bool SupportsLocalDnsCheck => HasPrivateIPv4Address;

    private bool HasPrivateIPv4Address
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

    private async Task<ProxyCounters> ReadProxyAsync(IReadOnlyList<EncryptedResolver> resolvers, CancellationToken token)
    {
        using var response = await ReadAsync("/rci/show/dns-proxy", token);
        EnsureSuccess(response);
        using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        return ProxyCounters.Read(document?.RootElement ?? throw new JsonException(), resolvers);
    }

    internal TimeSpan ProxyPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    internal async Task<ProxyCounters> ReadUpdatedProxyAsync(IReadOnlyList<EncryptedResolver> resolvers,
        ProxyCounters before, CancellationToken token)
    {
        // Прошивка публикует статистику порциями. Повторяем только чтение неизменившегося снимка.
        // Первое же отличие, включая смену сервера или сброс счётчика, должен проверить вызывающий код.
        const int maxRetries = 12;
        for (var attempt = 0; ; attempt++)
        {
            var current = await ReadProxyAsync(resolvers, token);
            if (!before.SameSample(current) || attempt == maxRetries) return current;
            await Task.Delay(ProxyPollInterval, token);
        }
    }

    public async Task<DnsStatus> ReadDnsStatusAsync(RouteDraft draft, CancellationToken token)
    {
        if (!SupportsLocalDnsCheck || draft.Address != baseAddress)
            throw new RouterException(RouterError.ResolverUnsupported, "Not a local router.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            var running = await ReadRunningAsync(deadline.Token);
            var matches = new ConfigurationState(draft.Baseline).Matches(running);
            // Live diagnostics remain useful after an unrelated edit, but cannot authorize a write.
            var config = ResolverConfiguration.Read(matches ? draft.Baseline : running);
            var proxy = await ReadProxyAsync(config.Resolvers, deadline.Token);
            ExternalDnsPlan? external = null;
            if (matches && config.Resolvers.All(CanUseUpstream))
            {
                try { external = new ExternalDnsPlan(draft); }
                catch (RouterException ex) when (ex.Kind == RouterError.ResolverUnsupported) { }
            }
            return new DnsStatus(draft, config, proxy, external, matches);
        }
        catch (JsonException) { throw new RouterException(RouterError.ResolverUnsupported, "Unknown DNS diagnostics."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !token.IsCancellationRequested) { throw TransportError(ex); }
    }

    public Task<ResolverCheck> PrepareResolverAsync(RouteDraft draft, EncryptedResolver resolver, CancellationToken token, bool secureOnly = false)
        => PrepareResolverAsync(draft, resolver, token, secureOnly, null);

    public Task<ResolverCheck> PrepareStrictDnsAsync(RouteDraft draft, DnsStatus status, EncryptedResolver fallback, CancellationToken token)
    {
        if (draft != status.Source) throw Changed();
        if (!status.CanSwitch) throw new RouterException(RouterError.ResolverUnsupported, "No supported DNS transition.");
        return PrepareResolverAsync(draft, status.Resolvers.FirstOrDefault() ?? fallback, token, true, status);
    }

    private async Task<ResolverCheck> PrepareResolverAsync(RouteDraft draft, EncryptedResolver resolver, CancellationToken token,
        bool secureOnly, DnsStatus? status)
    {
        if (!SupportsLocalDnsCheck || draft.Address != baseAddress)
            throw new RouterException(RouterError.ResolverUnsupported, "Cannot verify the DNS proxy.");
        var plan = new ResolverPlan(draft, resolver, secureOnly, status);
        if (!plan.Resolvers.All(CanUseUpstream))
            throw new RouterException(RouterError.ResolverUnsupported, "Invalid resolver address.");
        ResolverCheck? result = null;
        if (!plan.CheckViaRouter)
        {
            foreach (var server in plan.Resolvers)
            {
                var check = await CheckResolver(server, token);
                if (check.Error != null) return check;
                if (server.Upstream == resolver.Upstream) result = check;
            }
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            var current = await ReadProxyAsync(plan.Previous, deadline.Token);
            if (status != null && !current.Endpoints.SequenceEqual(status.Endpoints)) throw Changed();
            if (plan.CheckViaRouter)
            {
                result = await CheckRouterDnsAsync(deadline.Token);
                if (result.Error != null) return result;
                // Не засчитываем запоздалую статистику предварительной пробы после изменения.
                var updated = await ReadUpdatedProxyAsync(plan.Previous, current, deadline.Token);
                if (!updated.Endpoints.SequenceEqual(current.Endpoints)) throw Changed();
                if (updated.Incoming <= current.Incoming)
                    return result with { Error = "DnsFailureCounters", Answer = null };
                current = updated;
            }
            token.ThrowIfCancellationRequested();
            draft.StageResolver(plan, current);
            return result!;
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
        if (!SupportsLocalDnsCheck) throw new RouterException(RouterError.ResolverUnsupported, "Not a local router.");
        // Возврат должен работать и при отказе защищённого сервера.
        if (!plan.Returning && !plan.CheckViaRouter)
            foreach (var resolver in plan.Resolvers)
                if (!CanUseUpstream(resolver) || (await CheckResolver(resolver, ct)).Error != null)
                    throw new RouterException(RouterError.ResolverPreflight, "Encrypted DNS check failed.");
        limit.CancelAfter(timeout);
        var prior = plan.Previous;
        if (!(await ReadProxyAsync(prior, ct)).Endpoints.SequenceEqual(previous)) throw Changed();

        async Task<string> Running(CancellationToken cancellation)
        {
            if (!original.Matches(await DownloadStartupAsync(cancellation))) throw Changed();
            return await ReadRunningAsync(cancellation);
        }

        if (!original.Matches(await Running(ct))) throw Changed();
        int confirmed = 0;
        bool sent = false;
        var failure = DnsFailure.Proxy;
        try
        {
            foreach (var step in plan.Steps)
            {
                if (step.Command == RouteDraft.InterceptCommand &&
                    (await ReadProxyAsync(plan.Resolvers, ct)).Servers.Count != plan.Resolvers.Count)
                    throw Changed();
                limit.CancelAfter(timeout);
                executing?.Invoke(step.Command);
                sent = true;
                failure = DnsFailure.Command;
                await ExecuteAsync(step.Command, ct, plan);
                failure = DnsFailure.Configuration;
                if (!plan.Matches(await Running(ct), confirmed + 1, original)) throw Changed();
                confirmed++;
                sent = false;
                failure = DnsFailure.Proxy;
                // До отключения источников проверяем, что роутер распознал защищённый сервер.
                if (confirmed == 1 && plan.AddResolver && plan.Steps.Count > 1)
                    await ReadProxyAsync(plan.Resolvers, ct);
            }
            var before = await ReadProxyAsync(plan.Resolvers, ct);
            if (!plan.Accepts(before)) throw Changed();
            // Не запрашиваем только что проверенное имя. Для сохранения нужен свежий ответ.
            var host = plan.CheckViaRouter ? DnsCheckMessage.ConfirmationHost : DnsCheckMessage.Host;
            while (true)
            {
                failure = DnsFailure.Query;
                await QueryProxy(IPAddress.Parse(baseAddress.Host), host, ct);
                failure = DnsFailure.Proxy;
                var after = await ReadUpdatedProxyAsync(plan.Resolvers, before, ct);
                if (!plan.Accepts(after)) throw Changed();
                if (before.ConfirmsSingleAnswer(after, allowPlain: plan.Returning)) break;

                failure = before.HasCachedAnswer(after) ? DnsFailure.Cached :
                    after.Incoming - before.Incoming > 1 ? DnsFailure.Traffic : DnsFailure.Counters;
                // Повторяем только пробу, один раз, при неизменном составе защищённых серверов.
                if (!plan.CheckViaRouter || host == DnsCheckMessage.RetryHost ||
                    failure != DnsFailure.Cached && !before.HasConcurrentSecureRequests(after)) throw Changed();
                host = DnsCheckMessage.RetryHost;
                before = after;
            }
            failure = DnsFailure.Configuration;
            if (!plan.Matches(await Running(ct), confirmed, original)) throw Changed();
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
            if (ex is OperationCanceledException or RouterException { Kind: RouterError.Timeout })
                failure = DnsFailure.Timeout;
            throw new RouterException(RouterError.ResolverRestored, $"DNS verification failed at {failure}. Original settings verified.")
            {
                DnsFailure = failure
            };
        }
    }
}
