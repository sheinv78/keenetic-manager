using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using KeeneticManager.Core;
using Xunit;

namespace KeeneticManager.Tests;

public class EncryptedResolverTests
{
    [Theory]
    [InlineData("http://resolver.example/dns-query")]
    [InlineData("https://resolver.example")]
    [InlineData("https://user:password@resolver.example/dns-query")]
    [InlineData("https://resolver.example/dns-query?token=1")]
    [InlineData("https://resolver.example/x/../y")]
    [InlineData("https://resolver.example/dns-query\nsystem reboot")]
    [InlineData("https://resolver.example/dns-query;boot")]
    public void Unsafe_urls_are_rejected(string text) =>
        Assert.Throws<InvalidDataException>(() => EncryptedResolver.Https(text));

    [Theory]
    [InlineData("192.0.2.1", "0", "dns.example")]
    [InlineData("192.0.2.1", "65536", "dns.example")]
    [InlineData("127.1", "853", "dns.example")]
    [InlineData("192.0.2.1", "853", "192.0.2.1")]
    [InlineData("192.0.2.1", "853", "dns.example\nexit")]
    public void Invalid_tls_endpoints_are_rejected(string ip, string port, string name) =>
        Assert.Throws<InvalidDataException>(() => EncryptedResolver.Tls(ip, port, name));

    private sealed class RouterStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Assert.Equal(buffer.Length - 2, BinaryPrimitives.ReadUInt16BigEndian(buffer.Span));
            var answer = Answer(buffer[2..].ToArray());
            Write([0, (byte)answer.Length, .. answer]);
            Position = 0;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Tcp_query_writes_length_and_question_together()
    {
        using var stream = new RouterStream();
        await DnsCheckMessage.ExchangeAsync(stream, default);
    }

    [Theory]
    [InlineData("example.net")]
    [InlineData("example.com")]
    public void Confirmation_answers_must_match_the_exact_question(string host)
    {
        var query = DnsCheckMessage.Query(host: host);
        Assert.Equal(IPAddress.Parse("192.0.2.8"), DnsCheckMessage.Validate(query, Answer(query)));
        var wrong = Answer(DnsCheckMessage.Query());
        query.AsSpan(0, 2).CopyTo(wrong);
        Assert.Throws<InvalidDataException>(() => DnsCheckMessage.Validate(query, wrong));
    }

    private static byte[] Answer(byte[] query)
    {
        byte[] answer = [.. query, 0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 30, 0, 4, 192, 0, 2, 8];
        answer[2] = 0x81;
        answer[3] = 0x80;
        answer[7] = 1;
        return answer;
    }

    [Theory]
    [InlineData("id")]
    [InlineData("question")]
    [InlineData("type")]
    [InlineData("owner")]
    [InlineData("truncated")]
    [InlineData("rcode")]
    [InlineData("short")]
    public void Malformed_dns_responses_are_rejected(string error)
    {
        var query = DnsCheckMessage.Query();
        var answer = Answer(query);
        switch (error)
        {
            case "id": answer[0] ^= 1; break;
            case "question": answer[13] = 65; break;
            case "type": answer[^13] = 28; break;
            case "owner": answer[^15] = (byte)query.Length; break;
            case "truncated": answer[2] |= 2; break;
            case "rcode": answer[3] |= 3; break;
            case "short": answer = answer[..^1]; break;
        }
        Assert.Throws<InvalidDataException>(() => DnsCheckMessage.Validate(query, answer));
    }

    [Theory]
    [InlineData(true, "ok", null)]
    [InlineData(false, "ok", null)]
    [InlineData(true, "html", "ResolverMime")]
    [InlineData(true, "redirect", "ResolverHttp")]
    [InlineData(false, "wrong-name", "ResolverTls")]
    [InlineData(false, "untrusted", "ResolverTls")]
    [InlineData(true, "untrusted", "ResolverTls")]
    [InlineData(false, "timeout", "ResolverTimeout")]
    public async Task Local_tls_server_checks_the_wire_protocol(bool https, string scenario, string? expected)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=dns.example", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("dns.example");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Schannel требует импортированного серверного ключа. Доверие ограничено тестовым клиентом.
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        var trust = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            CustomTrustStore = { certificate }
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var resolver = https ? EncryptedResolver.Https($"https://127.0.0.1:{port}/exact/dns-query") :
            EncryptedResolver.Tls("127.0.0.1", port.ToString(), scenario == "wrong-name" ? "other.example" : "dns.example");

        async Task Serve()
        {
            using var connection = await listener.AcceptTcpClientAsync(ct);
            await using var stream = new SslStream(connection.GetStream());
            try { await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct); }
            catch (Exception ex) when (expected == "ResolverTls" && ex is IOException or AuthenticationException) { return; }
            if (expected == "ResolverTls") return;
            int size;
            if (https)
            {
                var header = new StringBuilder();
                var one = new byte[1];
                while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    await stream.ReadExactlyAsync(one, ct);
                    header.Append((char)one[0]);
                    Assert.True(header.Length < 4096);
                }
                Assert.StartsWith("POST /exact/dns-query HTTP/1.1", header.ToString());
                Assert.Contains("Content-Type: application/dns-message", header.ToString());
                size = int.Parse(header.ToString().Split("\r\n").Single(line => line.StartsWith("Content-Length:"))[15..]);
            }
            else
            {
                var prefix = new byte[2];
                await stream.ReadExactlyAsync(prefix, ct);
                size = BinaryPrimitives.ReadUInt16BigEndian(prefix);
            }
            var query = new byte[size];
            await stream.ReadExactlyAsync(query, ct);
            Assert.Equal(DnsCheckMessage.Query()[2..], query[2..]);
            if (scenario == "timeout")
            {
                Assert.Equal(0, await stream.ReadAsync(new byte[1], ct));
                return;
            }
            var answer = Answer(query);
            if (https)
            {
                var mime = scenario == "html" ? "text/html" : "application/dns-message";
                var code = scenario == "redirect" ? "302 Found\r\nLocation: /elsewhere" : "200 OK";
                var head = $"HTTP/1.1 {code}\r\nContent-Length: {answer.Length}\r\nContent-Type: {mime}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
            }
            else await stream.WriteAsync(new byte[] { 0, (byte)answer.Length }, ct);
            await stream.WriteAsync(answer, ct);
        }
        var serving = Serve();
        var check = await resolver.CheckAsync(ct, TimeSpan.FromSeconds(scenario == "timeout" ? 2 : 6),
            scenario == "untrusted" ? null : trust);
        if (serving.IsFaulted) await serving;
        Assert.Equal(expected, check.Error);
        if (expected == null)
        {
            Assert.Equal($"127.0.0.1:{port}", check.Endpoint);
            Assert.Equal(IPAddress.Parse("192.0.2.8"), check.Answer);
        }
        await serving;
    }
}
