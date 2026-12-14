using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class RouteCleanupTests
{
    private static readonly Uri Address = new("http://192.0.2.1/");
    private const string Root = "192.0.2.0/24";
    private const string Middle = "192.0.2.0/25";
    private const string Leaf = "192.0.2.0/26";
    private const string Manual = "192.0.2.15/32";
    private const string Baseline = "interface VPN\nexit\nip route " + Root + " VPN auto !Work\nip route " +
        Middle + " VPN auto\nip route " + Leaf + " VPN auto\nip route " + Manual + " ISP";
    private static ActiveRoute PathFor(string network) => new(network, network == Manual ? "ISP" : "VPN", "0.0.0.0", 10);
    private static readonly ActiveRoute[] Active = [PathFor(Root), PathFor(Middle), PathFor(Leaf), PathFor(Manual)];
    private const string Save = "system configuration save";

    [Fact]
    public void Review_is_required_and_undo_recomputes_the_final_covering_rule()
    {
        var draft = new RouteDraft(Address, Baseline);
        Assert.False(draft.StageCleanup([4, 5], Active));
        Assert.False(draft.StageCleanup([4, 5, 6], Active, true));
        Assert.False(draft.StageCleanup([5, 5], Active));
        Assert.False(draft.StageCleanup([3], Active, true));
        Assert.False(draft.StageCleanup([5], [.. Active, PathFor(Leaf)]));
        Assert.Empty(draft.Changes);
        Assert.True(draft.StageCleanup([4, 5], Active, true));
        Assert.Equal(2, draft.PlanCount);
        Assert.Equal(5, draft.Cleanup!.Intervals);
        Assert.All(draft.Cleanup.Items, item => Assert.Equal(Root, item.RemainingParent.Network));
        Assert.False(draft.StageAddition("203.0.113.0/24", "VPN"));
        Assert.False(draft.Stage([draft.Report.Routes[0]], null));
        Assert.False(draft.StageComment(draft.Report.Routes[1], "test"));
        draft.Undo(4);
        Assert.Equal(Middle, Assert.Single(draft.Cleanup!.Items).RemainingParent.Network);
        draft.Undo(5);
        Assert.Null(draft.Cleanup);
        Assert.True(draft.StageCleanup([4, 5], Active, true));
        draft.CancelCleanup();
        Assert.Null(draft.Cleanup);
        Assert.Empty(draft.Changes);
        Assert.True(draft.StageAddition("203.0.113.0/24", "VPN"));
        draft.CancelCleanup();
        Assert.Equal(1, draft.PlanCount);
    }

    [Fact]
    public void Rejects_managed_routes_and_preserves_host_at_end_of_ipv4_space()
    {
        var managed = new RouteDraft(Address, Baseline.Replace("!Work", "!KM:Work"));
        Assert.False(managed.StageCleanup([4], Active, true));
        var draft = new RouteDraft(Address, "interface VPN\nexit\nip route 255.255.255.254/31 VPN\nip route 255.255.255.255/32 VPN");
        Assert.True(draft.StageCleanup([4], [PathFor("255.255.255.254/31"), PathFor("255.255.255.255/32")]));
        Assert.Equal(2, draft.Cleanup!.Intervals);
    }

    [Theory]
    [InlineData("stale", 0)]
    [InlineData("lost-parent", 1)]
    [InlineData("retained", 1)]
    [InlineData("changed-exception", 1)]
    [InlineData("before-save", 2)]
    public async Task Active_drift_stops_remaining_commands_and_prevents_save(string fault, int expected)
    {
        var device = new Device(fault);
        using var client = new RouterClient(Address, device);
        var draft = new RouteDraft(Address, Baseline);
        Assert.True(draft.StageCleanup([4, 5], Active, true));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(expected, device.Commands.Count);
        Assert.DoesNotContain(Save, device.Commands);
        Assert.Equal(Baseline, device.Saved);
    }

    [AvaloniaFact]
    public async Task Desktop_requires_review_and_approval_before_removing_a_group()
    {
        var device = new Device();
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            address => new RouterClient(address, device));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            var routes = window.FindControl<ItemsControl>("Routes")!;
            while (routes.ItemCount != 4) await Task.Delay(10, timeout.Token);
            window.FindControl<TabControl>("RouteTabs")!.SelectedIndex = 2;
            Click("CheckNested");
            var rows = window.FindControl<ItemsControl>("AnalysisRows")!;
            while (rows.ItemCount != 3) await Task.Delay(10, timeout.Token);
            var preview = window.FindControl<Button>("PreviewCleanup")!;
            Assert.False(preview.IsEnabled);
            window.UpdateLayout();
            var choice = Assert.Single(rows.GetVisualDescendants().OfType<CheckBox>());
            choice.IsChecked = true;
            Assert.True(preview.IsEnabled);
            choice.IsChecked = false;
            Assert.False(preview.IsEnabled);
            Click("SelectCleanup");
            int Marked() => rows.Items.OfType<MainWindow.AnalysisRow>().Count(row => row.CleanupChoice?.IsMarked == true);
            Assert.Equal(1, Marked());
            window.FindControl<CheckBox>("ReviewLabels")!.IsChecked = true;
            Click("SelectCleanup");
            Assert.Equal(2, Marked());
            var filter = window.FindControl<CheckBox>("OnlyCandidates")!;
            filter.IsChecked = true;
            Assert.Equal(1, Marked());
            filter.IsChecked = false;
            Assert.Equal(1, Marked());
            Click("ClearCleanup");
            Assert.Equal(0, Marked());
            Click("SelectCleanup");
            Click("PreviewCleanup");
            var plan = window.FindControl<ItemsControl>("PlanList")!;
            Assert.Equal(2, plan.ItemCount);
            Assert.Contains("4 → 2", window.FindControl<TextBlock>("PlanSummary")!.Text);
            Assert.All(plan.Items.OfType<PlanRow>(), row => Assert.Contains(Root, row.Description));
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            while (routes.ItemCount != 2) await Task.Delay(10, timeout.Token);
            Assert.Equal(new[] { $"no ip route {Leaf} VPN", $"no ip route {Middle} VPN", Save }, device.Commands);
            Assert.Contains(Root + " VPN auto !Work", device.Saved);
            Assert.Contains(Manual + " ISP", device.Saved);
            Assert.Equal(0, plan.ItemCount);
        }
        finally { window.Close(); }
    }

    private sealed class Device(string? fault = null) : HttpMessageHandler
    {
        private string running = Baseline;
        private int activeReads;
        public string Saved { get; private set; } = Baseline;
        public List<string> Commands { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt": response.Content = new StringContent(Saved); break;
                case "/rci/show/running-config": response.Content = JsonContent.Create(new { message = running.Split('\n') }); break;
                case "/rci/show/ip/route":
                    activeReads++;
                    var routes = RouteReport.Read(new StringReader(running)).Routes.Select(row => PathFor(row.Network)).Reverse().ToList();
                    if (fault == "stale" || fault == "before-save" && activeReads == 4)
                        routes.Add(PathFor("192.0.2.0/27"));
                    if (Commands.Count > 0)
                    {
                        if (fault == "lost-parent") routes.Remove(PathFor(Root));
                        if (fault == "retained") routes.Add(PathFor(Leaf));
                        if (fault == "changed-exception") routes[0] = routes[0] with { Metric = 30 };
                    }
                    response.Content = JsonContent.Create(routes.Select(row => new
                    {
                        destination = row.Network, @interface = row.Exit, gateway = row.Gateway, metric = row.Metric
                    }));
                    break;
                case "/rci/":
                    using (var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = json!.RootElement.GetProperty("parse").GetString()!;
                        Commands.Add(command);
                        if (command == Save) Saved = running;
                        else running = running.Replace("\nip route " + command.Split(' ')[3] + " VPN auto", "");
                    }
                    response.Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } });
                    break;
                default: Assert.Fail("Unexpected endpoint."); break;
            }
            return response;
        }
    }
}
