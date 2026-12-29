using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KeeneticManager.Core.Discovery;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient : IDisposable
{
    private const int MaxConfigurationBytes = 64 * 1024 * 1024;
    private readonly HttpClient client;
    private readonly CookieContainer? sessionCookies;
    private readonly Uri baseAddress;
    private readonly TimeSpan timeout;
    private readonly TimeSpan remoteRunningTimeout;
    internal TimeSpan RunningTimeout => RemoteManagement ? remoteRunningTimeout : timeout;
    private readonly Func<RouterClient>? freshConnection;
    internal Uri Address => baseAddress;
    internal bool RemoteManagement { get; set; }

    // В новый сеанс переносим только контекст предложения, без пароля, cookie и challenge.
    internal sealed class Ndw2Option(Uri origin, string username, string realm)
    {
        internal bool Matches(Uri address, string login, string offeredRealm) =>
            address == origin && username == login && realm == offeredRealm;
    }

    internal Ndw2Option? OfferedNdw2 { get; private set; }
    internal Ndw2Option? SelectedNdw2 { private get; set; }
    internal Func<IReadOnlyList<GatewayAddress>> LocalGateways { get; init; } =
        static () => new SystemRouterDiscoveryEnvironment().GetGateways();

    private static HttpClientHandler Transport(CookieContainer cookies) => new()
    {
        AllowAutoRedirect = false, UseCookies = true, CookieContainer = cookies, UseProxy = false
    };

    public RouterClient(Uri address, TimeSpan? timeout = null) : this(address, Transport(new()), timeout)
    {
    }

    internal RouterClient(Uri address, HttpMessageHandler handler, TimeSpan? timeout = null,
        Func<RouterClient>? freshConnection = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(handler);
        if (!address.IsAbsoluteUri || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp) ||
            !string.IsNullOrEmpty(address.UserInfo) || address.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
        {
            handler.Dispose();
            throw new RouterException(RouterError.InvalidAddress, "The router address must be an HTTP or HTTPS origin without credentials or a path.");
        }

        this.timeout = timeout ?? TimeSpan.FromSeconds(30);
        // На KeenDNS формирование running-config для нескольких тысяч правил
        // может занимать десятки секунд. Срок для команд записи не увеличиваем.
        remoteRunningTimeout = timeout ?? TimeSpan.FromSeconds(60);
        if (this.timeout <= TimeSpan.Zero || this.timeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            handler.Dispose();
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        baseAddress = address;
        // Отдельный пул HTTPS с теми же cookies. Пароль для повторной проверки не нужен.
        this.freshConnection = freshConnection;
        if (handler is HttpClientHandler { UseCookies: true } http)
        {
            sessionCookies = http.CookieContainer;
            this.freshConnection ??= () => new RouterClient(address, Transport(http.CookieContainer), timeout);
        }
        client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 2L * MaxConfigurationBytes
        };
    }

    public Task<string> ReadStartupConfigurationAsync(
        string username, string password, CancellationToken cancellationToken = default,
        IProgress<int?>? downloadProgress = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(password);
        return ReadStartupAsync(username, password, cancellationToken, downloadProgress);
    }

    public Task<string> RefreshStartupConfigurationAsync(CancellationToken cancellationToken = default,
        IProgress<int?>? downloadProgress = null) => ReadStartupAsync(null, null, cancellationToken, downloadProgress);

    private async Task<string> ReadStartupAsync(string? username, string? password, CancellationToken cancellationToken,
        IProgress<int?>? downloadProgress)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestTimeout.CancelAfter(timeout);

        try
        {
            if (username != null)
            {
                ClearSession();
                await AuthenticateAsync(username, password, requestTimeout.Token);
            }
            downloadProgress?.Report(null);
            var configuration = await DownloadStartupAsync(requestTimeout.Token, downloadProgress);
            if (username != null) sessionEstablished = true;
            return configuration;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or DecoderFallbackException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw TransportError(exception);
        }
        finally
        {
            if (username != null && !sessionEstablished) ClearSession();
        }
    }

    private async Task<string> DownloadStartupAsync(CancellationToken token, IProgress<int?>? downloadProgress = null)
    {
        using var response = await ReadAsync("/ci/startup-config.txt", token, HttpCompletionOption.ResponseHeadersRead);
        EnsureSuccess(response, LoginStep.Startup);
        // Диагностика входа не должна хранить тело ответа, заголовки или адрес перенаправления.
        RouterException InvalidStartup(StartupIssue issue) =>
            new(RouterError.InvalidResponse, "The router returned an invalid startup configuration.")
            {
                LoginStep = LoginStep.Startup, HttpStatus = (int)response.StatusCode, StartupIssue = issue
            };
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (contentType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true) throw InvalidStartup(StartupIssue.Html);
        if (contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true) throw InvalidStartup(StartupIssue.Json);

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength > MaxConfigurationBytes) throw InvalidStartup(StartupIssue.TooLarge);
        var lastPercent = 0;
        if (contentLength > 0)
            downloadProgress?.Report(0);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(chunk, token)) != 0)
        {
            if (buffer.Length + count > MaxConfigurationBytes) throw InvalidStartup(StartupIssue.TooLarge);
            buffer.Write(chunk, 0, count);
            if (downloadProgress != null && contentLength is > 0)
            {
                var percent = (int)Math.Min(100, buffer.Length * 100 / contentLength.Value);
                if (percent != lastPercent)
                {
                    downloadProgress.Report(percent);
                    lastPercent = percent;
                }
            }
        }

        string text;
        try { text = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { throw InvalidStartup(StartupIssue.Encoding); }
        var start = text.AsSpan().TrimStart();
        if (start.IsEmpty) throw InvalidStartup(StartupIssue.Empty);
        if (start.Contains('\0')) throw InvalidStartup(StartupIssue.Binary);
        if (start.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ||
            start.StartsWith("<html", StringComparison.OrdinalIgnoreCase)) throw InvalidStartup(StartupIssue.Html);
        if (start.StartsWith('{') || start.StartsWith('[')) throw InvalidStartup(StartupIssue.Json);
        return text;
    }

    private static RouterException TransportError(Exception exception) => exception switch
    {
        OperationCanceledException => new(RouterError.Timeout, "The router did not respond in time."),
        DecoderFallbackException => new(RouterError.InvalidResponse, "The configuration is not valid UTF-8."),
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } =>
            new(RouterError.NameResolutionFailed, "Could not resolve the router host name."),
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
            new(RouterError.CertificateError, "The secure connection could not be established."),
        _ => new(RouterError.Unreachable, "The connection to the router was interrupted.")
    };

    private async Task AuthenticateAsync(string username, string? password, CancellationToken cancellationToken)
    {
        OfferedNdw2 = null;
        var uri = new Uri(baseAddress, "/auth");
        // Сеанс входа короткий. После GET не ждём очереди событий окна перед отправкой POST.
        using var challenge = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (challenge.StatusCode == HttpStatusCode.OK && SelectedNdw2 == null)
            return;
        if (challenge.StatusCode != HttpStatusCode.Unauthorized)
        {
            EnsureSuccess(challenge, LoginStep.Challenge);
            throw MissingChallenge();
        }

        var realm = Ndw4Realm(challenge);
        var legacy = Ndw2Challenge(challenge);
        if (SelectedNdw2 is { } selected && (!CanSelectNdw2() ||
            !selected.Matches(baseAddress, username, realm!))) throw MissingChallenge();
        if (realm != null && SelectedNdw2 == null)
        {
            await challenge.Content.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
            try
            {
                await AuthenticateNdw4Async(uri, realm, username, password, cancellationToken).ConfigureAwait(false);
            }
            catch (RouterException ex) when (password != null && ex.Ndw4Failure is
                { Phase: 1, StatusCode: 401, Issue: Ndw4Issue.OfferWithoutData } && CanSelectNdw2())
            {
                // Отправлены только имя и nonce. Никаких повторов после проверки пароля.
                OfferedNdw2 = new Ndw2Option(baseAddress, username, realm);
                throw;
            }
            return;
        }
        if (sessionKey?.Ndw4 != null)
            throw new RouterException(RouterError.AuthenticationFailed, "The authentication scheme changed.");
        if (legacy is not { } ndw2) throw MissingChallenge();

        // У ответа 401 бывает тело. Освобождаем соединение для POST с тем же сеансом.
        await challenge.Content.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);
        if (password != null)
            sessionKey = new SessionKey(username, ndw2.Realm, MD5.HashData(Encoding.UTF8.GetBytes($"{username}:{ndw2.Realm}:{password}")));
        if (sessionKey is not { } key || key.Realm != ndw2.Realm || key.Username != username)
            throw new RouterException(RouterError.AuthenticationFailed, "The authentication realm changed.");
        var digest = Convert.ToHexStringLower(key.Digest);
        var responseHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ndw2.Token + digest)));
        using var response = await PostBufferedJsonAsync(uri, new { login = username, password = responseHash }, cancellationToken)
            .ConfigureAwait(false);
        var loginStep = SelectedNdw2 == null ? LoginStep.Submit : LoginStep.Ndw2Selected;
        EnsureSuccess(response, password == null ? null : loginStep);

        bool CanSelectNdw2()
        {
            const string scheme = "x-ndw2-interactive";
            return realm != null && legacy?.Realm == realm &&
                challenge.Headers.NonValidated.TryGetValues("WWW-Authenticate", out var offers) &&
                offers.SelectMany(h => h.Split(',', StringSplitOptions.TrimEntries)).Count(p =>
                    p.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) &&
                    (p.Length == scheme.Length || char.IsWhiteSpace(p[scheme.Length]))) == 1 &&
                (baseAddress.Scheme == Uri.UriSchemeHttps || IsLocalHttpGateway());
        }

        static RouterException MissingChallenge() => new(RouterError.UnsupportedProtocol,
            "The router did not provide the expected authentication challenge.") { LoginStep = LoginStep.Challenge };
    }

    // Проверяем при получении предложения и заново перед ответом на свежий запрос роутера.
    // Один лишь флажок локального режима или частный адрес не подтверждает, что это наш шлюз.
    private bool IsLocalHttpGateway()
    {
        if (RemoteManagement || baseAddress.Scheme != Uri.UriSchemeHttp ||
            baseAddress.HostNameType != UriHostNameType.IPv4 || !IPAddress.TryParse(baseAddress.Host, out var address))
            return false;
        var octets = address.GetAddressBytes();
        if (octets is not ([10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..])) return false;
        try { return LocalGateways().Any(gateway => gateway.Address.Equals(address)); }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException
            or PlatformNotSupportedException or UnauthorizedAccessException) { return false; }
    }

    private static (string Realm, string Token)? Ndw2Challenge(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-NDM-Realm", out var names) && names.Take(2).ToArray() is [var realm] &&
            response.Headers.TryGetValues("X-NDM-Challenge", out var tokens) && tokens.Take(2).ToArray() is [var token] &&
            !string.IsNullOrWhiteSpace(realm) && !string.IsNullOrWhiteSpace(token))
            return (realm, token);
        return null;
    }

    private async Task<HttpResponseMessage> PostBufferedJsonAsync(Uri uri, object body, CancellationToken token,
        JsonSerializerOptions? options = null)
    {
        // Сразу передаём готовое тело с известной длиной, в том числе через KeenDNS.
        var json = JsonSerializer.SerializeToUtf8Bytes(body, options ?? JsonSerializerOptions.Web);
        using var content = new ByteArrayContent(json);
        content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        content.Headers.ContentLength = json.Length;
        return await client.PostAsync(uri, content, token).ConfigureAwait(false);
    }

    // Через CLI допускаем только одиночные команды поддерживаемых операций без перезагрузки роутера.
    private static bool SupportsLiveCommand(string command, ResolverPlan? plan = null, DnsRoutePlan? dnsRoutes = null,
        DnsTransferStep? binding = null)
    {
        const string removeTunnel = "no interface Wireguard";
        var supported = binding != null ? binding.Valid && binding.Command == command :
            dnsRoutes != null ? dnsRoutes.Steps.Any(step => step.Command == command) :
            plan != null ? plan.Steps.Any(step => step.Command == command || step.Undo == command) :
            command is "system configuration save" or "dns-proxy debug" or "no dns-proxy debug" ||
            IsZoneCommand(command) || command.StartsWith("ip route ", StringComparison.Ordinal) ||
            command.StartsWith("no ip route ", StringComparison.Ordinal) ||
            command.StartsWith("interface Wireguard", StringComparison.Ordinal) ||
            command.StartsWith(removeTunnel, StringComparison.Ordinal) && command.Length > removeTunnel.Length &&
                command[removeTunnel.Length..].All(char.IsAsciiDigit);
        return supported && !command.Any(c => char.IsControl(c) || c is ';' or '\u2028' or '\u2029');
    }

    internal Task<HttpResponseMessage> SendLiveCommandAsync(string command, CancellationToken token, ResolverPlan? plan = null,
        DnsRoutePlan? dnsRoutes = null, DnsTransferStep? binding = null)
    {
        if (!SupportsLiveCommand(command, plan, dnsRoutes, binding))
            throw new RouterException(RouterError.CommandFailed, "Unsupported live configuration command.");
        return client.PostAsJsonAsync(new Uri(baseAddress, "/rci/"), new { parse = command }, token);
    }

    private static void EnsureSuccess(HttpResponseMessage response, LoginStep? loginStep = null)
    {
        if (response.IsSuccessStatusCode)
            return;
        var kind = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => RouterError.AuthenticationFailed,
            HttpStatusCode.Forbidden => RouterError.AccessDenied,
            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => RouterError.UnsupportedProtocol,
            _ => RouterError.InvalidResponse
        };
        throw new RouterException(kind, "The router rejected the request.")
            { LoginStep = loginStep, HttpStatus = (int)response.StatusCode };
    }

    public void Dispose()
    {
        client.Dispose();
        ClearSession();
    }
}
