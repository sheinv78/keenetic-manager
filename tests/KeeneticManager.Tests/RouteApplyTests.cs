using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class RouteApplyTests
{
    private static readonly Uri Address = new("http://192.0.2.1/");
    private const string Source = "ip route 4.160.0.0 255.255.240.0 Wireguard2 auto !Microsoft+LinkedIn";
    private const string Other = "ip route 9.141.0.0/16 Wireguard2 auto";
    private const string Baseline = "interface Wireguard2\nexit\ninterface Wireguard3\nexit\n" + Source + "\n" + Other;
    private const string Remove = "no ip route 4.160.0.0/20 Wireguard2";
    private const string Add = "ip route 4.160.0.0/20 Wireguard3 auto !Microsoft+LinkedIn";
    private const string NewRoute = "ip route 203.0.113.42/32 Wireguard3";

    [Theory]
    [InlineData("before", 0)]
    [InlineData("saved-drift", 0)]
    [InlineData("second-command", 2)]
    [InlineData("unexpected-result", 2)]
    [InlineData("invalid-save-reply", 3)]
    public async Task Interrupted_plan_stops_at_the_first_unverified_step(string failure, int commandCount)
    {
        var router = new TestRouter(failure);
        using var client = new RouterClient(Address, router);
        var plan = new RouteDraft(Address, Baseline);
        Assert.True(plan.Stage([plan.Report.Routes[0]], "Wireguard3"));
        await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(plan, null, default));
        Assert.Equal(commandCount, router.Commands.Count);
        if (commandCount < 3)
            Assert.DoesNotContain("system configuration save", router.Commands);
    }

    [Fact]
    public void Ambiguous_routes_and_unrepresentable_moves_cannot_be_staged()
    {
        var plan = new RouteDraft(Address, Baseline + "\n" + Source);
        Assert.False(plan.Stage([plan.Report.Routes[1], plan.Report.Routes[0]], null));
        Assert.Empty(plan.Changes);
        var unsupported = new RouteDraft(Address, Baseline.Replace("auto !Microsoft", "auto custom !Microsoft"));
        Assert.False(unsupported.Stage([unsupported.Report.Routes[0]], "Wireguard3"));
        Assert.True(unsupported.Stage([unsupported.Report.Routes[0]], null));
        unsupported.Undo(unsupported.Report.Routes[0].Line);
        Assert.Empty(unsupported.Changes);
    }

    [Fact]
    public async Task Adding_a_new_host_preserves_existing_routes_and_rejects_duplicate_or_invalid_input()
    {
        var router = new TestRouter();
        using var client = new RouterClient(Address, router);
        var draft = new RouteDraft(Address, Baseline);
        Assert.False(draft.StageAddition("203.0.113.42/24", "Wireguard3"));
        Assert.False(draft.StageAddition("4.160.0.0/20", "Wireguard3"));
        Assert.False(draft.StageAddition("203.0.113.42\nsystem configuration save", "Wireguard3"));
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));
        Assert.False(draft.StageAddition("203.0.113.42/32", "Wireguard2"));
        var result = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(new[] { NewRoute, "system configuration save" }, router.Commands);
        Assert.Contains(Source, result);
        Assert.Contains(NewRoute, result);
    }

    [Fact]
    public async Task Removing_only_selected_route_saves_and_preserves_other_configuration()
    {
        var router = new TestRouter();
        using var client = new RouterClient(Address, router);
        var plan = new RouteDraft(Address, Baseline);
        Assert.True(plan.Stage([plan.Report.Routes[0]], null));
        var saved = await client.ApplyRoutesAsync(plan, null, default);
        Assert.Equal(new[] { Remove, "system configuration save" }, router.Commands);
        Assert.DoesNotContain("Microsoft", saved);
        Assert.Contains(Other, saved);
    }

    [AvaloniaFact]
    public async Task Window_previews_and_applies_move_only_after_approval()
    {
        var router = new TestRouter();
        var settings = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(settings, address => new RouterClient(address, router));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var routes = window.FindControl<ItemsControl>("Routes")!;
            while (routes.ItemCount != 2) await Task.Delay(10, timeout.Token);

            void ClickRow(int index)
            {
                window.UpdateLayout();
                var row = routes.ContainerFromIndex(index)!;
                var point = row.TranslatePoint(new Point(24, row.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }

            var removal = window.FindControl<Button>("StageRemoval")!;
            var count = window.FindControl<TextBlock>("MarkedCount")!;
            ClickRow(0);
            Assert.False(removal.IsVisible);
            Assert.False(removal.IsEnabled);
            Assert.Empty(routes.GetVisualDescendants().OfType<CheckBox>());
            window.FindControl<ComboBox>("TargetExit")!.SelectedItem = "Wireguard3";
            window.FindControl<TextBox>("NewNetwork")!.Text = "203.0.113.42/32";
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.FindControl<Button>("StageAddition")!.IsEnabled);
            Click("ChooseRoutes");
            Assert.EndsWith("0", count.Text);
            ClickRow(0);
            Assert.True(removal.IsEnabled);
            Assert.EndsWith("1", count.Text);

            var search = window.FindControl<TextBox>("Search")!;
            search.Text = "9.141";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, routes.ItemCount);
            Assert.EndsWith("1", count.Text);
            Click("SelectVisible");
            Assert.EndsWith("2", count.Text);
            Click("ChooseRoutes");
            Click("ChooseRoutes");
            Assert.EndsWith("0", count.Text);
            search.Text = "";
            Dispatcher.UIThread.RunJobs();
            window.FindControl<ComboBox>("RouteGroup")!.SelectedIndex = 2;
            window.UpdateLayout();
            var groupButton = routes.GetVisualDescendants().OfType<Button>().Single(control =>
                control is not CheckBox && control.DataContext is RouteGroupHeading group && group.Title.Contains("Microsoft"));
            groupButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.EndsWith("1", count.Text);
            Click("StageMove");
            Assert.True(window.FindControl<Grid>("PlanPage")!.IsVisible);
            var list = window.FindControl<ListBox>("PlanList")!;
            var preview = Assert.IsType<PlanRow>(Assert.Single(list.Items.Cast<object>()));
            Assert.Contains(Remove, preview.Commands);
            Assert.Contains(Add, preview.Commands);
            Assert.Empty(router.Commands);
            Click("ApplyPlanButton");
            while (list.ItemCount != 0) await Task.Delay(10, timeout.Token);
            Assert.Equal(new[] { Remove, Add, "system configuration save" }, router.Commands);
            Assert.Contains(Add, router.Saved);
            Assert.Contains(Other, router.Saved);
            Assert.True(router.RunningReads >= 3);
        }
        finally
        {
            window.Close();
            File.Delete(settings);
        }
    }

    [Fact]
    public async Task Comment_plan_preserves_route_parameters_and_does_not_claim_ownership()
    {
        var router = new TestRouter();
        using var client = new RouterClient(Address, router);
        var draft = new RouteDraft(Address, Baseline);
        var row = draft.Report.Routes[1];
        Assert.False(draft.StageComment(draft.Report.Routes[0], "Overwrite"));
        foreach (var value in new[] { "", "KM:Google", "x\nsystem configuration save", "foo;bar", "!", new string('a', 97) })
            Assert.False(draft.StageComment(row, value));
        Assert.True(draft.StageComment(row, "Example"));
        Assert.False(draft.Stage([row], null));
        Assert.True(Assert.Single(draft.Changes).IsCommentOnly);
        draft.Undo(row.Line);
        Assert.Empty(draft.Changes);
        Assert.True(draft.StageComment(row, "Example"));
        Assert.Empty(router.Commands);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(Baseline + " !Example", saved);
        Assert.Empty(new RouteDraft(Address, saved).ConfiguredServiceNames);
        Assert.Empty(KeeneticManager.Core.CommentReport.Read(new StringReader(saved), []).Rows);
    }

    [AvaloniaFact]
    public async Task Comment_editor_stages_the_selected_route_only_after_explicit_action()
    {
        var router = new TestRouter();
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            address => new RouterClient(address, router),
            downloadCatalog: _ => Task.FromResult(TestCatalog.Create(
                "route add 9.141.0.0 mask 255.255.0.0 0.0.0.0")));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (window.FindControl<ItemsControl>("Routes")!.ItemCount != 2) await Task.Delay(10, timeout.Token);
            window.FindControl<TabControl>("RouteTabs")!.SelectedIndex = 2;
            Click("SuggestComments");
            var rows = window.FindControl<ItemsControl>("AnalysisRows")!;
            while (rows.ItemCount != 1) await Task.Delay(10, timeout.Token);
            window.UpdateLayout();
            rows.GetVisualDescendants().OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(window.FindControl<Button>("LookupNetwork")!.IsVisible);
            var input = window.FindControl<TextBox>("CommentInput")!;
            Assert.True(string.IsNullOrEmpty(input.Text));
            window.FindControl<ComboBox>("MatchChoice")!.SelectedItem = "Google";
            Assert.Equal("Google", input.Text);
            input.Text = "Example";
            Assert.True(window.FindControl<Button>("StageCommentButton")!.IsEnabled);
            Click("StageCommentButton");
            Assert.Empty(router.Commands);
            var item = Assert.IsType<PlanRow>(window.FindControl<ItemsControl>("PlanList")!.Items[0]);
            Assert.Contains(Other + " !Example", item.Commands);
            Click("ApplyPlanButton");
            while (router.Saved == Baseline) await Task.Delay(10, timeout.Token);
            Assert.Equal(Baseline + " !Example", router.Saved);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void Snapshot_comparison_resolves_only_declared_interface_references()
    {
        const string saved = """
            interface Bridge0
                rename Home
                include Wireless
            exit
            interface WifiMaster0/AccessPoint0
                rename Wireless
            exit
            ip dhcp pool Local
                bind Home
            exit
            ip nat Home
            ip hotspot
                policy Home permit
            exit
            upnp lan Home
            mws wlan Local
                bind Home
            exit
            hostname Home
            ip route 192.0.2.0/24 Home auto
            """;
        var running = saved.Replace("include Wireless", "include WifiMaster0/AccessPoint0")
            .Replace("bind Home", "bind Bridge0").Replace("nat Home", "nat Bridge0")
            .Replace("policy Home", "policy Bridge0").Replace("lan Home", "lan Bridge0");
        var state = new RouterClient.ConfigurationState(saved);
        Assert.True(state.Matches(running));
        Assert.True(new RouterClient.ConfigurationState(running).Matches(saved));
        Assert.False(state.Matches(running.Replace("bind Bridge0", "bind Bridge1")));
        Assert.False(state.Matches(running.Replace("rename Home", "rename Other")));
        Assert.False(state.Matches(running.Replace("hostname Home", "hostname Bridge0")));
        Assert.False(state.Matches(running.Replace("Home auto", "Bridge0 auto")));
        Assert.False(state.Matches(running.Replace("permit", "deny")));
        foreach (var extra in new[] { "\ninterface Bridge1\n    rename Home", "\ninterface Home" })
            Assert.False(new RouterClient.ConfigurationState(saved + extra).Matches(running + extra));
    }

    private sealed class TestRouter(string? failure = null) : HttpMessageHandler
    {
        public readonly List<string> Commands = [];
        public string Saved { get; private set; } = failure == "saved-drift" ? Baseline + "\nhostname changed" : Baseline;
        private string running = failure == "before" ? Baseline + "\nhostname changed" : Baseline;
        public int RunningReads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/auth")
                return new HttpResponseMessage(HttpStatusCode.OK);
            if (request.RequestUri.AbsolutePath == "/ci/startup-config.txt")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Saved) };
            if (request.RequestUri.AbsolutePath == "/rci/show/running-config")
            {
                RunningReads++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = running.Split('\n') }) };
            }
            Assert.Equal("/rci/", request.RequestUri.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
            var command = body!.RootElement.GetProperty("parse").GetString()!;
            Commands.Add(command);
            var status = "message";
            switch (command)
            {
                case "no ip route 9.141.0.0/16 Wireguard2": running = running.Replace("\n" + Other, ""); break;
                case Other + " !Example": running += "\n" + command; break;
                case Remove: running = running.Replace(Source + "\n", ""); break;
                case Add when failure == "second-command": status = "error"; break;
                case Add:
                case NewRoute: running += "\n" + command; break;
                case "system configuration save": Saved = running; break;
                default: Assert.Fail("Unexpected device command."); break;
            }
            if (failure == "unexpected-result") running += "\nhostname changed";
            if (failure == "invalid-save-reply" && command == "system configuration save") status = "error";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { parse = new { status = new[] { new { status } } } })
            };
        }
    }
}
