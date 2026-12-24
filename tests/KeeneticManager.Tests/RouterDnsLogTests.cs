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

public sealed class RouterDnsLogTests
{
    private static readonly Uri Address = new("https://router.example.org");
    private static object Entry(string message, string ident = "ndnproxy", string timestamp = "Dec 14 09:00:00") =>
        new { ident, timestamp, message = new { message } };

    private static readonly Dictionary<int, object> Idle = new()
    {
        [1] = Entry("[1A2B] domain 'idle.example.'."),
        [2] = Entry("[1A2B] from 192.0.2.7 to 192.0.2.1 via Bridge0, device 1, mac (none)."),
        [3] = Entry("unrelated", "ndm")
    };

    private static readonly Dictionary<int, object> Activity = new(Idle)
    {
        [7] = Entry("[CAFE] from 192.0.2.8 to 192.0.2.1 via Bridge0"),
        [4] = Entry("[00AF] domain 'app.example.'."),
        [5] = Entry("[CAFE] domain 'other.example.'."),
        [6] = Entry("[00AF] from 192.0.2.7 to 192.0.2.1 via Bridge0"),
        [8] = Entry("query[AAAA] idle.example from 192.0.2.7", "dnsmasq")
    };

    [Fact]
    public async Task Utf8_log_with_a_bom_preserves_international_domain_names()
    {
        var device = new Device(new Dictionary<int, object>
        {
            [1] = Entry("query[A] пример.рф from 192.0.2.7", "dnsmasq")
        }) { IncludeBom = true };
        using var client = new RouterClient(Address, device);
        var result = await client.ReadDnsLogAsync(null, default);
        Assert.Equal("xn--e1afmkfd.xn--p1ai", Assert.Single(result.Queries.Observe("192.0.2.7", null)).Domain);
    }

    [Fact]
    public async Task Reads_only_new_events_and_pairs_interleaved_clients_in_id_order()
    {
        var device = new Device(Idle, Activity);
        using var client = new RouterClient(Address, device);
        var baseline = await client.ReadDnsLogAsync(null, default);
        var delta = await client.ReadDnsLogAsync(baseline, default);
        Assert.Equal(1, baseline.Queries.Accepted);
        Assert.Equal(3, delta.Queries.Accepted);
        var rows = delta.Queries.Observe("192.0.2.7", baseline.Queries);
        Assert.Equal(["app.example", "idle.example"], rows.Select(row => row.Domain));
        Assert.Equal(1, rows.Last().BackgroundQueries);
        Assert.Equal("other.example", Assert.Single(delta.Queries.Observe("192.0.2.8", null)).Domain);
        Assert.Equal(2, device.Reads);
    }

    [Fact]
    public async Task Unrelated_messages_loopback_and_unmatched_pairs_are_not_attributed_to_clients()
    {
        using var client = new RouterClient(Address, new Device(new Dictionary<int, object>
        {
            [1] = Entry("[ABCD] domain 'wrong.example.'.", "ndm"),
            [2] = Entry("[ABCD] from 192.0.2.7 to 192.0.2.1"),
            [3] = Entry("[0001] domain 'router.example.'."),
            [4] = Entry("[0001] from 127.0.0.1 to 127.0.0.1"),
            [5] = Entry("[0010] domain 'expired.example.'."),
            [6] = Entry("[0010] from 192.0.2.7 to 192.0.2.1", timestamp: "Dec 14 09:00:10"),
            [7] = Entry("[1234] domain 'incomplete.example.'."),
            [8] = Entry("query[A] unrelated.example from 192.0.2.7", "ndm")
        }));
        var snapshot = await client.ReadDnsLogAsync(null, default);
        Assert.Empty(snapshot.Queries.Clients);
        Assert.Equal(3, snapshot.Queries.Skipped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_or_replaced_boundary_rejects_comparison(bool replace)
    {
        var later = new Dictionary<int, object>(Activity);
        if (replace) later[3] = Entry("different");
        else later.Remove(3);
        using var client = new RouterClient(Address, new Device(Idle, later));
        var baseline = await client.ReadDnsLogAsync(null, default);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadDnsLogAsync(baseline, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
    }

    [Fact]
    public async Task Unsupported_response_does_not_look_like_an_empty_log()
    {
        using var client = new RouterClient(Address, new Device("unexpected"));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadDnsLogAsync(null, default));
        Assert.Equal(RouterError.InvalidResponse, error.Kind);
    }

    [Fact]
    public async Task Denied_or_cancelled_log_reads_do_not_retry()
    {
        using var client = new RouterClient(Address, new Denied());
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ReadDnsLogAsync(null, default));
        Assert.Equal(RouterError.AccessDenied, error.Kind);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.ReadDnsLogAsync(null, new CancellationToken(true)));
    }

