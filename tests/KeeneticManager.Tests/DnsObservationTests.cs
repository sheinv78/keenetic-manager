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

public sealed class DnsObservationTests : IDisposable
{
    private static readonly Uri Address = new("http://192.0.2.1/");
    private static readonly IPAddress DeviceIp = IPAddress.Parse("192.0.2.7");
    private const string Startup = "interface VPN\nexit\ndns-proxy\n    cache-size 100\nexit";
    private const string Enable = "dns-proxy debug";
    private const string Disable = "no dns-proxy debug";
    private readonly string path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
    private string Marker
    {
        get
        {
            using var client = new RouterClient(Address, new Device());
            return client.RecoveryFile(path);
        }
    }

    public void Dispose()
    {
        File.Delete(path);
        File.Delete(Marker);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_stop_filters_other_clients_and_preserves_initial_debug(bool alreadyEnabled)
    {
        var device = new Device { Debug = alreadyEnabled };
        using var client = new RouterClient(Address, device);
        using var stop = new CancellationTokenSource();
        var result = await client.ObserveDnsAsync(path, DeviceIp, () =>
        {
            Assert.True(device.Debug);
            Assert.Equal(!alreadyEnabled, File.Exists(Marker));
            stop.Cancel();
        }, stop.Token);
        Assert.Equal(["192.0.2.7"], result.Clients);
        Assert.Equal("app.example", Assert.Single(result.Observe(DeviceIp.ToString(), null)).Domain);
        Assert.Equal(alreadyEnabled, device.Debug);
        Assert.Equal(alreadyEnabled ? Array.Empty<string>() : [Enable, Disable], device.Commands);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task Device_names_and_hostname_fallback_display_utf8_without_changing_the_address()
    {
        foreach (var name in new[] { @"\xd0\x94\xd0\xbe\xd0\xbc", "Дом", "" })
        {
            using var client = new RouterClient(Address, new Device { HostName = name });
            var device = Assert.Single(await client.ReadHostsAsync(default));
            Assert.Equal("Дом · 192.0.2.7", device.ToString());
            Assert.Equal(DeviceIp.ToString(), device.Address);
        }
    }

    [Fact]
    public async Task Timer_restores_without_a_stop_request_and_retries_a_lost_response()
    {
        var device = new Device { DisableFailures = 1 };
        using var client = new RouterClient(Address, device);
        await client.ObserveDnsAsync(path, DeviceIp, () => { }, default, TimeSpan.FromMilliseconds(200))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(device.Debug);
        Assert.Equal([Enable, Disable, Disable], device.Commands);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task Lost_enable_response_still_restores_and_skips_observation()
    {
        var device = new Device { LoseEnable = true };
        using var client = new RouterClient(Address, device);
        await Assert.ThrowsAsync<RouterException>(() => client.ObserveDnsAsync(path, DeviceIp,
            () => Assert.Fail("Unexpected observation."), default));
        Assert.False(device.Debug);
        Assert.Equal([Enable, Disable], device.Commands);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task A_prompt_without_an_actual_change_is_rejected()
    {
        var device = new Device { IgnoreEnable = true };
        using var client = new RouterClient(Address, device);
        await Assert.ThrowsAsync<RouterException>(() => client.ObserveDnsAsync(path, DeviceIp,
            () => Assert.Fail("Unexpected observation."), default));
        Assert.False(device.Debug);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task Recovery_requires_same_router_and_configuration_and_never_saves()
    {
        var device = new Device { DisableFailures = 3 };
        using var stop = new CancellationTokenSource();
        using (var client = new RouterClient(Address, device))
            await Assert.ThrowsAsync<RouterException>(() => client.ObserveDnsAsync(path, DeviceIp, stop.Cancel, stop.Token));
        Assert.True(device.Debug);
        Assert.Equal(32, new FileInfo(Marker).Length);
        using var other = new RouterClient(new Uri("http://192.0.2.2/"), new Device());
        await other.RecoverDnsAsync(path, Startup, default);
        Assert.True(File.Exists(Marker));
        var reconnected = new Device { Debug = true };
        using var next = new RouterClient(Address, reconnected);
        await Assert.ThrowsAsync<RouterException>(() => next.RecoverDnsAsync(path, Startup + "\ninterface ISP", default));
        Assert.Empty(reconnected.Commands);
        Assert.True(File.Exists(Marker));
        await next.RecoverDnsAsync(path, Startup, default);
        Assert.Equal([Disable], reconnected.Commands);
        Assert.False(reconnected.Debug);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task Unsaved_edits_stop_before_debug_is_enabled()
    {
        var device = new Device { Changed = true };
        using var client = new RouterClient(Address, device);
        await Assert.ThrowsAsync<RouterException>(() => client.ObserveDnsAsync(path, DeviceIp,
            () => Assert.Fail("Unexpected observation."), default));
        Assert.Empty(device.Commands);
        Assert.False(File.Exists(Marker));
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Window_stops_before_close_or_displays_only_the_selected_device(bool close)
    {
        var device = new Device();
        var window = new MainWindow(path, address => new RouterClient(address, device));
        void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        window.Show();
        try
        {
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, limit.Token);
            Click("ServicesPageButton");
            window.FindControl<Button>("CreateService")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<Expander>("ImportSources")!.IsExpanded = true;
            window.FindControl<Expander>("DnsLogEditor")!.IsExpanded = true;
            Click("LoadHosts");
            var hosts = window.FindControl<ComboBox>("ObservationHost")!;
            while (hosts.ItemCount == 0) await Task.Delay(10, limit.Token);
            Assert.Single(hosts.Items);
            hosts.SelectedIndex = 0;
            Assert.Equal(DeviceIp.ToString(), window.FindControl<TextBox>("ObservationIp")!.Text);
            Assert.True(window.FindControl<Button>("StartObservation")!.IsEnabled);
            Click("StartObservation");
            while (!device.Debug) await Task.Delay(10, limit.Token);
            Assert.False(window.FindControl<Button>("RouterPageButton")!.IsEnabled);
            if (close)
            {
                window.Close();
                while (window.IsVisible) await Task.Delay(10, limit.Token);
            }
            else
            {
                Click("StopObservation");
                var rows = window.FindControl<StackPanel>("DnsRows")!;
                while (rows.Children.Count == 0) await Task.Delay(10, limit.Token);
                Assert.Single(rows.Children.OfType<CheckBox>()).IsChecked = true;
                Click("AddDnsDomains");
                Assert.Equal("app.example", window.FindControl<TextBox>("CustomDomains")!.Text);
                Assert.True(window.FindControl<Button>("RouterPageButton")!.IsEnabled);
            }
            Assert.False(device.Debug);
            Assert.False(File.Exists(Marker));
            Assert.Equal([Enable, Disable], device.Commands);
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public async Task Failed_cleanup_keeps_window_open_until_retry()
    {
        var device = new Device { DisableFailures = 3 };
        var window = new MainWindow(path, address => new RouterClient(address, device));
        void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        window.Show();
        try
        {
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, limit.Token);
            Click("ServicesPageButton");
            window.FindControl<TextBox>("ObservationIp")!.Text = DeviceIp.ToString();
            Click("StartObservation");
            while (!device.Debug) await Task.Delay(10, limit.Token);
            window.Close();
            var warning = window.FindControl<TextBlock>("RecoveryWarning")!;
            while (!warning.IsVisible) await Task.Delay(10, limit.Token);
            Assert.True(window.IsVisible);
            Assert.True(File.Exists(Marker));
            Assert.False(window.FindControl<Button>("StartObservation")!.IsEnabled);
            Click("RetryRestore");
            while (warning.IsVisible) await Task.Delay(10, limit.Token);
            Assert.False(device.Debug);
            Assert.False(File.Exists(Marker));
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    [AvaloniaFact]
    public async Task Reconnecting_restores_debug_before_showing_the_new_snapshot()
    {
        var offline = new Device { DisableFailures = 3 };
        using var stop = new CancellationTokenSource();
        using (var client = new RouterClient(Address, offline))
            await Assert.ThrowsAsync<RouterException>(() => client.ObserveDnsAsync(path, DeviceIp, stop.Cancel, stop.Token));
        var back = new Device { Debug = true };
        var window = new MainWindow(path, address => new RouterClient(address, back));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        window.Show();
        try
        {
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            window.FindControl<Button>("ConnectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, limit.Token);
            Assert.False(back.Debug);
            Assert.Equal([Disable], back.Commands);
            Assert.False(File.Exists(Marker));
            Assert.False(window.FindControl<TextBlock>("RecoveryWarning")!.IsVisible);
        }
        finally { window.Close(); }
    }

    private sealed class Device : HttpMessageHandler
    {
        public string HostName { get; init; } = "Phone";
        public bool Debug { get; set; }
        public bool LoseEnable { get; init; }
        public bool IgnoreEnable { get; init; }
        public bool Changed { get; init; }
        public int DisableFailures { get; set; }
        public List<string> Commands { get; } = [];
        private int reads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/rci/show/ip/hotspot":
                    response.Content = JsonContent.Create(new { host = new[]
                    {
                        new { active = true, ip = "192.0.2.7", name = HostName, hostname = @"\xd0\x94\xd0\xbe\xd0\xbc" },
                        new { active = false, ip = "192.0.2.9", name = "Other", hostname = "" }
                    } });
                    break;
                case "/ci/startup-config.txt": response.Content = new StringContent(Startup); break;
                case "/rci/show/running-config":
                    var text = Debug ? Startup.Replace("dns-proxy\n", "dns-proxy\n    debug\n") : Startup;
                    if (Changed) text += "\ninterface ISP";
                    response.Content = JsonContent.Create(new { message = text.Split('\n') });
                    break;
                case "/rci/show":
                    var log = new Dictionary<int, object> { [1] = new { ident = "ndm", message = "started" } };
                    if (reads++ > 0)
                    {
                        log[2] = new { ident = "dnsmasq", message = "query[A] app.example from 192.0.2.7" };
                        log[3] = new { ident = "dnsmasq", message = "query[A] other.example from 192.0.2.8" };
                    }
                    response.Content = JsonContent.Create(new[] { new { log } });
                    break;
                case "/rci/":
                    using (var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = body!.RootElement.GetProperty("parse").GetString()!;
                        Assert.Contains(command, new[] { Enable, Disable });
                        Commands.Add(command);
                        if (command == Disable && DisableFailures-- > 0) throw new HttpRequestException();
                        Debug = command == Enable && !IgnoreEnable;
                        if (command == Enable && LoseEnable) throw new HttpRequestException();
                    }
                    response.Content = JsonContent.Create(new { parse = new { prompt = "(config)" } });
                    break;
                default: Assert.Fail("Unexpected endpoint."); break;
            }
            return response;
        }
    }
}
