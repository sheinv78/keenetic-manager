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

public class AdjacentRouteTests
{
    private static readonly Uri Address = new("http://192.0.2.1/");
    private const string Left = "192.0.2.0/25";
    private const string Right = "192.0.2.128/25";
    private const string Target = "192.0.2.0/24";
    private const string Tail = " VPN auto !Work";
    private const string Pair = "interface VPN\nexit\nip route " + Left + Tail + "\nip route " + Right + Tail;
    private const string Add = "ip route " + Target + Tail;
    private const string Save = "system configuration save";

    private static ActiveRoute Active(string network) => new(network, "VPN", "0.0.0.0", 10);
    private static AdjacentRouteReport Analyze(string text, params ActiveRoute[] extra) =>
        AdjacentRouteReport.Read(new StringReader(text), [Active(Left), Active(Right), .. extra]);

    [Fact]
    public void Collapses_complete_subtrees_but_keeps_a_more_specific_exception()
    {
        string[] networks = ["192.0.2.128/25", "192.0.2.0/26", "192.0.2.64/27", "192.0.2.96/27"];
        var text = string.Join('\n', networks.Select(network => $"ip route {network}{Tail}")) + "\nip route 192.0.2.127/32 ISP";
        var report = AdjacentRouteReport.Read(new StringReader(text), networks.Select(Active).ToArray());
        var row = Assert.Single(report.Rows);
        Assert.Equal(Target, row.Network);
        Assert.Equal(3, report.Savings);
        Assert.Equal(4, row.Sources.Count);
        Assert.DoesNotContain(row.Sources, source => source.Network.EndsWith("/32"));
    }

    [Fact]
    public void Blocked_large_merge_keeps_disjoint_smaller_candidates()
    {
        string[] networks = ["192.0.2.0/26", "192.0.2.64/26", "192.0.2.128/26", "192.0.2.192/26"];
        var text = string.Join('\n', networks.Select(network => $"ip route {network}{Tail}"));
        var result = AdjacentRouteReport.Read(new StringReader(text), [.. networks.Select(Active), Active(Target)]);
        Assert.Equal(2, result.Savings);
        Assert.Equal(2, result.Rows.Count(row => row.Reason == MergeReason.MergeCandidate));
        Assert.Contains(result.Rows, row => row.Reason == MergeReason.ParentOccupied);
    }

    [Theory]
    [InlineData("192.0.2.64/26", "192.0.2.128/26")]
    [InlineData("192.0.2.0/26", "192.0.2.128/26")]
    [InlineData("0.0.0.0/1", "128.0.0.0/1")]
    public void Rejects_misalignment_gaps_and_default_route(string left, string right) =>
        Assert.Empty(Analyze(Pair.Replace(Left, left).Replace(Right, right)).Rows);

    [Fact]
    public void Preserves_table_boundaries_ownership_comments_and_competing_paths()
    {
        Assert.Equal(MergeReason.ParentOccupied, Assert.Single(Analyze(Pair + "\nip route " + Target + " ISP").Rows).Reason);
        Assert.Equal(MergeReason.ParentOccupied, Assert.Single(Analyze(Pair, Active(Target)).Rows).Reason);
        Assert.Equal(MergeReason.ManagedRoute, Assert.Single(Analyze(Pair.Replace("Work", "KM:Work")).Rows).Reason);
        Assert.Equal(MergeReason.MergeLabelMismatch, Assert.Single(Analyze(Pair + " extra").Rows).Reason);
        Assert.Equal(MergeReason.MultiplePaths, Assert.Single(Analyze(Pair + "\nip route " + Right + " ISP").Rows).Reason);
        Assert.Equal(MergeReason.ActiveMismatch, Assert.Single(Analyze(Pair, Active(Right)).Rows).Reason);
        Assert.Equal(MergeReason.ExitMismatch, Assert.Single(Analyze(Pair.Replace(Right + Tail, Right + " ISP")).Rows).Reason);
        Assert.Equal(MergeReason.OptionMismatch, Assert.Single(Analyze(Pair.Replace(Right + Tail, Right + " VPN")).Rows).Reason);
        Assert.Empty(Analyze(Pair.Replace("ip route " + Right, "ip policy Test\n    ip route " + Right)).Rows);
        Assert.Equal(MergeReason.NeedsActiveTable, Assert.Single(AdjacentRouteReport.Read(new StringReader(Pair)).Rows).Reason);
        foreach (var other in new[] { Active(Right) with { Metric = 11 }, Active(Right) with { Gateway = "10.0.0.1" } })
            Assert.Equal(0, AdjacentRouteReport.Read(new StringReader(Pair), [Active(Left), other]).Savings);
    }