    private sealed class Denied : HttpMessageHandler
    {
        private int attempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(1, ++attempts);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }
    }

    [AvaloniaFact]
    public async Task Desktop_reads_on_demand_and_transfers_only_selected_domains()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var device = new Device(new Dictionary<int, object>(), Idle, Activity);
        var window = new MainWindow(path, address => new RouterClient(address, device),
            resolveDomain: (_, _) => throw new Exception("Unexpected lookup."));
        void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        window.Show();
        try
        {
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("ServicesPageButton");
            window.FindControl<Button>("CreateService")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<Expander>("ImportSources")!.IsExpanded = true;
            window.FindControl<Expander>("DnsLogEditor")!.IsExpanded = true;
            Assert.Equal(0, device.Reads);
            var read = window.FindControl<Button>("ReadRouterDns")!;
            var compare = window.FindControl<Button>("CompareRouterDns")!;
            Assert.False(compare.IsEnabled);
            Click("ReadRouterDns");
            while (!read.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.False(window.FindControl<StackPanel>("DnsLogResults")!.IsVisible);
            Assert.True(compare.IsEnabled);
            Click("ReadRouterDns");
            while (!read.IsEnabled) await Task.Delay(10, timeout.Token);
            Click("CompareRouterDns");
            while (!read.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.False(compare.IsEnabled);
            Assert.Equal(3, device.Reads);
            var rows = window.FindControl<StackPanel>("DnsRows")!;
            Assert.Equal(2, rows.Children.Count);
            rows.Children.OfType<CheckBox>().First().IsChecked = true;
            Click("AddDnsDomains");
            Assert.Equal("app.example", window.FindControl<TextBox>("CustomDomains")!.Text);
            Assert.Empty(rows.Children);
        }
        finally { window.Close(); File.Delete(path); }
    }

    private sealed class Device(params object[] logs) : HttpMessageHandler
    {
        private const string Configuration = "interface VPN\nexit";
        public bool IncludeBom { get; init; }
        public int Reads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": return new(HttpStatusCode.OK);
                case "/ci/startup-config.txt":
                    return new(HttpStatusCode.OK) { Content = new StringContent(Configuration) };
                case "/rci/show/running-config":
                    Assert.Equal(HttpMethod.Get, request.Method);
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = Configuration.Split('\n') }) };
                case "/rci/show":
                    Assert.Equal(HttpMethod.Post, request.Method);
                    using (var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var item = Assert.Single(json!.RootElement.EnumerateArray());
                        var property = Assert.Single(item.EnumerateObject());
                        Assert.Equal("log", property.Name);
                        var option = Assert.Single(property.Value.EnumerateObject());
                        Assert.Equal("once", option.Name);
                        Assert.True(option.Value.GetBoolean());
                    }
                    var body = JsonContent.Create(new[] { new { log = logs[Reads++] } });
                    if (!IncludeBom) return new(HttpStatusCode.OK) { Content = body };
                    using (body)
                        return new(HttpStatusCode.OK) { Content = new ByteArrayContent([0xef, 0xbb, 0xbf, .. await body.ReadAsByteArrayAsync(token)]) };
                default: throw new InvalidOperationException("Unexpected endpoint.");
            }
        }
    }
}
