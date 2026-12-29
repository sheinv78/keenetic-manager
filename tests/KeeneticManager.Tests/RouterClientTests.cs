using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using KeeneticManager.Core.Router;
using Xunit;

namespace KeeneticManager.Tests;

public class RouterClientTests
{
    [Theory]
    [InlineData("system reboot")]
    [InlineData("system configuration restore")]
    [InlineData("system configuration save\nsystem reboot")]
    [InlineData("ip route 192.0.2.0/24 VPN; system reboot")]
    [InlineData("interface Wireguard0\r\nsystem reboot")]
    public async Task Rejects_restart_and_chained_commands_before_transmission(string command)
    {
        var requests = 0;
        using var client = new RouterClient(RouterAddress, new FakeHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.SendLiveCommandAsync(command, default));
        Assert.Equal(RouterError.CommandFailed, error.Kind);
        Assert.Equal(0, requests);
    }

    private static readonly Uri RouterAddress = new("https://192.0.2.1:8443/");

    [Theory]
    [InlineData("https://192.0.2.1:8443/")]
    [InlineData("http://192.0.2.1/")]
    public async Task Login_uses_challenge_and_reads_saved_configuration(string address)
    {
        var requests = new List<string>();
        var handler = new FakeHandler(async (request, _) =>
        {
            requests.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath == "/auth" && request.Method == HttpMethod.Get)
            {
                var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                response.Headers.Add("X-NDM-Realm", "Keenetic");
                response.Headers.Add("X-NDM-Challenge", "xyz");
                return response;
            }
            if (request.RequestUri.AbsolutePath == "/auth")
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Equal("admin", json.RootElement.GetProperty("login").GetString());
                Assert.Equal("216611ad5bef2ec8245641f2c76f2e59aaa46d92bdb4e5fb1ddbca2e92c6b932",
                    json.RootElement.GetProperty("password").GetString());
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ip route default ISP\n") };
        });
        using var client = new RouterClient(new Uri(address), handler);

        var config = await client.ReadStartupConfigurationAsync("admin", "correct");