    [Fact]
    public void Merge_is_one_undoable_item_and_rejects_modified_proposals()
    {
        var draft = new RouteDraft(Address, Pair);
        var candidate = Assert.Single(Analyze(Pair).Rows);
        Assert.False(draft.StageMerge(candidate with { Network = "192.0.0.0/16" }, [Active(Left), Active(Right)]));
        Assert.True(draft.StageMerge(candidate, [Active(Left), Active(Right)]));
        Assert.Equal(1, draft.PlanCount);
        Assert.False(draft.StageAddition("203.0.113.0/24", "VPN"));
        Assert.False(draft.Stage([draft.Report.Routes[0]], null));
        draft.Undo(0);
        Assert.Equal(0, draft.PlanCount);
        Assert.Empty(draft.MergeSteps);
    }

    [Theory]
    [InlineData("stale", 0)]
    [InlineData("extra", 1)]
    [InlineData("inactive", 1)]
    [InlineData("wrong-exit", 1)]
    [InlineData("lost", 3)]
    public async Task Failure_stops_before_removal_or_save(string fault, int count)
    {
        var handler = new Device(fault);
        using var client = new RouterClient(Address, handler);
        var draft = new RouteDraft(Address, Pair);
        Assert.True(draft.StageMerge(Assert.Single(Analyze(Pair).Rows), [Active(Left), Active(Right)]));
        await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(count, handler.Commands.Count);
        Assert.DoesNotContain(Save, handler.Commands);
        Assert.Equal(Pair, handler.Saved);
    }

