using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KeeneticManager.Core.Discovery;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class Ndw4Tests
{
    private static readonly Uri Origin = new("https://remote.example.org:8443");
    private static readonly Uri LocalGateway = new("http://192.168.77.1");
    private const string Password = "Тестовый пароль!";
    private const string Startup = "ip route default ISP\n";

    [Theory]
    [InlineData("Path=/other", false)]
    [InlineData("Path=/; Max-Age=0", false)]
    [InlineData("Path=/; HttpOnly", true)]
    public async Task NDW4_requires_a_cookie_for_auth_and_reports_a_session_change_without_replaying(string attributes, bool usable)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        using var client = new RouterClient(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"));
        var login = client.ReadStartupConfigurationAsync("admin", Password, token);
        using var connection = await listener.AcceptTcpClientAsync(token);
        await using var stream = connection.GetStream();
        Assert.StartsWith("GET /auth ", await RouterHttpRequest.ReadHeadersAndDrainBodyAsync(stream, token));
        async Task Respond(string cookie) => await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\n" +
            "WWW-Authenticate: x-ndw4-interactive endpoint=\"/auth\"\r\n" +
            $"Set-Cookie: SESSION={cookie}\r\n\r\n"), token);
        await Respond("private-cookie; " + attributes);
        if (usable)
        {
            var request = await RouterHttpRequest.ReadHeadersAndDrainBodyAsync(stream, token);
            Assert.StartsWith("POST /auth ", request);
            Assert.Contains("Cookie: SESSION=private-cookie", request);
            await Respond("private-cookie2; Path=/");
        }
        var error = await Assert.ThrowsAsync<RouterException>(() => login);
        Assert.Equal(usable ? 1 : 0, error.Ndw4Failure?.Phase);
        Assert.Equal(usable ? Ndw4Issue.ChangedCookie : Ndw4Issue.NoCookie, error.Ndw4Failure?.Issue);
        Assert.DoesNotContain("private-cookie", error.ToString());
        Assert.DoesNotContain("private-cookie", error.Ndw4Failure?.ToString());
        Assert.False(stream.DataAvailable);
    }

    [Theory]
    [InlineData("two-headers")]
    [InlineData("www-data")]
    public async Task Http_transport_handles_separate_challenges_and_updates_the_cookie_on_each_401(string mode)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            await using var stream = socket.GetStream();
            using var simulation = new HttpMessageInvoker(new Device(mode));
            for (int step = 0; step < 5; step++)
            {
                var body = new StringBuilder();
                var headers = await RouterHttpRequest.ReadHeadersAndDrainBodyAsync(stream, token, body);
                var method = step is 0 or 4 ? HttpMethod.Get : HttpMethod.Post;
                var path = step == 4 ? "/ci/startup-config.txt" : "/auth";
                Assert.StartsWith($"{method} {path} HTTP/", headers);
                if (step > 0) Assert.Contains($"Cookie: TESTSESSION=step{step}", headers);
                using var request = new HttpRequestMessage(method, new Uri(Origin, path));
                if (method == HttpMethod.Post)
                {
                    Assert.Contains("Content-Length:", headers);
                    request.Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json");
                }
                using var response = await simulation.SendAsync(request, token);
                var reply = new StringBuilder($"HTTP/1.1 {(int)response.StatusCode} {response.ReasonPhrase}\r\n");
                foreach (var header in response.Headers.NonValidated)
                foreach (var value in header.Value)
                    reply.Append($"{header.Key}: {value}\r\n");
                reply.Append($"Set-Cookie: TESTSESSION=step{step + 1}; Path=/; SameSite=Strict; HttpOnly\r\n");
                var payload = await response.Content.ReadAsStringAsync(token);
                reply.Append($"Content-Length: {payload.Length}\r\n\r\n{payload}");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(reply.ToString()), token);
            }
        }, token);
        using var client = new RouterClient(new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"));
        var login = client.ReadStartupConfigurationAsync("admin", Password, token);
        await Task.WhenAll(server, login);
        Assert.Equal(Startup, await login);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Saved_remote_card_uses_its_own_login_and_continues_the_handshake_without_waiting_for_the_window(
        bool connectLocalFirst)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        var remote = new RouterProfile(Guid.NewGuid(), "Office", Origin.GetLeftPart(UriPartial.Authority),
            "Office.User", true, false, false);
        var home = new RouterProfile(Guid.NewGuid(), "Home", "http://192.0.2.1", "local", false, false, true);
        new RouterProfilesFile(path + ".routers.json").Write([home, remote]);
        var local = new Device("saved-card", home.Username, new Uri(home.Address));
        var device = new Device("saved-card", remote.Username);
        var window = new MainWindow(path, uri => new RouterClient(uri, uri == Origin ? device : local));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            if (connectLocalFirst)
            {
                Assert.Equal(home.Username, Find<TextBox>("UserName").Text);
                Find<TextBox>("Password").Text = Password;
                Find<Button>("ConnectButton").Press();
                while (!Find<Button>("ConnectButton").IsEnabled) await Task.Delay(10, limit.Token);
                Assert.True(Find<Grid>("RoutesPage").IsVisible);
                Assert.Equal(3, local.Posts);
                Assert.Equal(0, device.Challenges);
                Find<Button>("RouterPageButton").Press();
            }
            window.UpdateLayout();
            var choose = Find<ItemsControl>("RouterProfiles").GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "ChooseRouter" && b.DataContext is RouterTile tile && tile.Profile == remote);
            choose.Press();
            Assert.Equal(remote.Username, Find<TextBox>("UserName").Text);
            Find<TextBox>("Password").Text = Password;
            Find<Button>("ConnectButton").Press();
            while (!Find<Button>("ConnectButton").IsEnabled) await Task.Delay(10, limit.Token);
            Assert.True(Find<Grid>("RoutesPage").IsVisible);
            Assert.Equal(1, device.Challenges);
            Assert.Equal(3, device.Posts);
            Assert.Equal(1, device.Reads);
            Assert.False(device.FirstPostOnUiThread);
            Assert.Empty(local.Nonces.Intersect(device.Nonces));
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Theory]
    [InlineData("two-headers")]
    [InlineData("combined")]
    [InlineData("ndw4-only")]
    [InlineData("decimal-strings")]
    [InlineData("literal-base64")]
    [InlineData("www-data")]
    [InlineData("www-combined")]
    [InlineData("www-data-only")]
    [InlineData("both-data")]
    public async Task Prefers_ndw4_and_renews_a_read_with_a_fresh_nonce(string mode)
    {
        var device = new Device(mode);
        using var client = new RouterClient(Origin, device);
        Assert.Equal(Startup, await client.ReadStartupConfigurationAsync("admin", Password));
        Assert.Equal(3, device.Posts);
        device.Expire = true;
        Assert.Equal(Startup, await client.RefreshStartupConfigurationAsync());
        Assert.Equal(2, device.Challenges);
        Assert.Equal(6, device.Posts);
        Assert.Equal(2, device.Nonces.Count);
        Assert.Equal(3, device.Reads);
    }

    [Theory]
    [InlineData("bad-endpoint", 0)]
    [InlineData("duplicate-scheme", 0)]
    [InlineData("missing-data", 1)]
    [InlineData("www-empty", 1)]
    [InlineData("www-duplicate", 1)]
    [InlineData("www-duplicate-offer", 1)]
    [InlineData("www-invalid-data", 1)]
    [InlineData("www-other-scheme", 1)]
    [InlineData("www-foreign-endpoint", 1)]
    [InlineData("www-wrong-nonce", 1)]
    [InlineData("www-invalid-primary", 1)]
    [InlineData("www-duplicate-primary", 1)]
    [InlineData("www-error", 1)]
    [InlineData("www-no-data-error", 1)]
    [InlineData("www-no-data-bare", 1)]
    [InlineData("www-no-data-comma", 1)]
    [InlineData("bad-base64", 1)]
    [InlineData("bad-json", 1)]
    [InlineData("duplicate-field", 1)]
    [InlineData("wrong-nonce", 1)]
    [InlineData("short-nonce", 1)]
    [InlineData("wrong-salt", 1)]
    [InlineData("lower-memory", 1)]
    [InlineData("higher-memory", 1)]
    [InlineData("lower-iterations", 1)]
    [InlineData("higher-iterations", 1)]
    [InlineData("signed-integer", 1)]
    [InlineData("unexpected-success", 1)]
    [InlineData("redirect", 1)]
    [InlineData("rejected", 1)]
    [InlineData("wrong-signature", 2)]
    [InlineData("www-wrong-signature", 2)]
    [InlineData("missing-signature-data", 2)]
    [InlineData("missing-signature", 2)]
    [InlineData("invalid-signature-base64", 2)]
    [InlineData("server-error", 2)]
    [InlineData("denied", 2)]
    [InlineData("wrong-password", 2)]
    [InlineData("last-rejected", 3)]
    [InlineData("error-in-success", 3)]
    [InlineData("last-redirect", 3)]
    public async Task No_downgrade_or_credential_replay_after_failure(string fault, int sent)
    {
        var device = new Device(fault);
        using var client = new RouterClient(Origin, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            client.ReadStartupConfigurationAsync("admin", fault == "wrong-password" ? "wrong" : Password));
        Assert.Equal(1, device.Challenges);
        Assert.Equal(sent, device.Posts);
        Assert.Equal(0, device.Reads);
        Assert.Null(client.OfferedNdw2);
        Assert.DoesNotContain("private-response", error.ToString());
        Assert.DoesNotContain(Password, error.ToString());
        if (error.Kind == RouterError.InvalidResponse)
        {
            var failure = Assert.IsType<Ndw4Failure>(error.Ndw4Failure);
            Assert.Equal(sent, failure.Phase);
            Assert.DoesNotContain("private-response", failure.Field);
            if (fault == "bad-endpoint") Assert.DoesNotContain("other.example.org", failure.Field);
            if (fault == "redirect") Assert.Equal(307, failure.StatusCode);
        }
        if (fault is "wrong-signature" or "wrong-password" or "www-wrong-signature")
            Assert.Equal(LoginStep.Ndw4Signature, error.LoginStep);
        if (fault == "www-wrong-nonce") Assert.Equal("nonce", error.Ndw4Failure?.Field);
        if (fault == "www-error") Assert.Equal(RouterError.AuthenticationFailed, error.Kind);
        if (fault == "denied") Assert.Equal(RouterError.AccessDenied, error.Kind);
    }

    [Theory]
    [InlineData("scheme-changed", 3)]
    [InlineData("realm-changed", 3)]
    [InlineData("salt-changed", 4)]
    [InlineData("cost-changed", 4)]
    public async Task Renewed_session_requires_the_same_protocol_realm_and_key_parameters(string fault, int sent)
    {
        var device = new Device(fault);
        using var client = new RouterClient(Origin, device);
        int expired = 0;
        client.SessionExpired += () => expired++;
        await client.ReadStartupConfigurationAsync("admin", Password);
        device.Expire = true;
        var error = await Assert.ThrowsAsync<RouterException>(() => client.RefreshStartupConfigurationAsync());
        Assert.Equal(RouterError.AuthenticationFailed, error.Kind);
        Assert.Equal(1, expired);
        Assert.Equal(sent, device.Posts);
        Assert.Equal(2, device.Reads);
    }

    [AvaloniaTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task Https_card_completes_login_with_one_click_if_the_first_exchange_lacks_parameters(bool isRemote, bool accepted) =>
        CheckAutomaticLoginAsync(Origin, isRemote, accepted);

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Local_http_gateway_card_completes_login_without_a_second_password_entry(bool accepted) =>
        CheckAutomaticLoginAsync(LocalGateway, isRemote: false, accepted);

    private static async Task CheckAutomaticLoginAsync(Uri endpoint, bool isRemote, bool accepted)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var profile = new RouterProfile(Guid.NewGuid(), "Office", endpoint.GetLeftPart(UriPartial.Authority),
            "Office.User", isRemote, false, true);
        new RouterProfilesFile(path + ".routers.json").Write([profile]);
        var first = new Device("www-no-data", profile.Username, endpoint);
        var second = new Device(accepted ? "ndw2-selected" : "ndw2-denied", profile.Username, endpoint);
        var clients = 0;
        var window = new MainWindow(path, uri => new RouterClient(uri, ++clients == 1 ? first : second)
        {
            LocalGateways = () => [new(IPAddress.Parse(LocalGateway.Host), "Test adapter")]
        });
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Assert.Equal(isRemote, Find<CheckBox>("RemoteMode").IsChecked);
            Find<TextBox>("Password").Text = Password;
            Find<Button>("ConnectButton").Press();
            while (!Find<Button>("ConnectButton").IsEnabled) await Task.Delay(10, limit.Token);
            Assert.Equal(1, first.Challenges);
            Assert.Equal(1, first.Posts);
            Assert.Equal(0, first.Reads);
            Assert.Equal(2, clients);
            Assert.Equal(1, second.Challenges);
            Assert.Equal(1, second.Posts);
            Assert.Equal(accepted ? 1 : 0, second.Reads);
            Assert.Equal(accepted, Find<Grid>("RoutesPage").IsVisible);
            Assert.Empty(Find<TextBox>("Password").Text!);
            var status = Find<TextBlock>("RouterStatus");
            var details = Find<Expander>("ConnectionDetails");
            Assert.Equal(!accepted, status.IsVisible);
            Assert.Equal(!accepted, details.IsVisible);
            Assert.False(details.IsExpanded);
            Assert.DoesNotContain("NDW", status.Text);
            Assert.DoesNotContain("HTTP", status.Text);
            Assert.DoesNotContain(Password, status.Text);
            if (!accepted)
            {
                Assert.Contains("не подтвердил вход", status.Text);
                Assert.Equal("POST /auth · HTTP 401", Find<SelectableTextBlock>("ConnectionDetailsText").Text);
            }
            if (!isRemote && endpoint == LocalGateway)
                await DocumentationTests.CaptureAfterLayoutAsync(window, accepted ? "gateway-connected" : "gateway-rejected");
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Theory]
    [InlineData("http://router.example.org", "www-no-data", "192.168.77.1", false)]
    [InlineData("https://router.example.org", "www-no-data-modern-only", null, false)]
    [InlineData("https://router.example.org", "www-no-data-no-challenge", null, false)]
    [InlineData("http://8.8.8.8", "www-no-data", "8.8.8.8", false)]
    [InlineData("http://192.168.77.1", "www-no-data", "192.168.77.2", false)]
    [InlineData("http://192.168.77.1", "www-no-data", null, false)]
    [InlineData("http://192.168.77.1", "www-no-data", "192.168.77.1", true)]
    [InlineData("http://192.168.77.1", "www-no-data-modern-only", "192.168.77.1", false)]
    [InlineData("http://192.168.77.1", "www-no-data-no-challenge", "192.168.77.1", false)]
    public async Task NDW2_continuation_requires_https_or_a_private_local_gateway_and_an_advertised_challenge(
        string origin, string mode, string? gateway, bool remote)
    {
        var uri = new Uri(origin);
        var device = new Device(mode, address: uri);
        using var client = new RouterClient(uri, device)
        {
            RemoteManagement = remote,
            LocalGateways = () => gateway == null ? [] : [new(IPAddress.Parse(gateway), "Test adapter")]
        };
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadStartupConfigurationAsync("admin", Password));
        Assert.Equal(Ndw4Issue.OfferWithoutData, error.Ndw4Failure?.Issue);
        Assert.Equal(1, device.Challenges);
        Assert.Equal(1, device.Posts);
        Assert.Equal(0, device.Reads);
        Assert.Null(client.OfferedNdw2);
    }

    [Fact]
    public async Task Local_continuation_checks_the_gateway_again_before_sending_credentials()
    {
        var gateway = IPAddress.Parse(LocalGateway.Host);
        IReadOnlyList<GatewayAddress> Gateways() => [new(gateway, "Test adapter")];
        var first = new Device("www-no-data", address: LocalGateway);
        using var client = new RouterClient(LocalGateway, first) { LocalGateways = Gateways };
        await Assert.ThrowsAsync<RouterException>(() => client.ReadStartupConfigurationAsync("admin", Password));
        Assert.NotNull(client.OfferedNdw2);
        Assert.Equal(1, first.Posts);
        Assert.Equal(0, first.Reads);

        gateway = IPAddress.Parse("192.168.77.2");
        var second = new Device("ndw2-selected", address: LocalGateway);
        using var selected = new RouterClient(LocalGateway, second)
        {
            LocalGateways = Gateways,
            SelectedNdw2 = client.OfferedNdw2
        };
        var error = await Assert.ThrowsAsync<RouterException>(() => selected.ReadStartupConfigurationAsync("admin", Password));
        Assert.Equal(RouterError.UnsupportedProtocol, error.Kind);
        Assert.Equal(0, second.Posts);
        Assert.Equal(0, second.Reads);
    }

    [Theory]
    [InlineData("username")]
    [InlineData("address")]
    [InlineData("realm")]
    [InlineData("scheme")]
    [InlineData("unexpected-success")]
    public async Task Continuation_does_not_send_credentials_when_the_new_challenge_or_account_changes(string change)
    {
        using var first = new RouterClient(Origin, new Device("www-no-data"));
        await Assert.ThrowsAsync<RouterException>(() => first.ReadStartupConfigurationAsync("admin", Password));
        Assert.NotNull(first.OfferedNdw2);
        var address = change == "address" ? new Uri("https://other.example.org") : Origin;
        var device = new Device(change switch
        {
            "realm" => "different-realm",
            "scheme" => "ndw4-only",
            "unexpected-success" => "unexpected-get-success",
            _ => "two-headers"
        }, address: address);
        using var second = new RouterClient(address, device) { SelectedNdw2 = first.OfferedNdw2 };
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            second.ReadStartupConfigurationAsync(change == "username" ? "another" : "admin", Password));
        Assert.Equal(RouterError.UnsupportedProtocol, error.Kind);
        Assert.Equal(0, device.Posts);
        Assert.Equal(0, device.Reads);
    }

    [AvaloniaTheory]
    [InlineData("ru", "wrong-signature", "подпись", 2)]
    [InlineData("en", "wrong-signature", "signature", 2)]
    [InlineData("ru", "wrong-nonce", "Шаг 1 из 3 · nonce", 1)]
    [InlineData("en", "redirect", "Step 1 of 3 · POST /auth · HTTP 307", 1)]
    [InlineData("ru", "bad-endpoint", "GET /auth · WWW-Authenticate · endpoint", 0)]
    [InlineData("ru", "missing-data", "Шаг 1 из 3 · X-NDM-Data · HTTP 401", 1)]
    [InlineData("ru", "www-no-data-modern-only", "В ответе нет данных", 1)]
    [InlineData("ru", "www-empty-attribute", "пустое поле данных", 1)]
    [InlineData("en", "www-empty", "empty data field", 1)]
    [InlineData("en", "www-duplicate", "multiple values", 1)]
    [InlineData("ru", "www-invalid-data", "Шаг 1 из 3 · WWW-Authenticate · data · Base64 · HTTP 401", 1)]
    [InlineData("ru", "missing-signature-data", "Шаг 2 из 3 · X-NDM-Data · HTTP 401", 2)]
    [InlineData("ru", "invalid-signature-base64", "Шаг 2 из 3 · signature · Base64 · HTTP 401", 2)]
    [InlineData("ru", "last-redirect", "Шаг 3 из 3 · POST /auth · HTTP 307", 3)]
    [InlineData("ru", "last-rejected", "Шаг 3 из 3 · POST /auth · HTTP 401", 3)]
    [InlineData("en", "error-in-success", "Step 3 of 3 · e · HTTP 200", 3)]
    [InlineData("ru", "server-error", "Шаг 2 из 3 · e · HTTP 401", 2)]
    public async Task Desktop_explains_unverified_router_without_showing_header_values(
        string language, string fault, string note, int sent)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var device = new Device(fault);
        var window = new MainWindow(path, uri => new RouterClient(uri, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Origin.ToString();
            Find<TextBox>("Password").Text = Password;
            Find<Button>("ConnectButton").Press();
            while (!Find<Button>("ConnectButton").IsEnabled) await Task.Delay(10, timeout.Token);
            var status = Find<TextBlock>("RouterStatus").Text;
            var details = Find<Expander>("ConnectionDetails");
            Assert.True(details.IsVisible);
            Assert.False(details.IsExpanded);
            Assert.DoesNotContain("NDW", status);
            Assert.DoesNotContain("HTTP", status);
            var diagnostic = Find<SelectableTextBlock>("ConnectionDetailsText").Text;
            Assert.Contains("NDW4", diagnostic);
            Assert.Contains(note, status + diagnostic);
            Assert.DoesNotContain(Password, status + diagnostic);
            Assert.DoesNotContain("other.example.org", status + diagnostic);
            Assert.DoesNotContain("private-response", status + diagnostic);
            if (sent == 1 && language == "ru") Assert.Contains("до проверки пароля", status);
            if (fault == "last-rejected")
            {
                Assert.Contains("проверил подпись", status);
                Assert.DoesNotContain("пароль", status);
            }
            if (sent > 0) Assert.DoesNotContain(Assert.Single(device.Nonces), status + diagnostic);
            Assert.Equal(sent, device.Posts);
            Assert.Empty(Find<TextBox>("Password").Text!);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    // Независимые значения для синтетической учётной записи, получены через Node.js crypto.
    // Argon2id, 2 прохода, 32 КиБ, 1 поток. Имитатор не вызывает клиентский код входа.
    private sealed class Device(string mode, string username = "admin", Uri? address = null) : HttpMessageHandler
    {
        private const string Salt = "MDEyMzQ1Njc4OWFiY2RlZg==";
        private const string ClientKey = "aeJM4v6YNRt2CsSG16xIqBcNzdeiiMgfWS+6eyl6j6NpQvyPzb0kjS61qnkBV/06WVSxVv/HD6gzhCpQyUu2Mw==";
        private const string StoredKey = "QylmJYH3HtSkxQToT/IEIe2KnZbsS8JMgG9XUKmzRtrH5uw1GWnOWltURTBeSJCvHmaMTRE9CcJ93r9PYWK62Q==";
        private const string ServerKey = "ve4DBY1Mkq0ioMFvBU+oMnmblosOz+gUJsTOBsxAf6n7qP0R1e+oR4H6CthLDUloWQYYDtZB9cW5KMSn8RagcA==";
        public int Posts, Challenges, Reads;
        public bool Expire;
        public bool FirstPostOnUiThread;
        public HashSet<string> Nonces { get; } = [];
        private int phase;
        private string combined = "", message = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal((address ?? Origin).Authority, request.RequestUri!.Authority);
            Assert.Equal((address ?? Origin).Scheme, request.RequestUri.Scheme);
            if (mode is "saved-card" or "ndw2-selected" && request.RequestUri.PathAndQuery == "/rci/show/running-config")
            {
                Assert.Equal(3, phase);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = Startup.Split('\n') }) };
            }
            if (request.RequestUri.PathAndQuery == "/ci/startup-config.txt")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(3, phase);
                Reads++;
                if (Expire) { Expire = false; return new(HttpStatusCode.Unauthorized); }
                return new(HttpStatusCode.OK) { Content = new StringContent(Startup) };
            }
            Assert.Equal("/auth", request.RequestUri.PathAndQuery);
            if (request.Method == HttpMethod.Get)
            {
                if (mode == "saved-card") await Task.Yield();
                phase = 0;
                Challenges++;
                if (mode == "unexpected-get-success") return new(HttpStatusCode.OK);
                var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                var modern = mode == "bad-endpoint" ? "x-ndw4-interactive endpoint=\"https://other.example.org/auth\""
                    : "x-ndw4-interactive endpoint=\"/auth\" data=\"e30=\"";
                const string old = "x-ndw2-interactive realm=\"Keenetic Unit\" challenge=\"ignored\"";
                if (mode != "ndw4-only")
                {
                    challenge.Headers.Add("X-NDM-Realm", mode == "different-realm" || Challenges > 1 && mode == "realm-changed" ? "Other" : "Keenetic Unit");
                    if (mode != "www-no-data-no-challenge")
                        challenge.Headers.Add("X-NDM-Challenge", mode is "ndw2-selected" or "ndw2-denied" ? "fresh" : "old-only");
                    if (mode != "www-no-data-modern-only")
                        challenge.Headers.TryAddWithoutValidation("WWW-Authenticate", mode == "combined" ? old + ", " + modern : old);
                }
                if (mode != "combined" && !(mode == "scheme-changed" && Challenges > 1))
                    challenge.Headers.TryAddWithoutValidation("WWW-Authenticate", modern);
                if (mode == "duplicate-scheme") challenge.Headers.TryAddWithoutValidation("WWW-Authenticate", modern);
                return challenge;
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            if (mode == "saved-card" && phase == 0) FirstPostOnUiThread = Dispatcher.UIThread.CheckAccess();
            Posts++;
            Assert.True(request.Content!.Headers.ContentLength > 0);
            if (mode == "literal-base64")
            {
                var json = await request.Content.ReadAsStringAsync(token);
                Assert.DoesNotContain(@"\u002B", json, StringComparison.OrdinalIgnoreCase);
                if (phase > 0) Assert.Contains(combined, json);
            }
            var fields = await request.Content.ReadFromJsonAsync<Dictionary<string, string>>(token);
            Assert.Equal(username, fields!["login"]);
            if (mode is "ndw2-selected" or "ndw2-denied")
            {
                Assert.Equal(2, fields.Count);
                var digest = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes($"{username}:Keenetic Unit:{Password}")));
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("fresh" + digest))), fields["password"]);
                phase = 3;
                return new(mode == "ndw2-selected" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
            }
            Assert.DoesNotContain("password", fields.Keys);
            var nonce = fields["nonce"];
            if (++phase == 1)
            {
                Assert.Equal(2, fields.Count);
                Assert.Equal(16, Convert.FromBase64String(nonce).Length);
                Assert.True(Nonces.Add(nonce));
                if (mode == "missing-data") return new(HttpStatusCode.Unauthorized);
                if (mode == "rejected") return Reply(new { error = "private-response" });
                if (mode == "bad-base64") return Header("%");
                if (mode == "bad-json") return Header("W10=");
                if (mode == "duplicate-field")
                    return Header(Convert.ToBase64String("""{"salt":1,"salt":2}"""u8));
                if (mode == "redirect") return new(HttpStatusCode.TemporaryRedirect);
                combined = mode switch
                {
                    "wrong-nonce" or "www-wrong-nonce" => "other",
                    "short-nonce" => nonce,
                    "literal-base64" => nonce + "@A+/abc0123456789ABCDEF==!",
                    _ => nonce + "@device" + Challenges
                };
                object iter = mode switch { "decimal-strings" => "02", "lower-iterations" => 0,
                    "higher-iterations" => 65, "signed-integer" => "+2", _ => 2 };
                object memcost = mode switch { "decimal-strings" => "032", "lower-memory" => 7,
                    "higher-memory" => 262145, "cost-changed" when Challenges > 1 => 64, _ => 32 };
                var salt = mode switch { "wrong-salt" => "YQ==", "salt-changed" when Challenges > 1 =>
                    "QUJDREVGR0hJSktMTU5PUA==", _ => Salt };
                message = $"login1={username},nonce1={nonce};iter2={iter},memcost2={memcost},nonce2={combined},salt2={salt};login3={username},nonce3={combined}";
                if (mode == "www-empty") return ChallengeData(new { });
                if (mode == "www-error") return ChallengeData(new { error = "private-response" });
                if (mode.StartsWith("www-", StringComparison.Ordinal) || mode is "both-data" or "saved-card")
                    return ChallengeData(new { nonce = combined, salt, iter, memcost });
                return Reply(new { nonce = combined, salt, iter, memcost }, mode == "unexpected-success");
            }

            Assert.Equal(combined, nonce);
            Assert.Equal(3, fields.Count);
            var signature = Convert.ToBase64String(Mac(ServerKey, message));
            if (phase == 2)
            {
                if (mode == "denied") return new(HttpStatusCode.Forbidden);
                if (mode == "missing-signature-data") return new(HttpStatusCode.Unauthorized);
                if (mode == "missing-signature") return Reply(new { });
                if (mode == "invalid-signature-base64") return Reply(new { signature = "private-response" });
                if (mode == "server-error") return Reply(new { e = "private-response", signature });
                if (mode != "wrong-password") Assert.Equal(Proof(message), fields["proof"]);
                if (mode == "www-wrong-signature") return ChallengeData(new { signature = Convert.ToBase64String(new byte[64]) });
                if (mode is "www-data" or "www-combined" or "both-data") return ChallengeData(new { signature });
                return Reply(new { signature = mode == "wrong-signature" ? Convert.ToBase64String(new byte[64]) : signature });
            }
            Assert.Equal(3, phase);
            Assert.Equal(Proof(message + ";signature4=" + signature), fields["signature-proof"]);
            if (mode == "last-redirect") return new(HttpStatusCode.TemporaryRedirect);
            if (mode == "error-in-success") return Reply(new { e = "private-response" }, true);
            return new(mode == "last-rejected" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        }

        private static string Proof(string text) => Convert.ToBase64String(
            Convert.FromBase64String(ClientKey).Zip(Mac(StoredKey, text), (x, y) => (byte)(x ^ y)).ToArray());

        private static byte[] Mac(string keyText, string text)
        {
            var key = Convert.FromBase64String(keyText);
            var data = Encoding.UTF8.GetBytes(text);
            if (HMACSHA3_512.IsSupported) return HMACSHA3_512.HashData(key, data);
            var mac = new Org.BouncyCastle.Crypto.Macs.HMac(new Org.BouncyCastle.Crypto.Digests.Sha3Digest(512));
            mac.Init(new Org.BouncyCastle.Crypto.Parameters.KeyParameter(key));
            mac.BlockUpdate(data);
            byte[] result = new byte[64];
            mac.DoFinal(result);
            return result;
        }

        private HttpResponseMessage ChallengeData(object data)
        {
            var value = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(data));
            if (mode == "www-invalid-data") value = "private-response";
            var scheme = mode == "www-other-scheme" ? "x-ndw2-interactive" : "x-ndw4-interactive";
            var endpoint = mode == "www-foreign-endpoint" ? "https://other.example.org/auth" : "/auth";
            var header = $"{scheme} endpoint=\"{endpoint}\" data=\"{value}\"";
            if (mode == "www-data-only") header = $"{scheme} data=\"{value}\"";
            if (mode.StartsWith("www-no-data", StringComparison.Ordinal)) header = $"{scheme} endpoint=\"/auth\"";
            if (mode == "www-no-data-error") header += " error=\"private-response\"";
            if (mode == "www-no-data-bare") header = scheme;
            if (mode == "www-no-data-comma") header += ", data=\"private-response\"";
            if (mode == "www-empty-attribute") header = $"{scheme} endpoint=\"/auth\" data=\"\"";
            if (mode == "www-duplicate") header += $" data=\"{value}\"";
            if (mode == "www-combined") header = "x-ndw2-interactive realm=\"test\", " + header;
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (mode == "www-no-data") response.Headers.TryAddWithoutValidation("WWW-Authenticate", "x-ndw2-interactive");
            response.Headers.TryAddWithoutValidation("WWW-Authenticate", header);
            if (mode == "www-duplicate-offer") response.Headers.TryAddWithoutValidation("WWW-Authenticate", header);
            if (mode == "both-data") response.Headers.Add("X-NDM-Data", value);
            if (mode == "www-invalid-primary") response.Headers.Add("X-NDM-Data", "%");
            if (mode == "www-duplicate-primary") response.Headers.Add("X-NDM-Data", new[] { value, value });
            return response;
        }

        private static HttpResponseMessage Reply(object data, bool success = false) =>
            Header(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(data)), success);

        private static HttpResponseMessage Header(string value, bool success = false)
        {
            var response = new HttpResponseMessage(success ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
            response.Headers.Add("X-NDM-Data", value);
            return response;
        }
    }
}
