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
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public partial class RouteApplyTests
{
    private static readonly Uri Address = new("http://192.0.2.1/");
    private const string Source = "ip route 4.160.0.0 255.255.240.0 Wireguard2 auto !Microsoft+LinkedIn";
    private const string Other = "ip route 9.141.0.0/16 Wireguard2 auto";
    private const string Baseline = "interface Wireguard2\nexit\ninterface Wireguard3\nexit\n" + Source + "\n" + Other;
    private const string Remove = "no ip route 4.160.0.0/20 Wireguard2";
    private const string Add = "ip route 4.160.0.0/20 Wireguard3 auto !Microsoft+LinkedIn";
    private const string Restore = "ip route 4.160.0.0/20 Wireguard2 auto !Microsoft+LinkedIn";
    private const string RemoveAdded = "no ip route 4.160.0.0/20 Wireguard3";
    private const string NewRoute = "ip route 203.0.113.42/32 Wireguard3";

    private const string SplitSource = "ip route 192.0.2.0/24 Wireguard2 auto !KM:Work+Calls";
    private const string FirstHalf = "ip route 192.0.2.0/25 Wireguard2 auto !KM:Calls+Work";
    private const string SecondHalf = "ip route 192.0.2.128/25 Wireguard2 auto !KM:Calls";
    private const string RemoveWhole = "no ip route 192.0.2.0/24 Wireguard2";
    private const string RemoveFirstHalf = "no ip route 192.0.2.0/25 Wireguard2";
    private const string RemoveSecondHalf = "no ip route 192.0.2.128/25 Wireguard2";

    [Theory]
    [InlineData(null)]
    [InlineData("second-prefix")]
    [InlineData("missing-prefix")]
    [InlineData("lost-whole-removal")]
    [InlineData("lost-first-addition")]
    public async Task Split_installs_retained_prefixes_before_removing_source_and_saving(string? failure)
    {
        const string exception = "ip route 192.0.2.16/28 Wireguard3 !Manual";
        var config = Baseline + "\n" + exception + "\n" + SplitSource;
        var router = new TestRouter(failure, config);
        using var client = new RouterClient(Address, router);
        var plan = new RouteDraft(Address, config);
        AssignedProfile[] assignments = [new(ServiceProfile.FromNetworks("Work", "192.0.2.0/25"), "Wireguard2")];
        Assert.Equal(1, plan.StagePartialRoute(plan.Report.Routes.Last().Line, assignments).Added);
        Assert.Empty(router.Commands);
        if (failure != null)
        {
            var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(plan, null, default));
            Assert.Equal(RouterError.RoutesRestored, error.Kind);
            string[] expected = failure switch
            {
                "lost-whole-removal" => [FirstHalf, SecondHalf, RemoveWhole, SplitSource, RemoveSecondHalf, RemoveFirstHalf],
                "lost-first-addition" => [FirstHalf, RemoveFirstHalf],
                _ => [FirstHalf, SecondHalf, RemoveFirstHalf]
            };
            Assert.Equal(expected, router.Commands);
            Assert.Equal(config, router.Running);
            Assert.Equal(config, router.Saved);
            return;
        }
        var saved = await client.ApplyRoutesAsync(plan, null, default);
        Assert.Equal(new[] { FirstHalf, SecondHalf, RemoveWhole, "system configuration save" }, router.Commands);
        Assert.Equal(Baseline + "\n" + exception + "\n" + FirstHalf + "\n" + SecondHalf, saved);
    }

    [Theory]
    [InlineData("before", 0)]
    [InlineData("saved-drift", 0)]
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

    [Theory]
    [InlineData(" !Label;note")]
    [InlineData(" !Label\tnote")]
    public async Task Mixed_plan_rejects_an_unsupported_restore_command_before_any_write(string comment)
    {
        var config = Baseline + comment;
        var router = new TestRouter("second-command", config);
        using var client = new RouterClient(Address, router);
        var plan = new RouteDraft(Address, config);
        Assert.True(plan.Stage([plan.Report.Routes[1]], null));
        Assert.True(plan.Stage([plan.Report.Routes[0]], "Wireguard3"));

        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(plan, null, default));

        Assert.Equal(RouterError.RouteCommandUnsupported, error.Kind);
        Assert.Empty(router.Commands);
        Assert.Equal(config, router.Running);
        Assert.Equal(config, router.Saved);
    }

    [Theory]
    [InlineData("second-command")]
    [InlineData("ignored-add")]
    [InlineData("lost-remove")]
    [InlineData("lost-add")]
    [InlineData("lost-rollback")]
    public async Task Interrupted_replacement_restores_only_applied_steps_without_saving(string failure)
    {
        var router = new TestRouter(failure);
        using var client = new RouterClient(Address, router);
        var plan = new RouteDraft(Address, Baseline);
        Assert.True(plan.Stage([plan.Report.Routes[0]], "Wireguard3"));

        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(plan, null, default));

        Assert.Equal(RouterError.RoutesRestored, error.Kind);
        string[] commands = failure switch
        {
            "lost-remove" => [Remove, Restore],
            "lost-add" or "lost-rollback" => [Remove, Add, RemoveAdded, Restore],
            _ => [Remove, Add, Restore]
        };
        Assert.Equal(commands, router.Commands);
        Assert.Equal(Baseline, router.Running);
        Assert.Equal(Baseline, router.Saved);
    }

    [Theory]
    [InlineData(Add)]
    [InlineData("system configuration save")]
    public async Task Cancellation_before_sending_a_command_still_restores_the_original_route(string cancelAt)
    {
        var router = new TestRouter();
        using var client = new RouterClient(Address, router);
        using var cancellation = new CancellationTokenSource();
        var plan = new RouteDraft(Address, Baseline);
        Assert.True(plan.Stage([plan.Report.Routes[0]], "Wireguard3"));
        void Cancel(string command)
        {
            if (command == cancelAt) cancellation.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ApplyRoutesAsync(plan, Cancel, cancellation.Token));

        string[] commands = cancelAt == Add ? [Remove, Restore] : [Remove, Add, RemoveAdded, Restore];
        Assert.Equal(commands, router.Commands);
        Assert.Equal(Baseline, router.Running);
        Assert.Equal(Baseline, router.Saved);
    }

    [Theory]
    [InlineData("concurrent-running")]
    [InlineData("concurrent-startup")]
    [InlineData("drift-during-rollback")]
    public async Task Foreign_changes_stop_recovery_before_the_next_write(string failure)
    {
        var router = new TestRouter(failure);
        using var client = new RouterClient(Address, router);
        var plan = new RouteDraft(Address, Baseline);
        Assert.True(plan.Stage([plan.Report.Routes[0]], "Wireguard3"));

        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(plan, null, default));

        Assert.Equal(RouterError.StateMismatch, error.Kind);
        string[] commands = failure == "drift-during-rollback" ? [Remove, Add, RemoveAdded] : [Remove, Add];
        Assert.Equal(commands, router.Commands);
        Assert.Contains("hostname changed", failure == "concurrent-startup" ? router.Saved : router.Running);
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

    [Theory]
    [InlineData("no mobile name-servers", true)]
    [InlineData("mobile name-servers", false)]
    public async Task Route_addition_accepts_equivalent_dns_syntax_and_stops_before_writing_on_dns_change(
        string runningCommand, bool equivalent)
    {
        var saved = "interface UsbQmi0\n    mobile no name-servers\nexit\n" + Baseline;
        var running = saved.Replace("mobile no name-servers", runningCommand);
        var router = new TestRouter(baseline: saved, initialRunning: running);
        using var client = new RouterClient(Address, router);
        var draft = new RouteDraft(Address, saved);
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));

        if (!equivalent)
        {
            var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
            Assert.Equal(RouterError.StateMismatch, error.Kind);
            Assert.Equal(SnapshotConflict.UnsavedChanges, error.Conflict);
            Assert.Empty(router.Commands);
            Assert.Equal(saved, router.Saved);
            return;
        }

        var result = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal([NewRoute, "system configuration save"], router.Commands);
        Assert.Equal(running + "\n" + NewRoute, result);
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
            window.FindControl<ComboBox>("RouteGroup")!.SelectedIndex = 0;
            while (routes.ItemCount != 2) await Task.Delay(10, timeout.Token);
            Click("ShowRouteTable");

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

    [Fact]
    public void Comment_batch_rejects_conflicts_without_changing_the_plan()
    {
        var draft = new RouteDraft(Address, Baseline + "\nip route 192.0.2.0/24 Wireguard2");
        var first = draft.Report.Routes[1];
        var second = draft.Report.Routes[2];
        Assert.False(draft.StageComments([]));
        Assert.False(draft.StageComments([(first, "A"), (first, "B")]));
        Assert.False(draft.StageComments([(first, "A"), (second, new string('B', 97))]));
        Assert.Empty(draft.Changes);
        Assert.True(draft.StageComment(second, "Keep"));
        Assert.False(draft.StageComments([(first, "A"), (second, "Replace")]));
        Assert.EndsWith(" !Keep", Assert.Single(draft.Changes).AddCommand);
    }

    [AvaloniaTheory]
    [InlineData("ru", "Example (частично)", "Добавить выбранные в план")]
    [InlineData("en", "Example (partial)", "Add selected to plan")]
    public async Task Comment_suggestions_stage_one_or_all_eligible_rows_including_offscreen_rows(
        string language, string partialLabel, string stageLabel)
    {
        const string network = "4.16.0.0/20";
        var networks = string.Join('\n', Enumerable.Range(0, 278).Select(i => $"10.{i / 256}.{i % 256}.0/24"));
        var routes = string.Join('\n', networks.Split('\n').Select(net => $"ip route {net} Wireguard1 auto"));
        var router = new TestRouter(baseline: $"""
            interface Wireguard1
            exit
            ip route 4.16.0.0 255.255.240.0 Wireguard1 auto
            {routes}
            ip route 192.0.2.0/24 Wireguard1 auto reject
            ip route 198.51.100.0/24 Wireguard1
            ip route 203.0.113.0/24 Wireguard1
            ip route default Wireguard1
            """);
        var catalog = new RockBlackCatalog("0123456789abcdef0123456789abcdef01234567",
            new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero), [
            ServiceProfile.FromNetworks("Microsoft", network + "\n" + networks),
            ServiceProfile.FromNetworks("xbox", network + "\n" + networks),
            ServiceProfile.FromNetworks("Example", "192.0.2.0/25"),
            ServiceProfile.FromNetworks(new string('A', 48), "198.51.100.0/24"),
            ServiceProfile.FromNetworks(new string('B', 48), "198.51.100.0/24")
        ]);
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var window = new MainWindow(path, address => new RouterClient(address, router),
            downloadCatalog: _ => Task.FromResult(catalog)) { Width = 1340, Height = 960 };
        window.Show();
        try
        {
            T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Find<Button>(name).Press();
            Find<ComboBox>("ThemePicker").SelectedIndex = 2;
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (window.ConfiguredRouteCount() != 283) await Task.Delay(10, timeout.Token);
            window.OpenRouteDiagnostics();
            Click("SuggestComments");
            var rows = Find<ItemsControl>("AnalysisRows");
            while (!Find<Button>("SuggestComments").IsEnabled) await Task.Delay(10, timeout.Token);
            window.UpdateLayout();
            MainWindow.AnalysisRow Row(int i) => Assert.IsType<MainWindow.AnalysisRow>(rows.Items[i]);
            Assert.Equal(283, rows.ItemCount);
            Assert.Equal("Microsoft + xbox", Row(0).Explanation);
            Assert.Equal(partialLabel, Row(279).Explanation);
            Assert.True(Row(280).Explanation.Length > 96);
            Assert.True(Row(281).Unknown);
            Assert.All(rows.Items.Cast<MainWindow.AnalysisRow>().Skip(280), row => Assert.Null(row.CommentChoice));
            var stage = Find<Button>("StageComments");
            Assert.False(stage.IsEnabled);
            Click("SelectComments");
            Assert.Equal($"{stageLabel} (280)", stage.Content);
            Click("ClearComments");
            Assert.False(stage.IsEnabled);
            var check = Assert.Single(rows.GetVisualDescendants().OfType<CheckBox>(), box => box.DataContext == Row(1).CommentChoice);
            check.IsChecked = true;
            Assert.True(Row(1).CommentChoice!.IsMarked);
            await DocumentationTests.CaptureAfterLayoutAsync(window, $"comments-{language}");
            Assert.Single(rows.GetVisualDescendants().OfType<Button>(), b => b is not CheckBox && b.DataContext == Row(0).CommentChoice).Press();
            var plan = Find<ItemsControl>("PlanList");
            Assert.Contains("ip route 4.16.0.0/20 Wireguard1 auto !Microsoft + xbox", Assert.Single(plan.Items.Cast<PlanRow>()).Commands);
            Click("NavigateBack");
            Assert.Null(Row(0).CommentChoice);
            Assert.True(Row(1).CommentChoice!.IsMarked);
            Click("SelectComments");
            Assert.Equal($"{stageLabel} (279)", stage.Content);
            stage.Press();
            Assert.Equal(280, plan.ItemCount);
            Assert.Contains(plan.Items.Cast<PlanRow>(), item => item.Commands.Contains("auto reject !" + partialLabel));
            Assert.Empty(router.Commands);
        }
        finally
        {
            window.Close();
            directory.Delete(true);
        }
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
            while (window.ConfiguredRouteCount() != 2) await Task.Delay(10, timeout.Token);
            window.OpenRouteDiagnostics();
            Click("SuggestComments");
            var rows = window.FindControl<ItemsControl>("AnalysisRows")!;
            while (rows.ItemCount != 1) await Task.Delay(10, timeout.Token);
            window.UpdateLayout();
            Assert.Single(rows.GetVisualDescendants().OfType<Button>(), b => b.DataContext is MainWindow.AnalysisRow).Press();
            Assert.False(window.FindControl<Button>("LookupNetwork")!.IsVisible);
            var input = window.FindControl<TextBox>("CommentInput")!;
            Assert.Equal("Google + Telegram + YouTube", input.Text);
            Assert.False(window.FindControl<WrapPanel>("CommentActions")!.IsEffectivelyEnabled);
            Assert.False(rows.GetVisualDescendants().OfType<CheckBox>().Single().IsEffectivelyEnabled);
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

    [Fact]
    public void Ipv6_subnet_binding_matches_a_unique_alias_without_changing_journal_fingerprints()
    {
        const string prefix = "interface Bridge0\n    rename LAN\n!\ninterface Bridge1\n    rename Guest\n!\n";
        const string saved = prefix + "ipv6 subnet Local\n    bind LAN\n    mode slaac\n!";
        const string running = prefix + "ipv6 subnet Local\n    bind Bridge0\n    mode slaac\n!";
        var stored = new RouterClient.ConfigurationState(saved);
        var current = new RouterClient.ConfigurationState(running);
        Assert.True(stored.Matches(current));
        Assert.True(current.Matches(stored));
        Assert.NotEqual(stored.Fingerprint(), current.Fingerprint());
        var changed = new RouterClient.ConfigurationState(running.Replace("bind Bridge0", "bind Bridge1"));
        Assert.False(stored.Matches(changed));
        Assert.Equal(new SnapshotLocation(8, "ipv6 subnet › bind"), stored.DescribeDifference(changed).After);
        Assert.False(stored.Matches(running.Replace("subnet Local", "subnet Other")));
        Assert.False(stored.Matches(running.Replace("mode slaac", "mode dhcp")));
        foreach (var extra in new[] { "\ninterface Bridge2\n    rename LAN", "\ninterface LAN" })
            Assert.False(new RouterClient.ConfigurationState(saved + extra).Matches(running + extra));
        foreach (var section in new[] { "ipv6 policy Local", "ipv6 subnet", "ipv6 subnet Local extra", "ipv6 subnet Local\n  nested" })
            Assert.False(new RouterClient.ConfigurationState(saved.Replace("ipv6 subnet Local\n", section + "\n"))
                .Matches(running.Replace("ipv6 subnet Local\n", section + "\n")));
    }

    [AvaloniaFact]
    public async Task Extra_known_host_with_another_change_hides_private_values_and_blocks_writes_until_refresh()
    {
        const string first = "known host \"PrivateLaptop\" 02:00:00:00:00:01\n";
        const string extra = "known host \"PrivatePhone\" 02:00:00:00:00:02\n";
        const string last = "known host \"PrivatePrinter\" 02:00:00:00:00:03\n";
        var saved = new string('\n', 33) + first + last + Baseline + "\nhostname PrivateSaved";
        var running = saved.Replace(last, extra + last).Replace("PrivateSaved", "PrivateLive");
        var router = new TestRouter(baseline: saved, initialRunning: running);
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = "https://office.example.org";
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            var notice = Find<TextBlock>("SnapshotNotice");
            Assert.True(notice.IsEffectivelyVisible);
            Assert.Contains("строка 35", notice.Text);
            Assert.Contains("known host", notice.Text);
            Assert.Contains("сохранено 2 · действует 3", notice.Text);
            Assert.DoesNotContain("Private", notice.Text);
            Assert.DoesNotContain("02:00:00", notice.Text);
            Find<Button>("SnapshotToggle").Press();
            var details = Find<TextBlock>("SnapshotGroups");
            Assert.True(details.IsEffectivelyVisible);
            Assert.Contains("known host · только в startup-config — 0 · только в running-config — 1", details.Text);
            Assert.Contains("hostname · только в startup-config — 1", details.Text);
            Assert.DoesNotContain("Private", details.Text);
            Assert.DoesNotContain("02:00:00", details.Text);
            Assert.Empty(router.Commands);
            Assert.Equal(1, router.RunningReads);
            Find<Button>("SnapshotToggle").Press();

            Find<ComboBox>("TargetExit").SelectedItem = "Wireguard3";
            Find<TextBox>("NewNetwork").Text = "203.0.113.42/32";
            Find<Button>("StageAddition").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var list = Find<ListBox>("PlanList");
            Assert.Single(list.Items);
            Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
            window.UpdateLayout();
            list.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is PlanRow).Press();
            router.Running = saved;
            Find<Button>("SnapshotRefresh").Press();
            while (!Find<Button>("RefreshRouter").IsEnabled) await Task.Delay(10, limit.Token);
            Assert.Equal(2, router.RunningReads);
            Assert.False(notice.IsVisible);
            Assert.False(Find<ScrollViewer>("SnapshotDetails").IsVisible);
            Assert.Equal("", details.Text);
            Assert.Empty(router.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Changed_route_comment_shows_both_line_numbers_without_values_and_blocks_writes()
    {
        var saved = Baseline.Replace("Microsoft+LinkedIn", "PrivateSaved");
        var running = "! header\n" + saved.Replace("PrivateSaved", "PrivateLive");
        var router = new TestRouter(baseline: saved, initialRunning: running);
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = "https://office.example.org";
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            var notice = Find<TextBlock>("SnapshotNotice");
            Assert.True(notice.IsEffectivelyVisible);
            Assert.Contains("строка 5 · ip route", notice.Text);
            Assert.Contains("строка 6 · ip route", notice.Text);
            Assert.Contains("IPv4", notice.Text);
            Assert.Contains("комментари", notice.Text, StringComparison.OrdinalIgnoreCase);
            Find<Button>("SnapshotToggle").Press();
            var details = Find<TextBlock>("SnapshotGroups");
            Assert.True(details.IsEffectivelyVisible);
            Assert.Contains("ip route · только в startup-config — 1", details.Text);
            Assert.Contains("только в running-config — 1", details.Text);
            var visible = notice.Text + "\n" + details.Text;
            Assert.DoesNotContain("Private", visible);
            Assert.DoesNotContain("4.160.0.0", visible);
            Assert.DoesNotContain("Wireguard2", visible);
            Assert.Equal(1, router.RunningReads);
            Find<Button>("SnapshotToggle").Press();

            Find<ComboBox>("TargetExit").SelectedItem = "Wireguard3";
            Find<TextBox>("NewNetwork").Text = "203.0.113.42/32";
            Find<Button>("StageAddition").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(Find<ListBox>("PlanList").Items);
            Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.Empty(router.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    private const string PolicyWithAlias =
        "interface GigabitEthernet1\n    rename Uplink\n!\nip policy PrivatePolicy\n    permit global Uplink\nexit\n";

    [AvaloniaFact]
    public async Task Policy_warning_is_absent_for_an_alias_but_shows_the_command_for_a_changed_exit_after_refresh()
    {
        var saved = new string('\n', 4436) + PolicyWithAlias + Baseline;
        var running = saved.Replace("permit global Uplink", "permit global GigabitEthernet1");
        var router = new TestRouter(baseline: saved, initialRunning: running);
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = "https://office.example.org";
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            var notice = Find<TextBlock>("SnapshotNotice");
            Assert.False(notice.IsVisible);
            Find<Button>("RouterPageButton").Press();
            router.Running = saved.Replace("permit global Uplink", "permit global Wireguard2");
            Find<Button>("RefreshRouter").Press();
            while (!Find<Button>("RefreshRouter").IsEnabled) await Task.Delay(10, limit.Token);
            Assert.True(notice.IsEffectivelyVisible);
            Assert.Contains("4441 · ip policy › permit global", notice.Text);
            Assert.DoesNotContain("PrivatePolicy", notice.Text);
            Assert.DoesNotContain("Uplink", notice.Text);
            Assert.DoesNotContain("Wireguard2", notice.Text);
            Assert.Empty(router.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task Policy_permit_global_alias_accepts_both_snapshots_and_preserves_the_policy_when_applying()
    {
        var saved = new string('\n', 4436) + PolicyWithAlias + Baseline;
        var running = saved.Replace("permit global Uplink", "permit global GigabitEthernet1");
        var before = new RouterClient.ConfigurationState(saved);
        var after = new RouterClient.ConfigurationState(running);
        Assert.True(before.Matches(after));
        Assert.True(after.Matches(before));
        Assert.NotEqual(before.Fingerprint(), after.Fingerprint());
        var router = new TestRouter(baseline: saved, initialRunning: running);
        using var client = new RouterClient(Address, router);
        var draft = await client.ReadLiveDraftAsync(router.Saved, default);
        Assert.Null(draft.InitialDifference);
        Assert.Equal(saved, draft.SavedBaseline);
        Assert.Equal(running, draft.Baseline);
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));
        await client.CheckPlanSnapshotAsync(draft, default);
        Assert.Empty(router.Commands);
        await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal([NewRoute, "system configuration save"], router.Commands);
        Assert.Equal(running + "\n" + NewRoute, router.Saved);
    }

    [Theory]
    [InlineData("ip policy Office\n    permit global Uplink order 1")]
    [InlineData("ip policy Office\n    no permit global Uplink")]
    [InlineData("ip policy Office\n    description permit global Uplink")]
    [InlineData("ip policy Office\n    nested\n        permit global Uplink")]
    [InlineData("ip policy Office\n  nested\n    permit global Uplink")]
    [InlineData("ip policy\n    permit global Uplink")]
    [InlineData("ip policy Office extra\n    permit global Uplink")]
    [InlineData("ip policy Office\nexit\n    permit global Uplink")]
    [InlineData("ip hotspot\n    permit global Uplink")]
    [InlineData("permit global Uplink")]
    public void Policy_alias_requires_a_direct_single_interface_reference(string command)
    {
        const string prefix = "interface GigabitEthernet1\n    rename Uplink\n!\n";
        var stored = new RouterClient.ConfigurationState(prefix + command);
        Assert.False(stored.Matches(prefix + command.Replace("Uplink", "GigabitEthernet1")));
    }

    [Fact]
    public void Policy_alias_does_not_hide_ambiguous_names_reordering_or_other_changes()
    {
        const string saved = PolicyWithAlias + Baseline;
        var running = saved.Replace("permit global Uplink", "permit global GigabitEthernet1");
        foreach (var extra in new[] { "\ninterface Uplink", "\ninterface Wireguard9\n    rename Uplink" })
            Assert.False(new RouterClient.ConfigurationState(saved + extra).Matches(running + extra));
        var stored = new RouterClient.ConfigurationState(saved);
        Assert.False(stored.Matches(running.Replace("rename Uplink", "rename Other")));
        Assert.False(stored.Matches(running.Replace("ip policy PrivatePolicy", "ip policy Other")));
        Assert.False(stored.Matches(running.Replace("permit global", "no permit global")));
        Assert.False(stored.Matches(running + "\nhostname changed"));
        const string another = "    permit global Wireguard2\n";
        var first = saved.Replace("    permit global", another + "    permit global");
        var last = running.Replace("    permit global GigabitEthernet1\n", "    permit global GigabitEthernet1\n" + another);
        Assert.False(new RouterClient.ConfigurationState(first).Matches(last));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Policy_interface_change_still_blocks_writes_and_hides_both_names(bool changedAfterReading)
    {
        var saved = new string('\n', 4436) + PolicyWithAlias + Baseline;
        var equivalent = saved.Replace("permit global Uplink", "permit global GigabitEthernet1");
        var changed = saved.Replace("permit global Uplink", "permit global Wireguard2");
        var router = new TestRouter(baseline: saved, initialRunning: changedAfterReading ? equivalent : changed);
        using var client = new RouterClient(Address, router);
        var draft = await client.ReadLiveDraftAsync(saved, default);
        Assert.Equal(changedAfterReading, draft.InitialDifference == null);
        router.Running = changed;
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(changedAfterReading ? SnapshotConflict.UnsavedChanges : SnapshotConflict.InitialDifference, error.Conflict);
        var point = new SnapshotLocation(4441, "ip policy › permit global");
        Assert.Equal(new SnapshotDifference(point, point, SnapshotDetail.InterfaceReference), error.Difference);
        Assert.Empty(router.Commands);
    }

    private const string PortRole = """
        interface GigabitEthernet1
            rename ISP
            up
        !
        interface GigabitEthernet1/0
            rename 0
            role inet for ISP
            up
        !
        """;

    [Theory]
    [InlineData("inet")]
    [InlineData("iptv")]
    [InlineData("voip")]
    [InlineData("misc")]
    public void Port_role_resolves_only_declared_unambiguous_references(string role)
    {
        var saved = PortRole.Replace("inet", role).Replace("ISP", "Uplink");
        var running = saved.Replace("for Uplink", "for GigabitEthernet1");
        var stored = new RouterClient.ConfigurationState(saved);
        var current = new RouterClient.ConfigurationState(running);
        Assert.True(stored.Matches(current));
        Assert.True(current.Matches(stored));
        Assert.NotEqual(stored.Fingerprint(), current.Fingerprint());
        foreach (var extra in new[] { "\ninterface GigabitEthernet2\n    rename Uplink", "\ninterface Uplink" })
            Assert.False(new RouterClient.ConfigurationState(saved + extra).Matches(running + extra));
        Assert.False(stored.Matches(running.Replace("rename Uplink", "rename Other")));
        Assert.False(stored.Matches(running.Replace("for GigabitEthernet1", "for GigabitEthernet2")));
    }

    [Theory]
    [InlineData("interface GigabitEthernet1/0\n    role unknown for ISP")]
    [InlineData("interface GigabitEthernet1/0\n    role inet for ISP extra")]
    [InlineData("interface GigabitEthernet1/0\n    description role inet for ISP")]
    [InlineData("interface GigabitEthernet1/0\n    nested\n        role inet for ISP")]
    [InlineData("ip policy test\n    role inet for ISP")]
    [InlineData("role inet for ISP")]
    public void Port_role_does_not_substitute_names_outside_supported_commands(string command)
    {
        var saved = "interface GigabitEthernet1\n    rename ISP\nexit\n" + command;
        Assert.False(new RouterClient.ConfigurationState(saved).Matches(saved.Replace("for ISP", "for GigabitEthernet1")));
    }

    [Theory]
    [InlineData("role inet for GigabitEthernet2", "role inet for")]
    [InlineData("role iptv for GigabitEthernet1", "role iptv for")]
    public async Task Port_role_changes_block_writes_and_report_the_command_without_its_target(string command, string label)
    {
        var saved = new string('\n', 95) + PortRole + "\n" + Baseline;
        var router = new TestRouter(baseline: saved, initialRunning: saved.Replace("role inet for ISP", command));
        using var client = new RouterClient(Address, router);
        var draft = await client.ReadLiveDraftAsync(router.Saved, default);
        Assert.Equal(new SnapshotDifference(new(102, "interface GigabitEthernet › role inet for"),
            new(102, "interface GigabitEthernet › " + label),
            label == "role inet for" ? SnapshotDetail.InterfaceReference : SnapshotDetail.PortRole), draft.InitialDifference);
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(SnapshotConflict.InitialDifference, error.Conflict);
        Assert.Empty(router.Commands);
    }

    [Theory]
    [InlineData("\trole inet for ISP", nameof(SnapshotDetail.Indentation))]
    [InlineData("    role inet for  ISP", nameof(SnapshotDetail.Spacing))]
    [InlineData("    role inet for isp", nameof(SnapshotDetail.LetterCase))]
    [InlineData("    role inet for private-target", nameof(SnapshotDetail.InterfaceReference))]
    public void Port_role_details_explain_similar_lines_without_disclosing_parameter_values(string line, string detail)
    {
        var running = PortRole.Replace("    role inet for ISP", line);
        var difference = RouteDraft.FromRouter(Address, PortRole, running).InitialDifference;
        Assert.Equal(detail, difference?.Detail.ToString());
        Assert.DoesNotContain("private-target", difference!.ToString());
        Assert.DoesNotContain("ISP", difference.ToString());
    }

    [Fact]
    public async Task Port_role_alias_allows_preflight_and_route_application_without_changing_the_port()
    {
        var saved = new string('\n', 95) + PortRole + "\n" + Baseline;
        var running = saved.Replace("role inet for ISP", "role inet for GigabitEthernet1");
        var router = new TestRouter(baseline: saved, initialRunning: running);
        using var client = new RouterClient(Address, router);
        var draft = await client.ReadLiveDraftAsync(router.Saved, default);
        Assert.Null(draft.InitialDifference);
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));
        await client.CheckPlanSnapshotAsync(draft, default);
        Assert.Empty(router.Commands);
        await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal([NewRoute, "system configuration save"], router.Commands);
        Assert.Equal(running + "\n" + NewRoute, router.Saved);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Selected_partial_label_has_an_undoable_preview_and_only_a_router_plan_can_apply(bool fromFile)
    {
        const string label = "Telegram (256/65536)";
        var router = new TestRouter();
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(path, address => new RouterClient(address, router),
            downloadCatalog: _ => Task.FromResult(TestCatalog.Create(name =>
                name == "Telegram" ? "route add 9.141.0.0 mask 255.255.255.0 0.0.0.0"
                : "route add 9.141.0.0 mask 255.255.0.0 0.0.0.0")));
        window.Show();
        try
        {
            void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (fromFile)
            {
                using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Baseline));
                await window.ReadConfigurationAsync("example.txt", file);
            }
            else
            {
                window.FindControl<TextBox>("Address")!.Text = Address.ToString();
                window.FindControl<TextBox>("Password")!.Text = "example";
                Click(window.FindControl<Button>("ConnectButton")!);
                while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            }
            await window.AnalyzeRoutesAsync();
            await window.MatchRoutesAsync();
            var items = window.FindControl<ItemsControl>("DetailedAnalysisRows")!;
            void SelectLabel()
            {
                window.UpdateLayout();
                Click(items.GetVisualDescendants().OfType<Button>().Single(b =>
                    b.DataContext is RouteCommentChoice choice && choice.Profile.Name == "Telegram"));
            }
            SelectLabel();
            var list = window.FindControl<ListBox>("PlanList")!;
            var preview = Assert.IsType<PlanRow>(Assert.Single(list.Items));
            Assert.Contains(label, preview.Description);
            Assert.Contains(Other + " !" + label, preview.Commands);
            Assert.Empty(router.Commands);
            var apply = window.FindControl<Button>("ApplyPlanButton")!;
            Assert.Equal(!fromFile, apply.IsEnabled);
            if (fromFile)
            {
                window.UpdateLayout();
                Click(list.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is PlanRow));
                Assert.Empty(list.Items);
                Click(window.FindControl<Button>("RoutesPageButton")!);
                SelectLabel();
                Assert.Single(list.Items);
                Assert.Empty(router.Commands);
            }
            else
            {
                Click(apply);
                while (list.ItemCount != 0) await Task.Delay(10, timeout.Token);
                Assert.Equal(new[] { "no ip route 9.141.0.0/16 Wireguard2", Other + " !" + label,
                    "system configuration save" }, router.Commands);
                Assert.Contains(Source, router.Saved);
                Assert.Contains(Other + " !" + label, router.Saved);
                Assert.Empty(new RouteDraft(Address, router.Saved).ConfiguredServiceNames);
                await window.AnalyzeRoutesAsync();
                Assert.False(window.FindControl<Button>("MatchRoutes")!.IsEnabled);
            }
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Duplicate_preview_identifies_both_lines_and_cannot_execute(bool fromFile)
    {
        const string repeated = "ip route 4.160.0.0/20 Wireguard2 auto !Microsoft+LinkedIn";
        const string config = Baseline + "\n" + repeated + "\nip policy Guest\n    " + repeated;
        var router = new TestRouter(baseline: config);
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(path, address => new RouterClient(address, router));
        window.Show();
        try
        {
            void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (fromFile)
            {
                using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(config));
                await window.ReadConfigurationAsync("duplicates.txt", file);
            }
            else
            {
                window.FindControl<TextBox>("Address")!.Text = Address.ToString();
                window.FindControl<TextBox>("Password")!.Text = "example";
                Click(window.FindControl<Button>("ConnectButton")!);
                while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
                window.FindControl<ComboBox>("TargetExit")!.SelectedItem = "Wireguard3";
                window.FindControl<TextBox>("NewNetwork")!.Text = "203.0.113.42/32";
                Click(window.FindControl<Button>("StageAddition")!);
                Click(window.FindControl<Button>("RoutesPageButton")!);
            }
            await window.AnalyzeRoutesAsync();
            window.UpdateLayout();
            var items = window.FindControl<ItemsControl>("DetailedAnalysisRows")!;
            var repeat = Assert.Single(items.Items.Cast<RouteAnalysisRow>(), row => row.CanPreviewDuplicate);
            Assert.Equal(7, repeat.Line);
            Click(items.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.DataContext, repeat) &&
                Equals(b.Content, repeat.DuplicateCaption)));
            var list = window.FindControl<ListBox>("PlanList")!;
            var preview = Assert.Single(list.Items.Cast<PlanRow>(), row => row.IsDuplicatePreview);
            Assert.Contains("5: " + Source, preview.Commands);
            Assert.Contains("7: " + repeated, preview.Commands);
            var apply = window.FindControl<Button>("ApplyPlanButton")!;
            Assert.False(apply.IsEnabled);
            Click(apply);
            Assert.Empty(router.Commands);
            window.UpdateLayout();
            Click(list.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.DataContext, preview)));
            Assert.Equal(!fromFile, apply.IsEnabled);
            if (!fromFile)
            {
                Click(apply);
                while (list.ItemCount != 0) await Task.Delay(10, timeout.Token);
                Assert.Equal(new[] { NewRoute, "system configuration save" }, router.Commands);
                Assert.Contains(config, router.Saved);
            }
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task Login_and_refresh_display_the_live_configuration_and_flag_an_initial_difference_before_planning()
    {
        const string saved = "interface UsbQmi0\n    mobile no name-servers\nexit\n" + Baseline;
        var router = new TestRouter(baseline: saved, initialRunning: saved.Replace("mobile no name-servers", "mobile name-servers"));
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            var notice = Find<TextBlock>("SnapshotNotice");
            Assert.True(notice.IsEffectivelyVisible);
            Assert.Contains("Уже при чтении", notice.Text);
            Assert.Contains("interface UsbQmi", notice.Text);
            Assert.Equal(1, router.RunningReads);
            Click("ConfigurationPageButton");
            Assert.Contains("mobile name-servers", Find<AvaloniaEdit.TextEditor>("ConfigurationText").Text);
            Click("RouterPageButton");
            router.Running = saved.Replace("mobile no name-servers", "no mobile name-servers");
            Click("RefreshRouter");
            while (!Find<Button>("RefreshRouter").IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Equal(2, router.RunningReads);
            Assert.Equal(2, router.SavedReads);
            Assert.False(notice.IsVisible);
            Click("ConfigurationPageButton");
            Assert.Contains("no mobile name-servers", Find<AvaloniaEdit.TextEditor>("ConfigurationText").Text);
            Click("RouterPageButton");
            router.Running = saved.Replace("    mobile", "\tmobile");
            Click("RefreshRouter");
            while (!Find<Button>("RefreshRouter").IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Contains("различается отступ", notice.Text);
            Assert.Empty(router.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Theory]
    [InlineData("stable", nameof(SnapshotConflict.InitialDifference))]
    [InlineData("running", nameof(SnapshotConflict.UnsavedChanges))]
    [InlineData("saved", nameof(SnapshotConflict.SavedChanged))]
    public async Task A_real_difference_at_login_or_since_login_always_blocks_writes(string state, string reason)
    {
        var router = new TestRouter(baseline: Baseline, initialRunning: Baseline + "\nhostname first");
        using var client = new RouterClient(Address, router);
        var draft = await client.ReadLiveDraftAsync(router.Saved, default);
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));
        if (state == "running") router.Running += "\nhostname second";
        if (state == "saved") router.Saved += "\nhostname second";
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(reason, error.Conflict?.ToString());
        Assert.Empty(router.Commands);
    }

    [AvaloniaFact]
    public async Task Plan_and_router_recheck_both_snapshots_without_saving_or_losing_the_plan()
    {
        const string saved = "! heading\ninterface UsbQmi0\n    mobile apn private-value\nexit\n" + Baseline;
        const string changed = "mobile apn another-private-value";
        var router = new TestRouter(baseline: saved);
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var window = new MainWindow(path, address => new RouterClient(address, router)) { Width = 990, Height = 680 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Assert.False(Find<Button>("RouterCheckPlan").IsVisible);
            Find<ComboBox>("TargetExit").SelectedItem = "Wireguard3";
            Find<TextBox>("NewNetwork").Text = "203.0.113.42/32";
            Click("StageAddition");
            var list = Find<ListBox>("PlanList");
            var summary = Find<TextBlock>("PlanSummary");
            var apply = Find<Button>("ApplyPlanButton");
            var check = Find<Button>("CheckPlanButton");
            Assert.Single(list.Items);
            Assert.True(check.IsVisible);

            async Task CheckAsync(string button)
            {
                var previous = (router.SavedReads, router.RunningReads);
                Click(button);
                while (!apply.IsEnabled) await Task.Delay(10, timeout.Token);
                Assert.Equal((previous.SavedReads + 1, previous.RunningReads + 1), (router.SavedReads, router.RunningReads));
                Assert.Single(list.Items);
                Assert.Empty(router.Commands);
                Assert.DoesNotContain("private-value", summary.Text);
            }

            router.Running = saved.Replace("mobile apn private-value", changed);
            await CheckAsync("ApplyPlanButton");
            Assert.Contains("строка 3", summary.Text);
            Assert.Contains("interface UsbQmi › mobile apn", summary.Text);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "snapshot-comparison-ru");
            Click("RouterPageButton");
            Assert.False(Find<Button>("RefreshRouter").IsVisible);
            Assert.True(Find<Button>("RouterCheckPlan").IsVisible);
            router.Running = saved;
            await CheckAsync("RouterCheckPlan");
            Assert.True(list.IsEffectivelyVisible);
            Assert.Contains("Обе конфигурации совпадают", summary.Text);
            Assert.DoesNotContain("mobile apn", summary.Text);

            // Успешная проверка не заменяет сверку непосредственно перед записью.
            router.Running += "\nuser private-value";
            await CheckAsync("ApplyPlanButton");
            Assert.Contains("user", summary.Text);
            await CheckAsync("CheckPlanButton");
            router.Saved = router.Running;
            Click("CheckPlanButton");
            while (!apply.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Contains("Сохранённая конфигурация изменилась", summary.Text);
            Assert.DoesNotContain("private-value", summary.Text);
            Assert.Empty(router.Commands);
            window.UpdateLayout();
            list.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is PlanRow).Press();
            Assert.Empty(list.Items);
            Assert.DoesNotContain("конфигурация изменилась", summary.Text);
            Assert.False(check.IsVisible);
            Assert.True(Find<Button>("RefreshRouter").IsVisible);
            Assert.True(Find<Button>("RefreshRouter").IsEnabled);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Theory]
    [InlineData("interface Wireguard2\n    wireguard private-key secret", "interface Wireguard2\n    wireguard private-key hidden",
        "interface Wireguard › wireguard private-key")]
    [InlineData("user secret", "user hidden", "user")]
    [InlineData("secret extra", "hidden extra", "…")]
    [InlineData("ip route 192.0.2.0/24 Wireguard2 !secret", "ip route 192.0.2.0/24 Wireguard2 !hidden", "ip route")]
    public async Task Conflict_details_contain_only_known_command_names(string saved, string running, string label)
    {
        var router = new TestRouter(baseline: Baseline + "\n" + saved, initialRunning: Baseline + "\n" + running);
        using var client = new RouterClient(Address, router);
        var plan = new RouteDraft(Address, router.Saved);
        Assert.True(plan.StageAddition("203.0.113.42", "Wireguard3"));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.CheckPlanSnapshotAsync(plan, default));
        Assert.Equal(SnapshotConflict.UnsavedChanges, error.Conflict);
        Assert.Equal(label, error.Difference?.Before?.Command);
        Assert.Equal(label, error.Difference?.After?.Command);
        var details = $"{error} {error.Difference}";
        Assert.DoesNotContain("secret", details);
        Assert.DoesNotContain("hidden", details);
        Assert.DoesNotContain("192.0.2.0", details);
        Assert.Empty(router.Commands);
    }

    [Fact]
    public async Task Snapshot_position_accounts_for_comment_lines_routes_aliases_and_a_single_insertion()
    {
        const string saved = "interface UsbQmi0\n    mobile no name-servers\nexit\n" + Baseline;
        var running = "! header\n" + saved.Replace("mobile no name-servers", "no mobile name-servers") + "\nuser secret\nhostname same";
        var router = new TestRouter(baseline: saved + "\nhostname same", initialRunning: running);
        using var client = new RouterClient(Address, router);
        var plan = new RouteDraft(Address, router.Saved);
        Assert.True(plan.StageAddition("203.0.113.42", "Wireguard3"));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.CheckPlanSnapshotAsync(plan, default));
        Assert.Equal(new SnapshotDifference(null, new(11, "user")), error.Difference);
        Assert.Empty(router.Commands);
    }

    private sealed class TestRouter(string? failure = null, string baseline = Baseline, string? initialRunning = null) : HttpMessageHandler
    {
        public readonly List<string> Commands = [];
        public string Saved { get; set; } = failure == "saved-drift" ? baseline + "\nhostname changed" : baseline;
        private string running = initialRunning ?? (failure == "before" ? baseline + "\nhostname changed" : baseline);
        public string Running { get => running; set => running = value; }
        public int SavedReads { get; private set; }
        public int RunningReads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/auth")
                return new HttpResponseMessage(HttpStatusCode.OK);
            if (request.RequestUri.AbsolutePath == "/ci/startup-config.txt")
            {
                SavedReads++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Saved) };
            }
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
                case Other + " !Telegram (256/65536)":
                case Other + " !Example": running += "\n" + command; break;
                case Remove: running = running.Replace(Source + "\n", ""); break;
                case Add when failure == "second-command": status = "error"; break;
                case Add when failure == "ignored-add": break;
                case Add when failure == "concurrent-running": running += "\nhostname changed"; status = "error"; break;
                case Add when failure == "concurrent-startup": Saved += "\nhostname changed"; status = "error"; break;
                case RemoveAdded:
                    running = running.Replace("\n" + Add, "");
                    if (failure == "drift-during-rollback") running += "\nhostname changed";
                    break;
                case Restore: running = running.Replace(Other, Source + "\n" + Other); break;
                case SecondHalf when failure == "missing-prefix": break;
                case SecondHalf when failure == "second-prefix": status = "error"; break;
                case Add:
                case FirstHalf:
                case SplitSource:
                case SecondHalf:
                case NewRoute: running += "\n" + command; break;
                case RemoveFirstHalf: running = running.Replace("\n" + FirstHalf, ""); break;
                case RemoveSecondHalf: running = running.Replace("\n" + SecondHalf, ""); break;
                case RemoveWhole: running = running.Replace("\n" + SplitSource, ""); break;
                case "system configuration save": Saved = running; break;
                default: Assert.Fail("Unexpected device command."); break;
            }
            if (failure == "lost-whole-removal" && command == RemoveWhole ||
                failure == "lost-first-addition" && command == FirstHalf ||
                failure == "lost-remove" && command == Remove ||
                failure is "lost-add" or "drift-during-rollback" && command == Add ||
                failure == "lost-rollback" && command is Add or RemoveAdded)
                throw new HttpRequestException();
            if (failure == "unexpected-result") running += "\nhostname changed";
            if (failure == "invalid-save-reply" && command == "system configuration save") status = "error";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { parse = new { status = new[] { new { status } } } })
            };
        }
    }
}
