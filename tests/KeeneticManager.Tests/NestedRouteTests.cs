using System.Net.Http.Json;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class NestedRouteTests
{
    private const string Pair = "ip route 192.0.2.0/24 VPN auto\nip route 192.0.2.32/27 VPN auto";
    private static ActiveRoute CreatePath(string prefix) => new(prefix, "VPN", "0.0.0.0", 10);
    private static readonly ActiveRoute Parent = CreatePath("192.0.2.0/24");
    private static readonly ActiveRoute Child = CreatePath("192.0.2.32/27");

    [Fact]
    public void Nearest_parent_wins_regardless_of_line_order_and_other_policies()
    {
        var result = NestedRouteReport.Read(new StringReader("""
            ip route 192.0.2.32/27 VPN auto
            ip route default VPN
            ip route 192.0.2.0/24 VPN auto
            ip route 192.0.2.0/25 ISP auto
            ip route 192.0.3.0/24 VPN auto
            ip policy Other
                ip route 192.0.2.0/26 VPN auto
            """), [Parent, Child]);
        Assert.Equal(3, result.PairCount);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(4, result.Rows[0].Parent.Line);
        Assert.All(result.Rows, row => Assert.Equal(NestingReason.ExitMismatch, row.Reason));
        Assert.Equal(0, result.CandidateCount);
    }

    [Fact]
    public void Active_table_must_confirm_the_entire_fallback_path()
    {
        NestingReason Check(params ActiveRoute[] active) =>
            Assert.Single(NestedRouteReport.Read(new StringReader(Pair), active).Rows).Reason;
        Assert.Equal(NestingReason.NeedsActiveTable, NestedRouteReport.Read(new StringReader(Pair)).Rows.Single().Reason);
        Assert.Equal(NestingReason.RemovalCandidate, Check(Child, Parent));
        Assert.Equal(NestingReason.ActiveMismatch, Check(Child));
        Assert.Equal(NestingReason.ActiveMismatch, Check(Parent, Child, Child));
        Assert.Equal(NestingReason.ActiveMismatch, Check(Parent, Child with { Exit = "ISP" }));
        Assert.Equal(NestingReason.ActiveMismatch, Check(Parent, Child with { Gateway = "192.0.2.1" }));
        Assert.Equal(NestingReason.ActiveMismatch, Check(Parent, Child with { Metric = 20 }));
        Assert.Equal(NestingReason.IntermediatePath, Check(Parent, Child, CreatePath("192.0.2.0/26") with { Exit = "ISP" }));
        Assert.Equal(NestingReason.RemovalCandidate, Check(Parent, Child, CreatePath("192.0.2.64/26") with { Exit = "ISP" }));
    }

    [Fact]
    public void Protects_labels_owners_options_and_ambiguous_rules()
    {
        NestingReason Check(string config) =>
            NestedRouteReport.Read(new StringReader(config), [Child, Parent]).Rows.First().Reason;
        Assert.Equal(NestingReason.ParentLabelOnly, Check(Pair.Replace("auto\n", "auto !Work\n")));
        Assert.Equal(NestingReason.LabelMismatch, Check(Pair + " !Manual"));
        Assert.Equal(NestingReason.ManagedRoute, Check(Pair.Replace("auto", "auto !KM:Google")));
        Assert.Equal(NestingReason.OptionMismatch, Check(Pair + " metric 20"));
        Assert.Equal(NestingReason.MultiplePaths, Check(Pair + "\nip route 192.0.2.0/24 ISP"));
        Assert.Equal(NestingReason.PolicyScope, Check("ip policy Other\n    " + Pair.Replace("\n", "\n    ")));
        Assert.Equal(NestingReason.IncompleteSnapshot, Check(Pair + "\nip route invalid ISP"));
    }

    [Fact]
    public void Last_ipv4_host_is_inside_its_31_bit_parent()
    {
        var report = NestedRouteReport.Read(new StringReader("ip route 255.255.255.255/32 VPN\nip route 255.255.255.254/31 VPN"),
            [CreatePath("255.255.255.254/31"), CreatePath("255.255.255.255/32")]);
        Assert.Equal(1, report.CandidateCount);
    }

    private sealed class SnapshotHandler : HttpMessageHandler
    {
        private const string Configuration = "interface VPN\nexit\n" + Pair + "\nip route 192.0.2.64/27 VPN auto !Manual";
        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt":
                    response.Content = new StringContent(Configuration);
                    break;
                case "/rci/show/running-config":
                    response.Content = JsonContent.Create(new { message = Configuration.Split('\n') });
                    break;
                case "/rci/show/ip/route":
                    Reads++;
                    response.Content = new StringContent("""
                        [{"destination":"192.0.2.0/24","interface":"VPN","metric":10},
                         {"destination":"192.0.2.32/27","interface":"VPN","metric":10}]
                        """);
                    break;
                default: Assert.Fail("Unexpected router endpoint."); break;
            }
            return Task.FromResult(response);
        }
    }

    [AvaloniaFact]
    public async Task Connected_report_reads_on_demand_and_filters_without_writes()
    {
        var handler = new SnapshotHandler();
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            address => new RouterClient(address, handler));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            window.FindControl<TextBox>("Address")!.Text = "http://192.0.2.1/";
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (window.ConfiguredRouteCount() != 3) await Task.Delay(10, timeout.Token);
            window.OpenRouteDiagnostics();
            Assert.Equal(0, handler.Reads);
            Click("CheckNested");
            var rows = window.FindControl<ItemsControl>("AnalysisRows")!;
            while (!window.FindControl<Button>("CheckNested")!.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Equal(2, rows.ItemCount);
            var filter = window.FindControl<CheckBox>("OnlyCandidates")!;
            Assert.True(filter.IsVisible);
            filter.IsChecked = true;
            Assert.Equal(1, rows.ItemCount);
            Assert.Equal(Child.Network, Assert.IsType<MainWindow.AnalysisRow>(rows.Items[0]).Route.Network);
            await window.AnalyzeRoutesAsync();
            var back = window.FindControl<Button>("NavigateBack")!;
            back.Press();
            Assert.True(filter.IsEffectivelyVisible);
            Assert.True(filter.IsChecked);
            Assert.Single(rows.Items);
            back.Press();
            Assert.False(filter.IsVisible);
            Assert.True(window.FindControl<Grid>("RouteDiagnostics")!.IsEffectivelyVisible);
            Assert.Equal(1, handler.Reads);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task File_shows_covering_route_without_promising_safe_removal()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Pair));
            await window.ReadConfigurationAsync("nested.txt", stream);
            window.OpenRouteDiagnostics();
            var button = window.FindControl<Button>("CheckNested")!;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!button.IsEnabled) await Task.Delay(10, timeout.Token);
            var rows = window.FindControl<ItemsControl>("AnalysisRows")!;
            var row = Assert.IsType<MainWindow.AnalysisRow>(rows.Items[0]);
            Assert.Contains(Parent.Network, row.Evidence);
            Assert.Equal(Child.Network, row.Route.Network);
            Assert.False(window.FindControl<CheckBox>("OnlyCandidates")!.IsVisible);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, rows.ItemCount);
        }
        finally { window.Close(); }
    }
}
