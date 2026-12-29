using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ReconnectTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reopening_reads_a_fresh_snapshot_and_ending_the_session_prevents_another_login(bool disconnect)
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        IReconnectStore store = OperatingSystem.IsWindows() ? new ReconnectStore(path + ".resume") : new MemoryStore();
        var router = new TestRouter();
        MainWindow Open() => new(path, address => new RouterClient(address, router),
            OperatingSystem.IsWindows() ? new ReconnectStore(path + ".resume") : store);
        var first = new MainWindow(path, address => new RouterClient(address, router), store);
        try
        {
            first.Show();
            Assert.Empty(router.Requests);
            first.FindControl<TextBox>("Address")!.Text = "http://192.0.2.9:8081";
            first.FindControl<TextBox>("UserName")!.Text = "operator";
            first.FindControl<TextBox>("Password")!.Text = "example-only";
            Click(first, "ConnectButton");
            await WaitAsync(() => first.FindControl<Grid>("RoutesPage")!.IsVisible);
            Assert.True(store.Exists);
            first.Close();
            await File.WriteAllTextAsync(path, "http://192.0.2.99");
            router.Requests.Clear();

            var second = Open();
            second.Show();
            try
            {
                await WaitAsync(() => second.FindControl<Grid>("RoutesPage")!.IsVisible);
                Assert.Equal(["GET /auth", "POST /auth", "GET /ci/startup-config.txt",
                    "GET /rci/show/running-config"], router.Requests);
                Assert.Equal("operator", second.FindControl<TextBox>("UserName")!.Text);
                Assert.Equal("", second.FindControl<TextBox>("Password")!.Text);
                Assert.Equal(2, second.ConfiguredRouteCount());
                if (disconnect)
                {
                    Click(second, "RouterPageButton");
                    Click(second, "DisconnectButton");
                }
                else
                {
                    using var file = new MemoryStream("ip route default ISP"u8.ToArray());
                    await second.ReadConfigurationAsync("example.txt", file);
                }
                Assert.False(store.Exists);
            }
            finally { second.Close(); }
            var prior = router.Requests.Count;
            var third = Open();
            third.Show();
            try { Assert.Equal(prior, router.Requests.Count); }
            finally { third.Close(); }
        }
        finally { if (first.IsVisible) first.Close(); await store.ForgetAsync(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task Failed_restore_leaves_manual_login_available_without_looping()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var store = new MemoryStore();
        await store.SaveAsync(new RouterLogin("http://192.0.2.9:8081", "operator", "example-only"), default);
        var router = new TestRouter { Reject = true };
        var window = new MainWindow(path, address => new RouterClient(address, router), store);
        window.Show();
        try
        {
            await WaitAsync(() => !store.Exists && window.FindControl<Button>("ConnectButton")!.IsEnabled);
            Assert.Equal(new[] { "GET /auth", "POST /auth" }, router.Requests);
            Assert.True(window.FindControl<ScrollViewer>("RouterPage")!.IsVisible);
            Assert.False(string.IsNullOrWhiteSpace(window.FindControl<TextBlock>("RouterStatus")!.Text));
            Assert.Equal("", window.FindControl<TextBox>("Password")!.Text);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Saved_gateway_login_uses_one_fresh_challenge_when_the_first_exchange_lacks_parameters(bool accepted)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        var login = new RouterLogin("http://192.168.77.1", "operator", "example-only");
        var store = new MemoryStore();
        await store.SaveAsync(login, default);
        var first = new TestRouter { Endpoint = login.Address, DualChallenge = "initial" };
        var second = new TestRouter { Endpoint = login.Address, DualChallenge = "fresh", Reject = !accepted };
        var clients = 0;
        var window = new MainWindow(path, address => new RouterClient(address, ++clients == 1 ? first : second)
        {
            LocalGateways = () => [new(IPAddress.Parse("192.168.77.1"), "Test adapter")]
        }, store);
        try
        {
            window.Show();
            await WaitAsync(() => clients > 0 && window.FindControl<Button>("ConnectButton")!.IsEnabled);
            Assert.Equal(2, clients);
            Assert.Equal(["GET /auth", "POST /auth"], first.Requests);
            Assert.Equal(accepted
                ? new[] { "GET /auth", "POST /auth", "GET /ci/startup-config.txt", "GET /rci/show/running-config" }
                : ["GET /auth", "POST /auth"], second.Requests);
            Assert.Equal(accepted, window.FindControl<Grid>("RoutesPage")!.IsVisible);
            Assert.Equal(accepted, store.AutoRestore);
            Assert.Equal(login, await store.LoadAsync(default));
            Assert.Empty(window.FindControl<TextBox>("Password")!.Text!);
            if (!accepted)
            {
                var status = window.FindControl<TextBlock>("RouterStatus")!.Text;
                Assert.False(string.IsNullOrWhiteSpace(status));
                Assert.DoesNotContain("NDW", status);
                Assert.DoesNotContain(login.Password, status);
                Assert.DoesNotContain(login.Password, window.FindControl<SelectableTextBlock>("ConnectionDetailsText")!.Text);
            }
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task Windows_vault_keeps_the_profile_when_auto_login_is_paused()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.resume");
        var store = new ReconnectStore(path);
        try
        {
            await store.SaveAsync(new RouterLogin("https://example.test", "example", "test-only"), default);
            Assert.True(store.AutoRestore);
            store.SetAutoRestore(false);
            var reopened = new ReconnectStore(path);
            Assert.False(reopened.AutoRestore);
            Assert.Equal("test-only", (await reopened.LoadAsync(default)).Password);
            reopened.SetAutoRestore(true);
            Assert.True(store.AutoRestore);
        }
        finally { await store.ForgetAsync(); }
    }

    [AvaloniaFact]
    public async Task Unauthorized_startup_after_sign_in_keeps_saved_credentials_and_stops_auto_login()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var store = new MemoryStore();
        var login = new RouterLogin("http://192.0.2.9:8081", "operator", "example-only");
        await store.SaveAsync(login, default);
        var router = new TestRouter { RejectStartup = true };
        var window = new MainWindow(path, address => new RouterClient(address, router), store);
        window.Show();
        try
        {
            await WaitAsync(() => !store.AutoRestore && window.FindControl<Button>("ConnectButton")!.IsEnabled);
            Assert.Equal(login, await store.LoadAsync(default));
            Assert.Equal(["GET /auth", "POST /auth", "GET /ci/startup-config.txt"], router.Requests);
            var status = window.FindControl<TextBlock>("RouterStatus")!.Text;
            Assert.Contains("startup-config", status);
            Assert.DoesNotContain("401", status);
            Assert.DoesNotContain(login.Password, status);
            var details = window.FindControl<Expander>("ConnectionDetails")!;
            Assert.True(details.IsVisible);
            Assert.False(details.IsExpanded);
            var diagnostic = window.FindControl<SelectableTextBlock>("ConnectionDetailsText")!.Text;
            Assert.Contains("GET /ci/startup-config.txt · HTTP 401", diagnostic);
            Assert.DoesNotContain("POST /auth", diagnostic);
            Assert.DoesNotContain(login.Password, diagnostic);
            Assert.Empty(window.FindControl<TextBox>("Password")!.Text!);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task Transient_startup_failure_keeps_password_for_manual_retry_on_same_origin_and_account()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var store = new MemoryStore();
        await store.SaveAsync(new RouterLogin("http://192.0.2.9:8081", "operator", "example-only"), default);
        var offline = new TestRouter { Offline = true };
        var first = new MainWindow(path, address => new RouterClient(address, offline), store);
        first.Show();
        try
        {
            await WaitAsync(() => !store.AutoRestore && first.FindControl<Button>("ConnectButton")!.IsEnabled);
            Assert.True(store.Exists);
        }
        finally { first.Close(); }

        var router = new TestRouter();
        var second = new MainWindow(path, address => new RouterClient(address, router), store);
        second.Show();
        try
        {
            Assert.Empty(router.Requests);
            var address = second.FindControl<TextBox>("Address")!;
            var user = second.FindControl<TextBox>("UserName")!;
            var password = second.FindControl<TextBox>("Password")!;
            foreach (var other in new[] { "https://192.0.2.9:8081", "http://192.0.2.10:8081", "http://192.0.2.9:8082" })
            {
                address.Text = other;
                Click(second, "ConnectButton");
                Assert.Empty(router.Requests);
            }
            address.Text = "http://192.0.2.9:8081";
            user.Text = "different";
            Click(second, "ConnectButton");
            Assert.Empty(router.Requests);
            user.Text = "operator";
            Assert.True(string.IsNullOrEmpty(password.Text));
            Click(second, "ConnectButton");
            await WaitAsync(() => second.FindControl<Grid>("RoutesPage")!.IsVisible);
            Assert.True(store.AutoRestore);
            Click(second, "RouterPageButton");
            Click(second, "RefreshRouter");
            await WaitAsync(() => second.ConfiguredRouteCount() == 2);
            Assert.Equal(["GET /auth", "POST /auth", "GET /ci/startup-config.txt", "GET /rci/show/running-config",
                "GET /ci/startup-config.txt", "GET /rci/show/running-config"], router.Requests);
        }
        finally { second.Close(); File.Delete(path); }
    }

    [Fact]
    public async Task Earlier_window_cannot_clear_a_different_router_profile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.resume");
        var first = new ReconnectStore(path);
        var second = new ReconnectStore(path);
        try
        {
            await first.SaveAsync(new RouterLogin("https://first.example", "first", "test-only"), default);
            await second.SaveAsync(new RouterLogin("https://second.example", "second", "test-only"), default);
            await first.ForgetAsync();
            Assert.Equal("https://second.example", (await second.LoadAsync(default)).Address);
        }
        finally { await first.ForgetAsync(); await second.ForgetAsync(); }
    }

    [AvaloniaFact]
    public async Task Manual_login_succeeds_when_secure_storage_is_unavailable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var store = new MemoryStore { CannotSave = true };
        var window = new MainWindow(path, address => new RouterClient(address, new TestRouter()), store);
        window.Show();
        try
        {
            window.FindControl<TextBox>("Address")!.Text = "http://192.0.2.9:8081";
            window.FindControl<TextBox>("UserName")!.Text = "operator";
            window.FindControl<TextBox>("Password")!.Text = "example-only";
            Click(window, "ConnectButton");
            await WaitAsync(() => window.FindControl<Grid>("RoutesPage")!.IsVisible);
            Assert.Equal(1, window.ConfiguredRouteCount());
            Assert.False(store.Exists);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [Fact]
    public async Task Windows_vault_round_trips_only_the_app_profile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.resume");
        var store = new ReconnectStore(path);
        try
        {
            await store.SaveAsync(new RouterLogin("https://router.example:8443", "operator", "test-only\n+密"), default);
            Assert.True(Guid.TryParseExact(await File.ReadAllTextAsync(path), "N", out _));
            var login = await new ReconnectStore(path).LoadAsync(default);
            Assert.Equal("https://router.example:8443", login.Address);
            Assert.Equal("operator", login.Username);
            Assert.Equal("test-only\n+密", login.Password);
        }
        finally { await store.ForgetAsync(); }
        Assert.False(store.Exists);
    }

    private static void Click(Window window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task WaitAsync(Func<bool> done)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!done()) await Task.Delay(10, limit.Token);
    }

    [Theory]
    [InlineData("router.example.org:8443", "https://router.example.org:8443/")]
    [InlineData("https://router.example.org/", "https://router.example.org/")]
    [InlineData("[2001:db8::1]:9443", "https://[2001:db8::1]:9443/")]
    [InlineData("203.0.113.8", "https://203.0.113.8/")]
    public void Remote_addresses_use_https(string input, string expected)
    {
        Assert.True(MainWindow.TryRemoteAddress(input, out var address));
        Assert.Equal(new Uri(expected), address);
    }

    [Theory]
    [InlineData("http://router.example.org")]
    [InlineData("https://operator:secret@router.example.org")]
    [InlineData("router.example.org/admin/..")]
    [InlineData("router.example.org?key=secret")]
    [InlineData("router.example.org#section")]
    [InlineData("router.example.org:0")]
    [InlineData("router.example.org:65536")]
    [InlineData("")]
    public void Remote_addresses_reject_unsafe_or_invalid_input(string input) =>
        Assert.False(MainWindow.TryRemoteAddress(input, out _));

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_history_and_sessions_are_separate_from_local_reconnect(bool restoreLast)
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var store = new MemoryStore();
        const string local = "http://192.0.2.9:8081";
        const string first = "https://first.example.org:8443";
        const string second = "https://second.example.org";
        var login = new RouterLogin(local, "operator", "local-only");
        await store.SaveAsync(login, default);
        if (restoreLast)
            new RouterProfilesFile(path + ".routers.json").Write([new(Guid.NewGuid(), "Home", local, "operator", false, false, false)]);
        var router = new TestRouter();
        var remotes = new List<Uri>();
        MainWindow Open() => new(path, address =>
        {
            if (address == new Uri(local)) return new RouterClient(address, router);
            remotes.Add(address);
            return new RouterClient(address, new TestRouter { Endpoint = address.GetLeftPart(UriPartial.Authority) });
        }, store);
        var window = Open();
        try
        {
            window.Show();
            await WaitAsync(() => window.FindControl<Grid>("RoutesPage")!.IsVisible);
            Click(window, "RouterPageButton");
            if (restoreLast)
            {
                window.FindControl<CheckBox>("RestoreLastRouter")!.IsChecked = true;
                Assert.Equal(MainWindow.Strings.GetString("RestoreLastRouterLocal"),
                    window.FindControl<TextBlock>("RestoreLastRouterHint")!.Text);
                window.Close();
                router.Requests.Clear();
                window = Open();
                window.Show();
                await WaitAsync(() => window.FindControl<Grid>("RoutesPage")!.IsVisible);
                Assert.Single(router.Requests, request => request == "POST /auth");
                Click(window, "RouterPageButton");
            }
            Click(window, "SwitchRouter");
            var mode = window.FindControl<CheckBox>("RemoteMode")!;
            var password = window.FindControl<TextBox>("Password")!;
            var address = window.FindControl<TextBox>("Address")!;
            password.Text = "local-only";
            mode.IsChecked = true;
            Assert.Empty(password.Text!);
            Assert.Null(password.Watermark);
            Assert.False(window.FindControl<Button>("FindButton")!.IsEnabled);
            address.Text = "http://first.example.org";
            password.Text = "remote-only";
            Click(window, "ConnectButton");
            Assert.Empty(remotes);
            address.Text = "first.example.org:8443";
            Assert.Empty(password.Text!);
            Click(window, "ConnectButton");
            Assert.Empty(remotes);
            foreach (var endpoint in new[] { first, second })
            {
                address.Text = endpoint[8..];
                window.FindControl<TextBox>("UserName")!.Text = "operator";
                password.Text = "remote-only";
                Click(window, "ConnectButton");
                await WaitAsync(() => window.FindControl<Grid>("RoutesPage")!.IsVisible);
                Assert.Equal(new Uri(endpoint), remotes.Last());
                Assert.Contains(new Uri(endpoint).Authority, window.FindControl<TextBlock>("ConnectionState")!.Text);
                Click(window, "RouterPageButton");
                if (endpoint == first) Click(window, "SwitchRouter");
            }
            Assert.Equal(new[] { second, first }, await File.ReadAllLinesAsync(path + ".remote"));
            Assert.Equal(local, await File.ReadAllTextAsync(path));
            Click(window, "DisconnectButton");
            Assert.Equal(login, await store.LoadAsync(default));
            Assert.True(store.AutoRestore);
            window.Close();
            router.Requests.Clear();
            window = Open();
            window.Show();
            if (restoreLast)
            {
                Assert.Empty(router.Requests);
                Assert.Equal(2, remotes.Count);
                Assert.True(window.FindControl<CheckBox>("RemoteMode")!.IsChecked);
                Assert.Equal(second, window.FindControl<TextBox>("Address")!.Text);
                Assert.Equal(MainWindow.Strings.GetString("RestoreLastRouterRemote"),
                    window.FindControl<TextBlock>("RestoreLastRouterHint")!.Text);
                Assert.Empty(window.FindControl<TextBox>("Password")!.Text!);
                Click(window, "ForgetRouter");
                window.Close();
                window = Open();
                window.Show();
                Assert.Empty(router.Requests);
                Assert.Equal(2, remotes.Count);
                Assert.False(window.FindControl<CheckBox>("RemoteMode")!.IsChecked);
                Assert.Equal(login, await store.LoadAsync(default));
                return;
            }
            await WaitAsync(() => window.FindControl<Grid>("RoutesPage")!.IsVisible);
            Assert.Equal(2, remotes.Count);
            Assert.False(window.FindControl<CheckBox>("RemoteMode")!.IsChecked);
            Click(window, "RouterPageButton");
            Click(window, "SwitchRouter");
            window.FindControl<CheckBox>("RemoteMode")!.IsChecked = true;
            var history = window.FindControl<ComboBox>("RecentRouters")!;
            Assert.Equal(second, history.SelectedItem);
            history.SelectedIndex = 1;
            Assert.Equal(first, window.FindControl<TextBox>("Address")!.Text);
            Click(window, "ForgetRouter");
            Assert.Equal(new[] { second }, await File.ReadAllLinesAsync(path + ".remote"));
            window.FindControl<CheckBox>("RemoteMode")!.IsChecked = false;
            Assert.Equal(local, window.FindControl<TextBox>("Address")!.Text);
            Assert.Equal("operator", window.FindControl<TextBox>("UserName")!.Text);
            Assert.True(window.FindControl<Button>("FindButton")!.IsEnabled);
        }
        finally
        {
            window.Close();
            File.Delete(path);
            File.Delete(path + ".remote");
            File.Delete(path + ".routers.json");
            File.Delete(path + ".last-router");
        }
    }

    [AvaloniaTheory]
    [InlineData("invalid")]
    [InlineData("b182c9ebd7684a7cb66025e63606148c")]
    public async Task Damaged_or_missing_last_profile_never_uses_an_unrelated_local_login(string value)
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var store = new MemoryStore();
        await store.SaveAsync(new RouterLogin("http://192.0.2.9:8081", "operator", "local-only"), default);
        File.WriteAllText(path + ".last-router", value);
        var router = new TestRouter();
        var window = new MainWindow(path, address => new RouterClient(address, router), store);
        try
        {
            window.Show();
            Assert.Empty(router.Requests);
            Assert.True(window.FindControl<CheckBox>("RestoreLastRouter")!.IsChecked);
            Assert.Equal(value == "invalid", window.FindControl<TextBlock>("RestoreLastRouterWarning")!.IsVisible);
            Assert.Equal(value != "invalid", window.FindControl<TextBlock>("RestoreLastRouterHint")!.IsVisible);
            Assert.True(store.AutoRestore);
        }
        finally { window.Close(); File.Delete(path + ".last-router"); File.Delete(path); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_remote_login_preserves_local_credentials_and_does_not_add_history(bool dnsError)
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var store = new MemoryStore();
        var login = new RouterLogin("http://192.0.2.9:8081", "operator", "local-only");
        await store.SaveAsync(login, default);
        var remote = new TestRouter { Endpoint = "https://remote.example.org", Reject = true, DnsError = dnsError };
        var window = new MainWindow(path, address => new RouterClient(address,
            address.Scheme == "https" ? remote : new TestRouter()), store);
        try
        {
            window.Show();
            await WaitAsync(() => window.FindControl<Grid>("RoutesPage")!.IsVisible);
            Click(window, "RouterPageButton");
            Click(window, "SwitchRouter");
            window.FindControl<CheckBox>("RemoteMode")!.IsChecked = true;
            window.FindControl<TextBox>("Address")!.Text = remote.Endpoint;
            window.FindControl<TextBox>("UserName")!.Text = "operator";
            const string remotePassword = "rejected-remote-password";
            window.FindControl<TextBox>("Password")!.Text = remotePassword;
            Click(window, "ConnectButton");
            await WaitAsync(() => window.FindControl<Button>("ConnectButton")!.IsEnabled);
            Assert.Equal(dnsError ? new[] { "GET /auth" } : ["GET /auth", "POST /auth"], remote.Requests);
            var message = window.FindControl<TextBlock>("RouterStatus")!.Text;
            Assert.False(string.IsNullOrWhiteSpace(message));
            Assert.DoesNotContain("POST /auth", message);
            Assert.DoesNotContain("401", message);
            Assert.DoesNotContain(remotePassword, message);
            Assert.DoesNotContain(login.Password, message);
            var details = window.FindControl<Expander>("ConnectionDetails")!;
            Assert.Equal(!dnsError, details.IsVisible);
            Assert.False(details.IsExpanded);
            if (dnsError) Assert.Contains("DNS", message);
            else
            {
                var diagnostic = window.FindControl<SelectableTextBlock>("ConnectionDetailsText")!.Text;
                Assert.Contains("POST /auth · HTTP 401", diagnostic);
                Assert.DoesNotContain(remotePassword, diagnostic);
                Assert.DoesNotContain(login.Password, diagnostic);
            }
            Assert.DoesNotContain("remote.example.org", message);
            Assert.False(File.Exists(path + ".remote"));
            Assert.Equal(login, await store.LoadAsync(default));
            Assert.True(store.AutoRestore);
            Assert.Empty(window.FindControl<TextBox>("Password")!.Text!);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".remote"); }
    }

    private sealed class MemoryStore : IReconnectStore
    {
        private RouterLogin? login;
        public bool CannotSave { get; init; }
        public bool Exists => login != null;
        public bool AutoRestore { get; private set; }
        public void SetAutoRestore(bool enabled) => AutoRestore = enabled && Exists;
        public Task<RouterLogin> LoadAsync(CancellationToken token) => Task.FromResult(login!);
        public Task SaveAsync(RouterLogin value, CancellationToken token)
        {
            if (CannotSave) throw new IOException("Cannot access test storage.");
            login = value;
            AutoRestore = true;
            return Task.CompletedTask;
        }
        public Task ForgetAsync() { login = null; AutoRestore = false; return Task.CompletedTask; }
    }

    private sealed class TestRouter : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string Endpoint { get; init; } = "http://192.0.2.9:8081";
        public string? DualChallenge { get; init; }
        public bool Reject { get; init; }
        public bool RejectStartup { get; init; }
        public bool DnsError { get; init; }
        public bool Offline { get; init; }
        private string configuration = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(Endpoint, request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Requests.Add($"{request.Method} {request.RequestUri.AbsolutePath}");
            if (DnsError) throw new HttpRequestException(HttpRequestError.NameResolutionError, Endpoint);
            if (Offline) throw new HttpRequestException("Test router is offline.");
            if (request.RequestUri.AbsolutePath == "/ci/startup-config.txt")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                if (RejectStartup) return new(HttpStatusCode.Unauthorized);
                configuration += "ip route default ISP\n";
                return new(HttpStatusCode.OK) { Content = new StringContent(configuration) };
            }
            if (request.RequestUri.AbsolutePath == "/rci/show/running-config")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = configuration.Split('\n') }) };
            }
            Assert.Equal("/auth", request.RequestUri.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                using var form = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
                Assert.Equal("operator", form!.RootElement.GetProperty("login").GetString());
                if (DualChallenge == "initial")
                {
                    Assert.True(form.RootElement.TryGetProperty("nonce", out _));
                    Assert.Equal(2, form.RootElement.EnumerateObject().Count());
                    var missing = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    missing.Headers.TryAddWithoutValidation("WWW-Authenticate", "x-ndw4-interactive endpoint=\"/auth\"");
                    return missing;
                }
                if (DualChallenge == "fresh")
                {
                    var digest = Convert.ToHexStringLower(MD5.HashData("operator:Keenetic:example-only"u8));
                    var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(DualChallenge + digest)));
                    Assert.Equal(expected, form.RootElement.GetProperty("password").GetString());
                }
                return new(Reject ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
            }
            var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            response.Headers.Add("X-NDM-Realm", "Keenetic");
            response.Headers.Add("X-NDM-Challenge", DualChallenge ?? "xyz");
            if (DualChallenge != null)
            {
                response.Headers.TryAddWithoutValidation("WWW-Authenticate", $"x-ndw2-interactive realm=\"Keenetic\" challenge=\"{DualChallenge}\"");
                response.Headers.TryAddWithoutValidation("WWW-Authenticate", "x-ndw4-interactive endpoint=\"/auth\" data=\"e30=\"");
            }
            return response;
        }
    }
}
