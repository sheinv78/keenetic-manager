using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace KeeneticManager.Core;

public sealed record ResolverCheck(string? Error, string? Endpoint, IPAddress? Answer, long Milliseconds);

public sealed class EncryptedResolver
{
    public Uri? Url { get; }
    private readonly IPEndPoint? server;
    public IPEndPoint? Server => server == null ? null : new(server.Address, server.Port);
    internal string Upstream => Url != null ? $"https upstream {Url.AbsoluteUri} dnsm" :
        $"tls upstream {server!.Address}" + (server.Port == 853 ? "" : $" {server.Port}") + $" sni {Name}";
    public string AddCommand => "dns-proxy " + Upstream;
    internal string RemoveCommand => "no dns-proxy " + (Url != null ? $"https upstream {Url.AbsoluteUri}" :
        $"tls upstream {server!.Address} {server.Port}");
    public string Name { get; }
    public string Protocol => Url == null ? "DoT" : "DoH";
    public string Label => Url == null ? $"{Server} · {Name}" : Url.GetLeftPart(UriPartial.Authority);

    private EncryptedResolver(Uri? url, IPEndPoint? server, string name) => (Url, this.server, Name) = (url, server, name);

    public static EncryptedResolver Https(string value)
    {
        value = value.Trim();
        if (value.Length > 512 || !Regex.IsMatch(value, @"\Ahttps://[a-zA-Z0-9.-]+(:[0-9]+)?/[a-zA-Z0-9_./~-]+\z") ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Port <= 0 ||
            !string.Equals(uri.AbsolutePath, value[value.IndexOf('/', 8)..], StringComparison.Ordinal) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            throw new InvalidDataException("Invalid DNS over HTTPS URL.");
        if (uri.HostNameType == UriHostNameType.Dns) CustomServiceSnapshot.Normalize(uri.Host);
        return new(uri, null, uri.Host);
    }

    public static EncryptedResolver Tls(string address, string port, string name)
    {
        if (!IPAddress.TryParse(address.Trim(), out var ip) || ip.ToString() != address.Trim() ||
            ip.AddressFamily != AddressFamily.InterNetwork ||
            !ushort.TryParse(port.Trim(), System.Globalization.NumberStyles.None, null, out var number) || number == 0)
            throw new InvalidDataException("Invalid DNS over TLS endpoint.");
        return new(null, new(ip, number), CustomServiceSnapshot.Normalize(name));
    }

    public Task<ResolverCheck> CheckAsync(CancellationToken token) => CheckAsync(token, TimeSpan.FromSeconds(8), null);

    internal async Task<ResolverCheck> CheckAsync(CancellationToken token, TimeSpan limit, X509ChainPolicy? trust)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(limit);
        var ct = deadline.Token;
        var watch = Stopwatch.StartNew();
        string? endpoint = null;
        static string? Describe(EndPoint? value) => value is IPEndPoint { Address.IsIPv4MappedToIPv6: true } ip
            ? new IPEndPoint(ip.Address.MapToIPv4(), ip.Port).ToString() : value?.ToString();
        ResolverCheck Result(string? error, IPAddress? answer = null) =>
            new(error, endpoint, answer, watch.ElapsedMilliseconds);
        try
        {
            if (Url == null)
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(Server!, ct);
                endpoint = Describe(tcp.Client.RemoteEndPoint);
                await using var tls = new SslStream(tcp.GetStream());
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    { TargetHost = Name, CertificateChainPolicy = trust }, ct);
                return Result(null, await DnsCheckMessage.ExchangeAsync(tls, ct));
            }

            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
                SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = trust },
                ConnectCallback = async (context, cancellation) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(context.DnsEndPoint, cancellation);
                        endpoint = Describe(socket.RemoteEndPoint);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                }
            };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var query = DnsCheckMessage.Query(https: true);
            const string mime = "application/dns-message";
            using var request = new HttpRequestMessage(HttpMethod.Post, Url)
            {
                Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                Content = new ByteArrayContent(query)
            };
            request.Headers.Accept.ParseAdd(mime);
            request.Content.Headers.ContentType = new(mime);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) return Result("ResolverHttp");
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, mime, StringComparison.OrdinalIgnoreCase))
                return Result("ResolverMime");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[65536];
            var size = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            return Result(null, DnsCheckMessage.Validate(query, buffer.AsSpan(0, size)));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Result("ResolverTimeout"); }
        catch (InvalidDataException) { return Result("ResolverAnswer"); }
        catch (AuthenticationException) { return Result("ResolverTls"); }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        { return Result("ResolverTls"); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException)
        {
            token.ThrowIfCancellationRequested();
            return Result("ResolverNetwork");
        }
    }
}
