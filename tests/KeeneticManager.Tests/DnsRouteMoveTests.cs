using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public partial class DnsRouteTests
{
    private const string Subnet = "198.51.100.0/24";
    private const string Host = "203.0.113.8";
    private const string FirstRoute = "ip route " + Subnet + " Wireguard0 auto reject !Video";
    private const string SecondRoute = "ip route " + Host + "/32 Wireguard0 auto reject !Video";
    private const string Both = "\n" + FirstRoute + "\n" + SecondRoute;
    private const string FirstEntry = "\n    include " + Subnet;
    private const string BothEntries = FirstEntry + "\n    include " + Host;
    private static string Video(string entries = BothEntries, bool routed = true) =>
        Config(entries, routed ? Tunnel.ToString() : null, "Video");

    private static (string Command, string State)[] ToDns() =>
    [
        ($"{Group} description \"Video\"", Video("", false) + Both),
        ($"{Group} include {Subnet}", Video(FirstEntry, false) + Both),
        ($"{Group} include {Host}", Video(routed: false) + Both),
        ($"{Route} {Tunnel}", Video() + Both),
        ($"no ip route {Subnet} Wireguard0", Video() + "\n" + SecondRoute),
        ($"no ip route {Host}/32 Wireguard0", Video())
    ];

    private static (string Command, string State)[] ToIPv4() =>
    [
        (FirstRoute, Video() + "\n" + FirstRoute),
        (SecondRoute, Video() + Both),
        ($"no {Route} Wireguard0", Video(routed: false) + Both),
        ($"no {Group}", Base + Both)
    ];

    private static RouteDraft Moving(bool toDns)
    {
        var draft = new RouteDraft(Address, toDns ? Base + Both : Video());
        var issue = toDns ? draft.StageRoutesToDns(draft.Report.Routes.Skip(1).ToArray(), "Video") :
            draft.StageDnsToRoutes(Id);
        Assert.Null(issue);
        Assert.Equal(1, draft.PlanCount);
        Assert.True(draft.HasExclusivePlan);
        Assert.False(draft.StageAddition("203.0.113.33", "ISP"));
        return draft;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Move_verifies_both_kinds_of_rules_before_one_save(bool toDns)
    {
        var draft = Moving(toDns);
        var steps = toDns ? ToDns() : ToIPv4();
        var plan = draft.DnsRoutes!;
        Assert.Equal(steps.Select(s => s.Command), plan.Steps.Select(s => s.Command));
        Assert.True(plan.MatchesProgress(draft.Baseline, 0));
        for (int i = 0; i < steps.Length; i++)
        {
            var current = steps[i].State;
            Assert.True(plan.MatchesProgress(current, i + 1));
            Assert.False(plan.MatchesProgress(current, i));
            Assert.False(plan.MatchesProgress(current.Replace("cache-size 100", "cache-size 101"), i + 1));
            Assert.False(plan.MatchesProgress(current + "\nip route 203.0.113.63 ISP", i + 1));
        }
        var device = new Device(draft.Baseline, steps);
        using var client = new RouterClient(Address, device);
        Assert.Equal(steps[^1].State, await client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(device.Saved, device.Running);
        Assert.Equal(steps.Select(s => s.Command).Append("system configuration save"), device.Commands);
    }

    [Fact]
    public async Task Appending_and_extracting_only_explicit_IPv4_keeps_the_other_members_and_binding()
    {
        const string retained = One + "\n    include 2001:db8::1\n    exclude mail.example.com\n    exclude 203.0.113.8";
        var both = Video(retained + FirstEntry) + "\n" + FirstRoute;
        var initial = Video(retained) + "\n" + FirstRoute;
        var added = Video(retained + FirstEntry);
        var source = new RouteDraft(Address, initial);
        Assert.Null(source.StageRoutesToDns([source.Report.Routes.Last()], "ignored", Id));
        using var forward = new RouterClient(Address, new Device(initial,
            ($"{Group} include {Subnet}", both), ($"no ip route {Subnet} Wireguard0", added)));
        Assert.Equal(added, await forward.ApplyRoutesAsync(source, null, default));
        var target = new RouteDraft(Address, added);
        Assert.Null(target.StageDnsToRoutes(Id));
        using var backward = new RouterClient(Address, new Device(added,
            (FirstRoute, both), ($"no {Group} include {Subnet}", initial)));
        Assert.Equal(initial, await backward.ApplyRoutesAsync(target, null, default));
    }

    [Theory]
    [InlineData("ip route default Wireguard0", "DnsMoveUnsupported")]
    [InlineData("ip route 198.51.100.1 Wireguard0 metric 5", "DnsMoveUnsupported")]
    [InlineData("ip route 198.51.100.1 192.0.2.7 ISP", "DnsMoveUnsupported")]
    [InlineData("ip route 198.51.100.1 Wireguard0 !KM:Video", "DnsMoveManaged")]
    [InlineData("ip route 198.51.100.1 Wireguard0 !KM2:invalid", "DnsMoveManaged")]
    [InlineData("ip route 198.51.100.1 Wireguard0 !a;b", "DnsMoveUnsupported")]
    [InlineData("ip route 192.0.2.1 ISP", "DnsMoveRouter")]
    [InlineData(FirstRoute + "\nip route 203.0.113.8 Wireguard0 auto", "DnsMoveDifferent")]
    [InlineData(FirstRoute + "\nip route 203.0.113.8 ISP auto reject", "DnsMoveDifferent")]
    [InlineData(FirstRoute + "\n" + FirstRoute, "DnsMoveUnsupported")]
    public void Unsafe_or_incompatible_static_selections_never_create_a_partial_plan(string selection, string expected)
    {
        var draft = new RouteDraft(Address, Base + "\n" + selection);
        Assert.Equal(expected, draft.StageRoutesToDns(draft.Report.Routes.Skip(1).ToArray(), "Video"));
        Assert.Equal(0, draft.PlanCount);
        Assert.Null(draft.DnsRoutes);
    }

    [Theory]
    [InlineData(One + "\n    include 2001:db8::/48", "DnsMoveNoIPv4")]
    [InlineData(FirstEntry + "\n    exclude 198.51.100.10", "DnsMoveExcluded")]
    [InlineData(FirstEntry + "\n    exclude example.com", "DnsMoveExcluded")]
    [InlineData(One + FirstEntry + "\n    exclude 198.51.0.0/16", "DnsMoveExcluded")]
    [InlineData("\n    include 0.0.0.0/0", "DnsMoveDefault")]
    [InlineData("\n    include 192.0.2.0/24", "DnsMoveConflict")]
    public void Does_not_promote_dns_answers_or_bypass_exclusions(string entries, string issue)
    {
        var draft = new RouteDraft(Address, Video(entries));
        Assert.Equal(issue, draft.StageDnsToRoutes(Id));
        Assert.Equal(0, draft.PlanCount);
    }

    [Fact]
    public void Conflicts_and_offline_or_pending_operations_are_blocked_in_both_directions()
    {
        var draft = new RouteDraft(Address, Video() + Both);
        Assert.Equal("DnsMoveConflict", draft.StageDnsToRoutes(Id));
        Assert.Equal("DnsMoveConflict", draft.StageRoutesToDns([draft.Report.Routes.Last()], "Other"));
        draft = new RouteDraft(null, Video() + Both);
        Assert.NotNull(draft.StageDnsToRoutes(Id));
        Assert.NotNull(draft.StageRoutesToDns([draft.Report.Routes.Last()], "Other"));
        draft = new RouteDraft(Address, Video(One + "\n    exclude 203.0.113.8") + Both);
        var route = draft.Report.Routes.Last();
        Assert.Equal("DnsMoveExcluded", draft.StageRoutesToDns([route], "", Id));
        Assert.Equal("DnsMoveDifferent", draft.StageRoutesToDns([route], "", "News"));
        Assert.Equal("DnsMoveUnsupported", draft.StageRoutesToDns([route with { Network = "198.51.100.9/32" }], "New"));
        Assert.Null(draft.StageRoutesToDns([route], "New"));
        var original = draft.DnsRoutes;
        Assert.NotNull(draft.StageDnsToRoutes(Id));
        Assert.Same(original, draft.DnsRoutes);
        draft.Undo(0);
        Assert.False(draft.HasExclusivePlan);
        Assert.Equal(0, draft.PlanCount);
        draft = new RouteDraft(Address, Video(routed: false));
        Assert.Equal("DnsMoveNoExit", draft.StageDnsToRoutes(Id));
    }

    [Theory]
    [InlineData("ISP")]
    [InlineData("Wireguard0 auto")]
    [InlineData("Wireguard0 auto reject")]
    public void Interface_and_flags_survive_round_trip_including_single_host_routes(string settings)
    {
        var draft = new RouteDraft(Address, Base + $"\nip route {Host} {settings}");
        Assert.Null(draft.StageRoutesToDns([draft.Report.Routes.Last()], "Apps"));
        var plan = draft.DnsRoutes!;
        Assert.Equal(settings, plan.After!.Route!.ToString());
        Assert.Equal(Host, Assert.Single(plan.After.Includes));
        var config = Config($"\n    include {Host}", settings, "Apps");
        Assert.True(plan.Matches(config, plan.After));
        Assert.True(plan.Matches(config.Replace(Host, Host + "/32"), plan.After));
        Assert.False(plan.Matches(config.Replace(Host, "203.0.113.8/31"), plan.After));
        var reverse = new RouteDraft(Address, config);
        Assert.Null(reverse.StageDnsToRoutes(Id));
        Assert.Equal($"ip route {Host}/32 {settings} !Apps", reverse.DnsRoutes!.Steps[0].Command);
    }

    [Fact]
    public void Interrupted_move_offers_a_static_rollback_only_while_dns_is_unchanged()
    {
        var draft = Moving(false);
        var hashes = RouterClient.RouteStepHashes(draft).ToArray();
        var states = ToIPv4();
        Assert.Equal([$"no ip route {Subnet} Wireguard0"],
            RouterClient.PreviewInterruptedRoutes(draft.Baseline, states[0].State, hashes)!);
        Assert.Equal([$"no ip route {Host}/32 Wireguard0", $"no ip route {Subnet} Wireguard0"],
            RouterClient.PreviewInterruptedRoutes(draft.Baseline, states[1].State, hashes)!);
        Assert.Null(RouterClient.PreviewInterruptedRoutes(draft.Baseline, states[2].State, hashes));
        Assert.Null(RouterClient.PreviewInterruptedRoutes(draft.Baseline, states[3].State, hashes));
        Assert.Empty(RouterClient.RouteStepHashes(Moving(true)));
    }

    [Fact]
    public async Task Changed_static_parameters_block_both_source_removal_and_blind_rollback()
    {
        var draft = Moving(false);
        var unexpected = Video() + "\n" + FirstRoute.Replace(" auto reject", "");
        var device = new Device(draft.Baseline, (FirstRoute, unexpected));
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(draft.Baseline, device.Saved);
        Assert.Equal(unexpected, device.Running);
        Assert.Equal(FirstRoute, Assert.Single(device.Commands));
    }

    [Fact]
    public async Task Lost_static_removal_ack_restores_the_static_rule_before_removing_the_dns_list()
    {
        var draft = Moving(true);
        var device = new Device(draft.Baseline, [.. ToDns().Take(5),
            (FirstRoute, Video() + Both), ($"no {Route} Wireguard0", Video(routed: false) + Both),
            ($"no {Group}", draft.Baseline)]) { LoseResponse = 5 };
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.DnsRoutesRestored, error.Kind);
        Assert.Equal(draft.Baseline, device.Running);
        Assert.DoesNotContain("system configuration save", device.Commands);
    }

    [Fact]
    public async Task Lost_list_deletion_ack_restores_the_dns_rule_before_removing_static_routes()
    {
        var draft = Moving(false);
        var device = new Device(draft.Baseline, [.. ToIPv4(), .. ToDns().Take(4),
            ($"no ip route {Host}/32 Wireguard0", Video() + "\n" + FirstRoute),
            ($"no ip route {Subnet} Wireguard0", Video())]) { LoseResponse = 4 };
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.DnsRoutesRestored, error.Kind);
        Assert.Equal(draft.Baseline, device.Running);
        Assert.DoesNotContain("system configuration save", device.Commands);
    }

    [Fact]
    public async Task Ignored_addition_keeps_source_list_and_only_undoes_confirmed_additions()
    {
        var draft = Moving(false);
        var device = new Device(Video(), ToIPv4()[0], (SecondRoute, Video() + "\n" + FirstRoute),
            ($"no ip route {Subnet} Wireguard0", Video()));
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.DnsRoutesRestored, error.Kind);
        Assert.Equal(Video(), device.Running);
        Assert.Equal(3, device.Commands.Count);
    }

    [AvaloniaFact]
    public async Task Group_picker_offers_only_matching_lists_and_preserves_their_contents()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var device = new Device(Config(One, Tunnel.ToString()) + Both);
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Press(Find<Button>("ConnectButton"));
            while (!Find<Grid>("GroupView").IsEffectivelyVisible) await Task.Delay(10, deadline.Token);
            window.UpdateLayout();
            var button = Find<ItemsControl>("RouteGroupList").GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "GroupToDns");
            Press(button);
            Dispatcher.UIThread.RunJobs();
            var flyout = Assert.IsType<Flyout>(FlyoutBase.GetAttachedFlyout(button));
            var panel = Assert.IsType<StackPanel>(flyout.Content);
            var picker = Assert.Single(panel.Children.OfType<ComboBox>());
            Assert.True(picker.IsEffectivelyVisible);
            Assert.Equal(["+ Новый список", "Work"], picker.Items.OfType<string>());
            picker.SelectedIndex = 1;
            Assert.False(Assert.Single(panel.Children.OfType<TextBox>()).IsVisible);
            Press(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary")));
            var plan = Assert.Single(Find<ListBox>("PlanList").Items.OfType<PlanRow>());
            Assert.Contains("Work", plan.Description);
            Assert.StartsWith($"{Group} include {Subnet}", plan.Commands.Split("\n\n")[1]);
            Assert.DoesNotContain("no object-group", plan.Commands);
            Assert.DoesNotContain("description", plan.Commands);
            Assert.DoesNotContain("dns-proxy", plan.Commands);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); directory.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Move_buttons_preview_undo_and_apply_a_round_trip(string language)
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var device = new Device(Base + Both, [.. ToDns(), ("system configuration save", Video()), .. ToIPv4()]);
        var window = new MainWindow(path, address => new RouterClient(address, device)) { Width = 1100, Height = 720 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Press(Button button)
        {
            Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, button.Name ?? button.Content?.ToString());
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        void Click(string name) => Press(Find<Button>(name));
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        async Task Until(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, deadline.Token);
            Layout();
        }
        var plans = Find<ListBox>("PlanList");
        var rows = Find<ItemsControl>("DnsListRows");
        var routes = Find<ItemsControl>("Routes");
        var tabs = Find<TabControl>("RouteTabs");
        async Task Undo()
        {
            var plan = Assert.Single(plans.Items.OfType<PlanRow>());
            await Until(() => plans.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.DataContext, plan)));
            Press(plans.GetVisualDescendants().OfType<Button>().First(b => Equals(b.DataContext, plan)));
            Layout();
            Assert.Empty(plans.Items);
        }
        void PickList(Button button)
        {
            Press(button);
            Layout();
            var flyout = Assert.IsType<Flyout>(FlyoutBase.GetAttachedFlyout(button));
            var panel = Assert.IsType<StackPanel>(flyout.Content);
            var name = Assert.Single(panel.Children.OfType<TextBox>());
            Assert.Equal("Video", name.Text);
            var stage = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("primary"));
            name.Text = "News";
            Press(stage);
            Assert.True(flyout.IsOpen);
            Assert.Empty(plans.Items);
            name.Text = "Video";
            Press(stage);
            Layout();
            Assert.False(flyout.IsOpen);
            Assert.Contains($"no ip route {Subnet}", Assert.Single(plans.Items.OfType<PlanRow>()).Commands);
            Assert.Empty(device.Commands);
        }
        window.Show();
        try
        {
            Find<ComboBox>("ThemePicker").SelectedIndex = 2;
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            await Until(() => Find<Grid>("GroupView").IsEffectivelyVisible);
            var groups = Find<ItemsControl>("RouteGroupList");
            Button GroupButton() => groups.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "GroupToDns");
            Assert.Equal(3, Grid.GetColumn(GroupButton()));
            await DocumentationTests.CaptureAfterLayoutAsync(window, "convert-group-" + language);
            window.Width = 720;
            Layout();
            Assert.Equal(1, Grid.GetRow(GroupButton()));
            await DocumentationTests.CaptureAfterLayoutAsync(window, "convert-group-small-" + language);
            PickList(GroupButton());
            await Undo();
            Assert.Equal(Find<TabItem>("ConfiguredTab"), tabs.SelectedItem);
            Click("ShowRouteTable");
            Click("ChooseRoutes");
            foreach (var row in routes.Items.OfType<SelectableRoute>())
                if (row.Route.Fields.Comment == "Video") row.IsMarked = true;
            Layout();
            void CheckLayout()
            {
                var actions = Find<WrapPanel>("EditActions");
                var move = Find<Button>("StageMove");
                Assert.True(move.Bounds.Bottom <= actions.Bounds.Height,
                    $"Move {move.Bounds}, actions {actions.Bounds}");
                Assert.True(routes.Bounds.Height >= 64, $"Routes {routes.Bounds}");
            }
            CheckLayout();
            await DocumentationTests.CaptureAfterLayoutAsync(window, "convert-selection-small-" + language);
            window.Height = 440;
            Layout();
            CheckLayout();
            Find<ScrollViewer>("RouteTableScroll").ScrollToEnd();
            await DocumentationTests.CaptureAfterLayoutAsync(window, "convert-selection-short-" + language);
            window.Height = 720;
            Layout();
            PickList(Find<Button>("SelectedToDns"));
            await Undo();
            Assert.Equal(2, routes.Items.OfType<SelectableRoute>().Count(r => r.IsMarked));
            window.Width = 1100;
            Layout();
            CheckLayout();
            await DocumentationTests.CaptureAfterLayoutAsync(window, "convert-selection-" + language);
            PickList(Find<Button>("SelectedToDns"));
            await DocumentationTests.CaptureAfterLayoutAsync(window, "convert-plan-" + language);
            Click("ApplyPlanButton");
            await Until(() => plans.ItemCount == 0 && tabs.SelectedItem == Find<TabItem>("DnsRoutesTab") &&
                rows.Items.OfType<DnsListRow>().Any(r => r.Name == "Video"));
            Assert.Equal(Video(), device.Saved);
            var open = rows.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DnsOpen" &&
                b.DataContext is DnsListRow { Name: "Video" });
            Press(open);
            Layout();
            Assert.Contains("2", Find<Button>("DnsToRoutes").Content?.ToString());
            await DocumentationTests.CaptureAfterLayoutAsync(window, "convert-dns-" + language);
            Click("DnsShowAddresses");
            Assert.False(Find<Button>("DnsToRoutes").IsVisible);
            Click("DnsShowExcludes");
            Assert.False(Find<Button>("DnsToRoutes").IsVisible);
            Click("DnsShowIncludes");
            Assert.True(Find<Button>("DnsToRoutes").IsEffectivelyVisible);
            Find<TextBox>("DnsIncludes").Text += "\nexample.com";
            Assert.False(Find<Button>("DnsToRoutes").IsVisible);
            Click("DnsReset");
            Click("DnsToRoutes");
            Assert.Contains(SecondRoute, Assert.Single(plans.Items.OfType<PlanRow>()).Commands);
            await Undo();
            Assert.Equal(7, device.Commands.Count);
            Click("DnsToRoutes");
            Click("ApplyPlanButton");
            await Until(() => plans.ItemCount == 0 && tabs.SelectedItem == Find<TabItem>("ConfiguredTab"));
            Assert.Equal(Base + Both, device.Saved);
            Assert.True(Find<Grid>("RouteTableView").IsEffectivelyVisible);
            Assert.Equal("Video", Find<TextBox>("Search").Text);
            Assert.Equal(2, routes.Items.OfType<KeeneticManager.Core.StaticRoute>().Count());
            Assert.Equal(2, device.Commands.Count(command => command == "system configuration save"));
        }
        finally { window.Close(); directory.Delete(true); }
    }
}