    [AvaloniaFact]
    public async Task Desktop_previews_combined_rule_before_removals_and_requires_approval()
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
            while (window.ConfiguredRouteCount() != 2) await Task.Delay(10, timeout.Token);
            window.OpenRouteDiagnostics();
            Click("CheckAdjacent");
            var rows = window.FindControl<ItemsControl>("AnalysisRows")!;
            while (rows.ItemCount == 0) await Task.Delay(10, timeout.Token);
            Assert.Equal(Target, Assert.IsType<MainWindow.AnalysisRow>(rows.Items[0]).DisplayNetwork);
            window.UpdateLayout();
            rows.GetVisualDescendants().OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var plan = Assert.IsType<PlanRow>(window.FindControl<ItemsControl>("PlanList")!.Items[0]);
            Assert.StartsWith(Add, plan.Commands);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            while (window.ConfiguredRouteCount() != 1) await Task.Delay(10, timeout.Token);
            Assert.Equal(new[] { Add, $"no ip route {Left} VPN", $"no ip route {Right} VPN", Save }, device.Commands);
            Assert.Equal("interface VPN\nexit\n" + Add, device.Saved);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Optimization_opens_with_only_a_summary_and_does_not_write_until_approved()
    {
        var device = new Device();
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            address => new RouterClient(address, device));
        window.Show();
        try
        {
            T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (window.ConfiguredRouteCount() != 2) await Task.Delay(10, timeout.Token);
            Find<TabControl>("RouteTabs").SelectedIndex = 2;
            while (Find<ProgressBar>("OptimizationProgress").IsVisible) await Task.Delay(10, timeout.Token);
            window.UpdateLayout();
            Assert.False(Find<Grid>("RouteDiagnostics").IsVisible);
            Assert.Empty(Find<ItemsControl>("AnalysisRows").Items);
            Assert.False(Find<Button>("CheckNested").IsEffectivelyVisible);
            Assert.True(Find<Button>("StageOptimization").IsEffectivelyVisible);
            Assert.Contains("2 → 1", Find<TextBlock>("OptimizationTitle").Text);
            Assert.Empty(Find<ItemsControl>("PlanList").Items);
            Click("StageOptimization");
            var plan = Assert.IsType<PlanRow>(Assert.Single(Find<ItemsControl>("PlanList").Items));
            Assert.True(Find<CheckBox>("RouteBatch").IsChecked);
            Assert.StartsWith(Add, plan.Commands);
            Assert.Contains("2 → 1", plan.Description);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            while (window.ConfiguredRouteCount() != 1) await Task.Delay(10, timeout.Token);
            Assert.Equal(new[] { Add, $"no ip route {Left} VPN", $"no ip route {Right} VPN", Save }, device.Commands);
            Assert.Equal(1, device.Batches);
            Click("RoutesPageButton");
            while (Find<ProgressBar>("OptimizationProgress").IsVisible) await Task.Delay(10, timeout.Token);
            window.UpdateLayout();
            Assert.False(Find<Button>("StageOptimization").IsVisible);
            Assert.Empty(Find<ItemsControl>("OptimizationExits").Items);
        }
        finally { window.Close(); }
    }

    [Theory]
    [InlineData("stale", 0)]
    [InlineData("wrong-exit", 2)]
    [InlineData("lost", 6)]
    public async Task Optimization_restores_original_routes_on_a_changed_path_before_saving(string fault, int commands)
    {
        var device = new Device(fault);
        using var client = new RouterClient(Address, device);
        var preview = new RouteDraft(Address, Pair).PreviewOptimization([Active(Left), Active(Right)]);
        Assert.NotNull(preview);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(preview, null, default));
        Assert.Equal(fault == "stale" ? RouterError.StateMismatch : RouterError.RoutesRestored, error.Kind);
        Assert.Equal(commands, device.Commands.Count);
        if (fault != "stale") Assert.Equal($"no ip route {Target} VPN", device.Commands.Last());
        if (fault == "lost")
            Assert.Equal([$"ip route {Right}{Tail}", $"ip route {Left}{Tail}"], device.Commands.Skip(3).Take(2));
        Assert.DoesNotContain(Save, device.Commands);
        Assert.True(preview.MatchesSnapshot(device.Running));
        Assert.Equal(Pair, device.Saved);
    }

    [AvaloniaTheory]
    [InlineData("ru", 1, "Сокращение на 1 маршрут")]
    [InlineData("ru", 11, "Сокращение на 11 маршрутов")]
    [InlineData("ru", 14, "Сокращение на 14 маршрутов")]
    [InlineData("ru", 21, "Сокращение на 21 маршрут")]
    [InlineData("ru", 153, "Сокращение на 153 маршрута")]
    [InlineData("en", 1, "Reduction of 1 route")]
    [InlineData("en", 21, "Reduction of 21 routes")]
    public async Task Optimization_names_the_net_reduction_in_the_summary_and_plan(string language, int saved, string expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path + ".language", language);
        var initial = "interface VPN\nexit\nip route 10.0.0.0/24 VPN auto !Work\n" +
            string.Join('\n', Enumerable.Range(1, saved).Select(i => $"ip route 10.0.0.{i}/32 VPN auto"));
        var device = new Device(initial: initial);
        var window = new MainWindow(path, address => new RouterClient(address, device)) { Width = 720 };
        window.Show();
        try
        {
            T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (window.ConfiguredRouteCount() != saved + 1) await Task.Delay(10, timeout.Token);
            Find<TabControl>("RouteTabs").SelectedIndex = 2;
            while (Find<ProgressBar>("OptimizationProgress").IsVisible) await Task.Delay(10, timeout.Token);
            window.UpdateLayout();
            var title = Find<TextBlock>("OptimizationTitle");
            Assert.Equal($"{expected} · {saved + 1} → 1", title.Text);
            Assert.True(title.Bounds.Width <= Find<ScrollViewer>("OptimizationView").Viewport.Width);
            Find<Button>("StageOptimization").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(saved > 1, Find<CheckBox>("RouteBatch").IsVisible);
            Assert.Equal(saved > 1, Find<CheckBox>("RouteBatch").IsChecked);
            var plan = Find<ListBox>("PlanList");
            var row = Assert.Single(plan.Items.Cast<PlanRow>());
            Assert.Equal(title.Text, row.Description);
            window.UpdateLayout();
            Assert.Empty(plan.GetVisualDescendants().OfType<Expander>());
            var commands = Assert.Single(plan.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == row.Commands);
            Assert.True(commands.IsEffectivelyVisible && commands.Bounds.Height > 0);
            if (saved == 153)
            {
                var scroll = plan.GetVisualDescendants().OfType<ScrollViewer>().First();
                var undo = Assert.Single(plan.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, row.UndoLabel));
                Assert.True(undo.Bounds.Bottom <= commands.Bounds.Top);
                Assert.Equal(0, scroll.Offset.Y);
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
                DocumentationTests.CaptureWindow(window, "optimization-plan-ru");
                scroll.ScrollToEnd();
                window.UpdateLayout();
                Assert.True(scroll.Offset.Y > 0);
                Assert.True(Find<Button>("ApplyPlanButton").IsEffectivelyVisible);
            }
            Assert.Empty(device.Commands);
        }
        finally
        {
            window.Close();
            File.Delete(path + ".language");
            File.Delete(path);
        }
    }

    private sealed class Device(string? fault = null, string initial = Pair) : HttpMessageHandler
    {
        private string running = initial;
        public string Running => running;
        public string Saved { get; private set; } = initial;
        public List<string> Commands { get; } = [];
        public int Batches { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt": response.Content = new StringContent(Saved); break;
                case "/rci/show/running-config": response.Content = JsonContent.Create(new { message = running.Split('\n') }); break;
                case "/rci/show/ip/route":
                    var routes = RouteReport.Read(new StringReader(running)).Routes.Select(row => row.Network).ToList();
                    if (fault == "extra" && Commands.Count == 1) routes.Add("192.0.2.64/26");
                    if (fault == "stale") routes.Add(Target);
                    if (fault == "inactive" || fault == "lost" && Commands.Count == 3) routes.Remove(Target);
                    response.Content = JsonContent.Create(routes.Select(network => new
                    {
                        destination = network, @interface = fault == "wrong-exit" && network == Target ? "ISP" : "VPN",
                        gateway = "0.0.0.0", metric = 10
                    }));
                    break;
                case "/rci/":
                    using (var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var body = json!.RootElement;
                        var reply = new { parse = new { status = new[] { new { status = "message" } } } };
                        if (body.ValueKind == JsonValueKind.Array)
                        {
                            Assert.Equal(2, body.GetArrayLength());
                            Assert.Equal(Add, Assert.Single(Commands));
                            foreach (var item in body.EnumerateArray()) Apply(item);
                            Batches++;
                            response.Content = JsonContent.Create(new[] { reply, reply });
                        }
                        else
                        {
                            Apply(body);
                            response.Content = JsonContent.Create(reply);
                        }
                    }
                    break;
                default: Assert.Fail("Unexpected endpoint."); break;
            }
            return response;
        }

        private void Apply(JsonElement item)
        {
            var command = item.GetProperty("parse").GetString()!;
            Commands.Add(command);
            if (command.StartsWith("ip route ")) running += "\n" + command;
            else if (command == Save) Saved = running;
            else running = running.Replace("\nip route " + command.Split(' ')[3] + Tail, "");
        }
    }
}
