using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class SessionRenewalTests
{
    private static readonly Uri Address = new("http://192.0.2.1:8080/");

    [Fact]
    public async Task Parallel_reads_share_one_fresh_challenge_and_keep_the_snapshot()
    {
        var device = new Device { Parallel = true };
        using var client = new RouterClient(Address, device, TimeSpan.FromSeconds(5));
        await client.ReadStartupConfigurationAsync("admin", "test-only");
        var first = client.ReadActiveRoutesAsync();
        var second = client.ReadActiveRoutesAsync();
        foreach (var routes in await Task.WhenAll(first, second))
            Assert.Equal("PPPoE0", Assert.Single(routes).Exit);
        Assert.Equal(2, device.Logins);
        Assert.Equal(4, device.RouteReads);
        Assert.Equal(1, device.StartupReads);
        Assert.Equal(0, device.RunningReads);
        Assert.Equal(0, device.Writes);
    }

    [Theory]
    [InlineData("denied", 1, 1, RouterError.AccessDenied)]
    [InlineData("realm", 1, 1, RouterError.AuthenticationFailed)]
    [InlineData("rejected", 2, 1, RouterError.AuthenticationFailed)]
    [InlineData("expired", 2, 2, RouterError.AuthenticationFailed)]
    public async Task Renewal_is_bounded_and_never_attempted_for_permission_errors(
        string fault, int logins, int reads, RouterError expected)
    {
        var device = new Device { Fault = fault };
        using var client = new RouterClient(Address, device);
        int expired = 0;
        client.SessionExpired += () => expired++;
        await client.ReadStartupConfigurationAsync("admin", "test-only");
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadActiveRoutesAsync());
        Assert.Equal(expected, error.Kind);
        Assert.Equal(logins, device.Logins);
        Assert.Equal(reads, device.RouteReads);
        Assert.Equal(fault == "denied" ? 0 : 1, expired);
        await Assert.ThrowsAsync<RouterException>(() => client.ReadActiveRoutesAsync());
        Assert.Equal(logins, device.Logins);
    }

    [Fact]
    public async Task A_later_expiry_can_renew_again_without_rereading_the_startup_file()
    {
        var device = new Device();
        using var client = new RouterClient(Address, device);
        await client.ReadStartupConfigurationAsync("admin", "test-only");
        await client.ReadActiveRoutesAsync();
        device.RouteReads = 0;
        await client.ReadActiveRoutesAsync();
        Assert.Equal(3, device.Logins);
        Assert.Equal(1, device.StartupReads);
    }

    [Fact]
    public async Task A_rejected_write_is_never_replayed()
    {
        var device = new Device();
        using var client = new RouterClient(Address, device);
        await client.ReadStartupConfigurationAsync("admin", "test-only");
        using var result = await client.SendLiveCommandAsync("system configuration save", default);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        Assert.Equal(1, device.Writes);
        Assert.Equal(1, device.Logins);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Zone_read_renews_silently_or_offers_login_without_losing_the_plan(bool rejected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"session-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var device = new Device { Fault = rejected ? "rejected" : "" };
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        async Task Wait(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(10, timeout.Token);
        }
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "test-only";
            Click("ConnectButton");
            await Wait(() => Find<Grid>("RoutesPage").IsVisible);
            Assert.Equal(1, device.RunningReads);
            Click("ShowRouteTable");
            Find<ComboBox>("TargetExit").SelectedItem = "PPPoE0";
            Find<TextBox>("NewNetwork").Text = "198.51.100.0/24";
            Click("StageAddition");
            var plans = Find<ListBox>("PlanList");
            var plan = Assert.Single(plans.Items.Cast<PlanRow>());
            var state = Find<TextBlock>("ConnectionState");
            Click("ZonesPageButton");
            if (!rejected)
            {
                await Wait(() => Find<TextBlock>("ZoneIntro").Text?.Contains("PPPoE0") == true);
                Assert.Contains("Подключено", state.Text);
                Assert.Equal(1, device.StartupReads);
                Assert.Equal(2, device.RouteReads);
            }
            else
            {
                await Wait(() => state.Text == "Отключено");
                Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
                Assert.True(Find<ScrollViewer>("RouterPage").IsVisible);
                Assert.False(Find<Button>("ZonesPageButton").IsEnabled);
                Assert.False(Find<Button>("VpnPageButton").IsEnabled);
                Assert.True(Find<Button>("PlanPageButton").IsEnabled);
                Find<Button>("PlanPageButton").Press();
                Assert.True(Find<Grid>("PlanPage").IsVisible);
                Click("RouterPageButton");
                Assert.True(Find<StackPanel>("RouterLoginForm").IsVisible);
                Assert.True(Find<Button>("ConnectButton").IsEnabled);
                Find<TextBox>("Password").Text = "test-only";
                device.Fault = "changed";
                Click("ConnectButton");
                await Wait(() => Find<Button>("ConnectButton").IsEnabled);
                Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
                Assert.Equal(plan, Assert.Single(plans.Items.Cast<PlanRow>()));
                Assert.Contains("отличается от снимка", Find<TextBlock>("RouterStatus").Text);
                Assert.Equal(1, device.RunningReads);
                Find<TextBox>("Password").Text = "test-only";
                device.Fault = "";
                Click("ConnectButton");
                await Wait(() => Find<Grid>("PlanPage").IsVisible);
                Assert.Contains("Подключено", state.Text);
                Assert.Equal(2, device.RunningReads);
            }
            Assert.Equal(plan, Assert.Single(plans.Items.Cast<PlanRow>()));
            Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.Equal(0, device.Writes);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    private sealed class Device : HttpMessageHandler
    {
        private readonly TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? lastProof;
        private string configuration = "";
        public bool Parallel { get; init; }
        public string Fault { get; set; } = "";
        public int Logins, RouteReads, StartupReads, RunningReads, Writes;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(Address.Authority, request.RequestUri!.Authority);
            switch (request.RequestUri.AbsolutePath)
            {
                case "/auth" when request.Method == HttpMethod.Get:
                    var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    challenge.Headers.Add("X-NDM-Realm", Logins > 0 && Fault == "realm" ? "Other" : "Keenetic");
                    challenge.Headers.Add("X-NDM-Challenge", $"test-{Logins}");
                    return challenge;
                case "/auth":
                    using (var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        Assert.Equal("admin", json!.RootElement.GetProperty("login").GetString());
                        var proof = json.RootElement.GetProperty("password").GetString();
                        Assert.NotEqual(lastProof, proof);
                        lastProof = proof;
                    }
                    return new(++Logins > 1 && Fault == "rejected" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
                case "/ci/startup-config.txt":
                    StartupReads++;
                    configuration = "interface PPPoE0\nip route default PPPoE0" +
                        (Fault == "changed" ? "\nip route 192.0.2.0/24 PPPoE0" : "");
                    return new(HttpStatusCode.OK) { Content = new StringContent(configuration) };
                case "/rci/show/running-config":
                    Assert.Equal(HttpMethod.Get, request.Method);
                    RunningReads++;
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = configuration.Split('\n') }) };
                case "/rci/show/ip/route":
                    var count = Interlocked.Increment(ref RouteReads);
                    if (Fault == "denied") return new(HttpStatusCode.Forbidden);
                    if (count <= (Parallel ? 2 : 1) || Fault != "")
                    {
                        if (Parallel && count == 1) await both.Task.WaitAsync(token);
                        else both.TrySetResult();
                        return new(HttpStatusCode.Unauthorized);
                    }
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new { destination = "default", @interface = "PPPoE0" } }) };
                default:
                    Writes++;
                    return new(HttpStatusCode.Unauthorized);
            }
        }
    }
}