        Assert.Equal("ip route default ISP\n", config);
        Assert.Equal(new[] { "GET /auth", "POST /auth", "GET /ci/startup-config.txt" }, requests);
    }

    [Fact]
    public async Task Http_session_carries_the_router_cookie_to_authenticated_requests()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            var requests = new List<string>();
            for (int i = 0; i < 3; i++)
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = connection.GetStream();
                requests.Add(await RouterHttpRequest.ReadHeadersAndDrainBodyAsync(stream, timeout.Token));
                var response = i == 0
                    ? "HTTP/1.1 401 Unauthorized\r\nX-NDM-Realm: Keenetic\r\nX-NDM-Challenge: xyz\r\nSet-Cookie: unique-session=abc; Path=/; HttpOnly\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : i == 1
                        ? "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        : "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 21\r\nConnection: close\r\n\r\nip route default ISP\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);
                // Finish sending the response and drain any remaining POST body before closing.
                connection.Client.Shutdown(SocketShutdown.Send);
                await stream.CopyToAsync(Stream.Null, timeout.Token);
            }
            return requests;
        }, timeout.Token);
        using var client = new RouterClient(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"));
        try
        {
            var configuration = await client.ReadStartupConfigurationAsync("admin", "correct", timeout.Token);
            var requests = await server;
            Assert.Equal("ip route default ISP\n", configuration);
            Assert.Contains("Cookie: unique-session=abc", requests[1], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Cookie: unique-session=abc", requests[2], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Content-Length: ", requests[1], StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Transfer-Encoding:", requests[1], StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await timeout.CancelAsync();
            listener.Stop();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Login_finishes_the_challenge_and_posts_once_on_the_open_connection(bool withBody)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(token);
            await using var stream = connection.GetStream();
            Task<string> Read() => RouterHttpRequest.ReadHeadersAndDrainBodyAsync(stream, token);
            ValueTask Send(string message) => stream.WriteAsync(Encoding.ASCII.GetBytes(message), token);
            Assert.StartsWith("GET /auth HTTP/", await Read());
            string body = withBody ? "Sign in" : "";
            await Send("HTTP/1.1 401 Unauthorized\r\nX-NDM-Realm: Keenetic\r\nX-NDM-Challenge: xyz\r\n" +
                "Set-Cookie: session=first; Path=/; HttpOnly; SameSite=Strict\r\n" +
                $"Content-Length: {body.Length}\r\n\r\n{body}");
            var post = await Read();
            Assert.StartsWith("POST /auth HTTP/", post);
            Assert.Contains("Cookie: session=first", post);
            Assert.Contains("Content-Length: ", post);
            Assert.DoesNotContain("Transfer-Encoding:", post);
            await Send("HTTP/1.1 200 OK\r\nSet-Cookie: session=next; Path=/; HttpOnly\r\nContent-Length: 0\r\n\r\n");
            var startup = await Read();
            Assert.StartsWith("GET /ci/startup-config.txt HTTP/", startup);
            Assert.Contains("Cookie: session=next", startup);
            await Send("HTTP/1.1 200 OK\r\nContent-Length: 21\r\nConnection: close\r\n\r\nip route default ISP\n");
        }, token);
        using var client = new RouterClient(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"));
        var login = client.ReadStartupConfigurationAsync("admin", "correct", token);
        await Task.WhenAll(server, login);
        Assert.Equal("ip route default ISP\n", await login);
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, RouterError.AuthenticationFailed)]
    [InlineData(HttpStatusCode.Forbidden, RouterError.AccessDenied)]
    [InlineData(HttpStatusCode.NotFound, RouterError.UnsupportedProtocol)]
    [InlineData(HttpStatusCode.Found, RouterError.InvalidResponse)]
    public async Task Configuration_failures_are_reported_without_response_contents(HttpStatusCode status, RouterError kind)
    {
        var handler = new FakeHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/auth"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                : new HttpResponseMessage(status) { Content = new StringContent("secret from response") }));
        using var client = new RouterClient(RouterAddress, handler);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadStartupConfigurationAsync("admin", "secret-password-value"));
        Assert.Equal(kind, error.Kind);
        Assert.Equal(LoginStep.Startup, error.LoginStep);
        Assert.Equal((int)status, error.HttpStatus);
        Assert.Null(error.StartupIssue);
        Assert.DoesNotContain("secret", error.ToString());
        Assert.DoesNotContain("secret-password-value", error.ToString());
    }

    [Fact]
    public async Task Missing_challenge_never_submits_credentials()
    {
        int requests = 0;
        using var client = new RouterClient(RouterAddress, new FakeHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadStartupConfigurationAsync("admin", "password"));
        Assert.Equal(RouterError.UnsupportedProtocol, error.Kind);
        Assert.Equal(LoginStep.Challenge, error.LoginStep);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task Rejected_credentials_never_request_the_configuration()
    {
        var requests = new List<string>();
        using var client = new RouterClient(RouterAddress, new FakeHandler((request, _) =>
        {
            requests.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (request.Method == HttpMethod.Get)
            {
                response.Headers.Add("X-NDM-Realm", "Keenetic");
                response.Headers.Add("X-NDM-Challenge", "xyz");
            }
            return Task.FromResult(response);
        }));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadStartupConfigurationAsync("admin", "wrong"));
        Assert.Equal(RouterError.AuthenticationFailed, error.Kind);
        Assert.Equal(LoginStep.Submit, error.LoginStep);
        Assert.Equal(new[] { "GET /auth", "POST /auth" }, requests);
    }

    [Fact]
    public async Task Dns_failure_stops_before_credentials_without_disclosing_the_host()
    {
        int requests = 0;
        using var client = new RouterClient(new Uri("https://remote.example.org"), new FakeHandler((request, _) =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/auth", request.RequestUri!.AbsolutePath);
            throw new HttpRequestException(HttpRequestError.NameResolutionError, "remote.example.org");
        }));
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            client.ReadStartupConfigurationAsync("admin", "example-only"));
        Assert.Equal(RouterError.NameResolutionFailed, error.Kind);
        Assert.Equal(1, requests);
        Assert.DoesNotContain("example-only", error.ToString());
        Assert.DoesNotContain("remote.example.org", error.ToString());
    }

    [Fact]
    public async Task Tls_failure_is_reported_without_accepting_the_certificate()
    {
        using var client = new RouterClient(RouterAddress, new FakeHandler((_, _) =>
            throw new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS error")));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadStartupConfigurationAsync("admin", "password"));
        Assert.Equal(RouterError.CertificateError, error.Kind);
    }

    [Theory]
    [InlineData("text/html", "<html>Login</html>", "Html")]
    [InlineData("text/plain", "  <!DOCTYPE html><html></html>", "Html")]
    [InlineData("application/json", "{\"error\":true}", "Json")]
    [InlineData("text/plain", " [{\"error\":true}]", "Json")]
    [InlineData("text/plain", " \r\n ", "Empty")]
    [InlineData("text/plain", "value\0", "Binary")]
    public async Task Unexpected_configuration_is_classified_without_returning_the_body(string type, string body, string issue)
    {
        using var client = new RouterClient(RouterAddress, new FakeHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/auth"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) })));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadStartupConfigurationAsync("admin", "password"));
        Assert.Equal(RouterError.InvalidResponse, error.Kind);
        Assert.Equal(LoginStep.Startup, error.LoginStep);
        Assert.Equal(200, error.HttpStatus);
        Assert.Equal(issue, error.StartupIssue.ToString());
        Assert.DoesNotContain(body, error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_size_and_decoding_errors_keep_the_request_stage(bool tooLarge)
    {
        using var client = new RouterClient(RouterAddress, new FakeHandler((request, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (request.RequestUri!.AbsolutePath != "/auth")
            {
                response.Content = new ByteArrayContent([0xff]);
                if (tooLarge) response.Content.Headers.ContentLength = 64 * 1024 * 1024 + 1;
            }
            return Task.FromResult(response);
        }));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadStartupConfigurationAsync("admin", "password"));
        Assert.Equal(RouterError.InvalidResponse, error.Kind);
        Assert.Equal(LoginStep.Startup, error.LoginStep);
        Assert.Equal(200, error.HttpStatus);
        Assert.Equal(tooLarge ? StartupIssue.TooLarge : StartupIssue.Encoding, error.StartupIssue);
    }

    [Fact]
    public async Task Explicit_cancellation_is_not_reported_as_timeout()
    {
        using var cancel = new CancellationTokenSource();
        using var client = new RouterClient(RouterAddress, new FakeHandler(async (_, token) =>
        {
            cancel.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadStartupConfigurationAsync("admin", "password", cancel.Token));
    }

    [Fact]
    public async Task A_timeout_is_reported_as_a_timeout()
    {
        using var client = new RouterClient(RouterAddress, new FakeHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException();
        }), TimeSpan.FromMilliseconds(20));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadStartupConfigurationAsync("admin", "password"));
        Assert.Equal(RouterError.Timeout, error.Kind);
    }

    [Theory]
    [InlineData("ftp://192.0.2.1/")]
    [InlineData("https://admin:secret@192.0.2.1/")]
    [InlineData("https://192.0.2.1/rci/")]
    [InlineData("https://192.0.2.1/?token=secret")]
    public void Invalid_addresses_are_rejected(string address)
    {
        var error = Assert.Throws<RouterException>(() => new RouterClient(new Uri(address)));
        Assert.Equal(RouterError.InvalidAddress, error.Kind);
        Assert.DoesNotContain("secret", error.ToString());
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
