using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient : IDisposable
{
    private const int MaxConfigurationBytes = 64 * 1024 * 1024;
    private readonly HttpClient client;
    private readonly Uri baseAddress;
    private readonly TimeSpan timeout;

    public RouterClient(Uri address, TimeSpan? timeout = null)
        : this(address, new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            UseProxy = false
        }, timeout)
    {
    }

    internal RouterClient(Uri address, HttpMessageHandler handler, TimeSpan? timeout = null)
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
        if (this.timeout <= TimeSpan.Zero || this.timeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            handler.Dispose();
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        baseAddress = address;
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
        EnsureSuccess(response);
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (contentType is not null &&
            (contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
             contentType.Contains("json", StringComparison.OrdinalIgnoreCase)))
            throw new RouterException(RouterError.InvalidResponse, "The router returned an unexpected configuration format.");

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength > MaxConfigurationBytes)
            throw new RouterException(RouterError.InvalidResponse, "The configuration exceeds the supported size.");
        var lastPercent = 0;
        if (contentLength > 0)
            downloadProgress?.Report(0);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(chunk, token)) != 0)
        {
            if (buffer.Length + count > MaxConfigurationBytes)
                throw new RouterException(RouterError.InvalidResponse, "The configuration exceeds the supported size.");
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

        var text = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF');
        var start = text.AsSpan().TrimStart();
        if (start.IsEmpty || start.Contains('\0') || start.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase) ||
            start.StartsWith("<html", StringComparison.OrdinalIgnoreCase) || start.StartsWith('{') || start.StartsWith('['))
            throw new RouterException(RouterError.InvalidResponse, "The router returned an unexpected configuration format.");
        return text;
    }

    private static RouterException TransportError(Exception exception) => exception switch
    {
        OperationCanceledException => new(RouterError.Timeout, "The router did not respond in time."),
        DecoderFallbackException => new(RouterError.InvalidResponse, "The configuration is not valid UTF-8."),
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
            new(RouterError.CertificateError, "The secure connection could not be established."),
        _ => new(RouterError.Unreachable, "The connection to the router was interrupted.")
    };

    private async Task AuthenticateAsync(string username, string? password, CancellationToken cancellationToken)
    {
        var uri = new Uri(baseAddress, "/auth");
        using var challenge = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (challenge.StatusCode == HttpStatusCode.OK)
            return;
        if (challenge.StatusCode != HttpStatusCode.Unauthorized)
        {
            EnsureSuccess(challenge);
            throw new RouterException(RouterError.UnsupportedProtocol, "The router returned an unexpected authentication response.");
        }

        if (!challenge.Headers.TryGetValues("X-NDM-Realm", out var realmValues) ||
            !challenge.Headers.TryGetValues("X-NDM-Challenge", out var challengeValues))
            throw new RouterException(RouterError.UnsupportedProtocol, "The router did not provide the expected authentication challenge.");
        var realms = realmValues.Take(2).ToArray();
        var tokens = challengeValues.Take(2).ToArray();
        if (realms.Length != 1 || tokens.Length != 1 ||
            string.IsNullOrWhiteSpace(realms[0]) || string.IsNullOrWhiteSpace(tokens[0]))
            throw new RouterException(RouterError.UnsupportedProtocol, "The router returned an invalid authentication challenge.");

        if (password != null)
            sessionKey = new SessionKey(username, realms[0], MD5.HashData(Encoding.UTF8.GetBytes($"{username}:{realms[0]}:{password}")));
        if (sessionKey is not { } key || key.Realm != realms[0] || key.Username != username)
            throw new RouterException(RouterError.AuthenticationFailed, "The authentication realm changed.");
        var digest = Convert.ToHexStringLower(key.Digest);
        var responseHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tokens[0] + digest)));
        using var response = await client.PostAsJsonAsync(uri,
            new { login = username, password = responseHash }, cancellationToken);
        EnsureSuccess(response);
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

    private static void EnsureSuccess(HttpResponseMessage response)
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
        throw new RouterException(kind, "The router rejected the request.");
    }

    public void Dispose()
    {
        client.Dispose();
        ClearSession();
    }
}
