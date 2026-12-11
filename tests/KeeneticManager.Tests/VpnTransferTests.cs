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

public class VpnTransferTests
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private const string Config = """
        interface Wireguard0
            description "Old tunnel"
        !
        interface Wireguard1
            ip address 10.0.0.1 255.255.255.0
            wireguard peer example
                endpoint 198.51.100.1:2345
                allow-ips 10.0.0.0 255.255.255.0
                allow-ips 203.0.113.0/25
                allow-ips 203.0.113.128/25
            !
        !
        ip route 203.0.113.0/24 Wireguard0 auto !KM:Google+Work
        ip route 203.0.113.77/32 Wireguard0
        ip route default Wireguard0
        """;

    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public void Transfer_preserves_owners_and_moves_manual_routes_only_when_requested(bool manual, int expected)
    {
        var plan = new RouteDraft(Address, Config);
        Assert.Equal(expected, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", manual, IPAddress.Parse("10.0.0.2")).Count);
        Assert.Contains(plan.Changes, c => c.AddCommand == "ip route 203.0.113.0/24 Wireguard1 auto !KM:Google+Work");
        Assert.DoesNotContain(plan.Changes, c => c.Route.Network == "0.0.0.0/0");
        Assert.True(plan.IsLocalAddress(IPAddress.Parse("10.0.0.1")));
    }

    [Theory]
    [InlineData("198.51.100.1/32", "VpnProtected")]
    [InlineData("192.0.2.0/24", "VpnProtected")]
    [InlineData("10.1.0.0/24", "VpnCoverage")]
    [InlineData("203.0.113.0/24", "VpnConflict")]
    public void Blocked_transfer_preserves_other_draft_edits(string network, string issue)
    {
        var plan = new RouteDraft(Address, Config + $"\nip route {network} Wireguard0");
        Assert.True(plan.StageAddition("10.2.2.2", "Wireguard0"));
        Assert.Equal(issue, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", true, IPAddress.Parse("10.0.0.2")).Issue);
        Assert.Equal("10.2.2.2/32", Assert.Single(plan.Changes).Route.Network);
    }

    [AvaloniaTheory]
    [InlineData("success", 1)]
    [InlineData("lost-before-apply", 1)]
    [InlineData("other-path", 0)]
    [InlineData("equal-path", 0)]
    [InlineData("no-reply", 0)]
    public async Task Desktop_stages_only_after_the_router_confirms_a_probe(string scenario, int count)
    {
        var settings = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var handler = new ProbeRouter(scenario);
        var window = new MainWindow(settings, address => new RouterClient(address, handler));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            window.FindControl<ComboBox>("VpnFrom")!.SelectedIndex = 0;
            window.FindControl<ComboBox>("VpnTo")!.SelectedIndex = 1;
            window.FindControl<TextBox>("VpnHost")!.Text = "10.0.0.2";
            var stage = window.FindControl<Button>("VpnStage")!;
            while (!stage.IsEnabled) await Task.Delay(10, timeout.Token);
            Click("VpnStage");
            while (window.FindControl<ScrollViewer>("VpnPage")!.IsVisible && !stage.IsEnabled)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(count, window.FindControl<ListBox>("PlanList")!.ItemCount);
            Assert.Equal(count == 1, window.FindControl<Grid>("PlanPage")!.IsVisible);
            Assert.Equal(scenario is "success" or "no-reply" or "lost-before-apply" ? 1 : 0, handler.Probes);
            Assert.Empty(handler.Commands);
            if (count > 0)
            {
                Click("ApplyPlanButton");
                while (window.FindControl<ListBox>("PlanList")!.ItemCount > 0 && !window.FindControl<Button>("ApplyPlanButton")!.IsEnabled)
                    await Task.Delay(10, timeout.Token);
                Assert.Equal(2, handler.Probes);
                if (scenario == "success")
                {
                    Assert.Equal(3, handler.Commands.Count);
                    Assert.Equal("system configuration save", handler.Commands[^1]);
                    Assert.Contains("ip route 203.0.113.0/24 Wireguard1 auto !KM:Google+Work", handler.Saved);
                    Assert.Contains("ip route 203.0.113.77/32 Wireguard0", handler.Saved);
                    Assert.Equal(0, window.FindControl<ListBox>("PlanList")!.ItemCount);
                }
                else
                {
                    Assert.Empty(handler.Commands);
                    Assert.Equal(1, window.FindControl<ListBox>("PlanList")!.ItemCount);
                }
            }
        }
        finally { window.Close(); File.Delete(settings); }
    }

    private sealed class ProbeRouter(string scenario) : HttpMessageHandler
    {
        public int Probes { get; private set; }
        public List<string> Commands { get; } = [];
        public string Saved { get; private set; } = Config;
        private string running = Config;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": return new(HttpStatusCode.OK);
                case "/ci/startup-config.txt": return new(HttpStatusCode.OK) { Content = new StringContent(Saved) };
                case "/rci/show/running-config":
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = running.ReplaceLineEndings("\n").Split('\n') }) };
                case "/rci/":
                    using (var commandBody = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = commandBody!.RootElement.GetProperty("parse").GetString()!;
                        Commands.Add(command);
                        switch (command)
                        {
                            case "no ip route 203.0.113.0/24 Wireguard0":
                                running = running.Replace("ip route 203.0.113.0/24 Wireguard0 auto !KM:Google+Work", "");
                                break;
                            case "ip route 203.0.113.0/24 Wireguard1 auto !KM:Google+Work": running += "\n" + command; break;
                            case "system configuration save": Saved = running; break;
                            default: throw new InvalidOperationException("Unexpected configuration change.");
                        }
                    }
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } }) };
                case "/rci/show/ip/route":
                    var routes = new List<object> { new { destination = "0.0.0.0/0", @interface = "ISP" },
                        new { destination = "10.0.0.0/24", @interface = "Wireguard1" } };
                    if (scenario is "other-path" or "equal-path")
                        routes.Add(new { destination = scenario == "other-path" ? "10.0.0.2/32" : "10.0.0.0/24", @interface = "ISP" });
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(routes) };
                case "/rci/tools/ping":
                    if (request.Method == HttpMethod.Post)
                    {
                        using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
                        Assert.Equal("Wireguard1", body!.RootElement.GetProperty("source-interface").GetString());
                        Assert.Equal("10.0.0.2", body.RootElement.GetProperty("host").GetString());
                        Probes++;
                        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { continued = true }) };
                    }
                    Assert.Equal(HttpMethod.Get, request.Method);
                    var line = scenario == "success" || scenario == "lost-before-apply" && Probes == 1
                        ? "84 bytes from 10.0.0.2: icmp_req=1, ttl=64" : "0 packets received";
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = new[] { line } }) };
                default: throw new InvalidOperationException("Unexpected router request.");
            }
        }
    }
}
