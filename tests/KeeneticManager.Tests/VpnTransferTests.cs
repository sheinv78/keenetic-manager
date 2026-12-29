using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
        ip route default Wireguard0
        """;

    private const string WithManual = Config + "\n" + ManualOld;
    private static readonly TunnelStatus Connected = new(true, true);

    [Fact]
    public void Transfer_moves_all_service_and_manual_routes_and_preserves_owners()
    {
        var plan = new RouteDraft(Address, WithManual);
        Assert.Equal(2, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", Connected).Count);
        Assert.Contains(plan.Changes, c => c.AddCommand == ManualNew);
        Assert.Contains(plan.Changes, c => c.AddCommand == "ip route 203.0.113.0/24 Wireguard1 auto !KM:Google+Work");
        Assert.DoesNotContain(plan.Changes, c => c.Route.Network == "0.0.0.0/0");
        Assert.True(plan.IsLocalAddress(IPAddress.Parse("10.0.0.1")));
    }

    [Theory]
    [InlineData("home-connect (частично) + Microsoft + xbox")]
    [InlineData(@"home-connect (\xd1\x87\xd0\xb0\xd1\x81\xd1\x82\xd0\xb8\xd1\x87\xd0\xbd\xd0\xbe) + Microsoft + xbox")]
    [InlineData("Example (partial)")]
    [InlineData("Example (128/256)")]
    public void Transfer_preserves_partial_match_comments_in_both_directions(string comment)
    {
        var original = $"ip route 20.33.0.0/16 Wireguard0 auto reject !{comment}";
        var moved = $"ip route 20.33.0.0/16 Wireguard1 auto reject !{comment}";
        var config = WithBackup.Replace(AddOld, original);
        var plan = new RouteDraft(Address, config);
        Assert.Equal(1, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", Connected).Count);
        Assert.Equal(moved, Assert.Single(plan.Changes).AddCommand);
        Assert.Equal([original, "no ip route 20.33.0.0/16 Wireguard1"],
            RouterClient.PreviewInterruptedRoutes(config, config.Replace(original, moved), RouterClient.RouteStepHashes(plan).ToArray())!);
    }

    [Theory]
    [InlineData("metric 10 !Example (partial)", "VpnRouteOptions")]
    [InlineData("auto !Example; other", "VpnRouteComment")]
    [InlineData("auto !Example\tother", "VpnRouteComment")]
    [InlineData(@"auto !Example \x0a", "VpnRouteComment")]
    [InlineData(@"auto !Example \xd0", "VpnRouteComment")]
    [InlineData(@"auto !\x4b\x4d:Demo", "VpnRouteComment")]
    public void Transfer_identifies_the_blocking_field_without_staging_other_routes(string parameters, string issue)
    {
        var plan = new RouteDraft(Address, WithBackup + $"\nip route 20.33.0.0/16 Wireguard0 {parameters}");
        var result = plan.StageTunnelTransfer("Wireguard0", "Wireguard1", Connected);
        Assert.Equal(issue, result.Issue);
        Assert.Equal("20.33.0.0/16", result.Network);
        Assert.Empty(plan.Changes);
        Assert.False(plan.IsTunnelTransfer);
    }

    [Theory]
    [InlineData("198.51.100.1/32", "VpnEndpointConflict")]
    [InlineData("192.0.2.0/24", "VpnProtected")]
    [InlineData("10.1.0.0/24", "VpnCoverage")]
    [InlineData("203.0.113.0/24", "VpnRouteAmbiguous")]
    public void Blocked_transfer_preserves_other_draft_edits(string network, string issue)
    {
        var plan = new RouteDraft(Address, Config + $"\nip route {network} Wireguard0");
        Assert.True(plan.StageAddition("10.2.2.2", "Wireguard0"));
        Assert.Equal(issue, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", default, IPAddress.Parse("10.0.0.2")).Issue);
        Assert.Equal("10.2.2.2/32", Assert.Single(plan.Changes).Route.Network);
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Transfer_allows_both_selectors_and_keeps_the_two_tunnels_distinct(int count)
    {
        var settings = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        File.WriteAllText(settings + ".language", "ru");
        var config = count switch
        {
            0 => "ip route default ISP",
            1 => "interface Wireguard1\n    description UnitedKingdomLondonS3\n!\nip route 203.0.113.0/24 Wireguard1",
            2 => WithManual,
            _ => Config + string.Concat(Enumerable.Range(2, count - 2).Select(i => $"\ninterface Wireguard{i}"))
        };
        var device = new ProbeRouter("success", config);
        var window = new MainWindow(settings, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Show();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Click("VpnPageButton");
            Assert.False(Find<StackPanel>("VpnTransfer").IsVisible);
            Assert.False(Find<StackPanel>("VpnImport").IsVisible);
            Click("RouterPageButton");
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            var from = Find<ComboBox>("VpnFrom");
            var to = Find<ComboBox>("VpnTo");
            var swap = Find<Button>("VpnSwap");
            var cards = window.TunnelCards();
            Assert.Equal(count, cards.Length);
            Assert.Null(window.FindControl<ComboBox>("VpnManaged"));
            Assert.Equal(count == 0, Find<StackPanel>("VpnImport").IsVisible);
            Assert.Equal(count > 0, Find<Button>("VpnAddTunnel").IsVisible);
            Assert.False(Find<StackPanel>("VpnTransfer").IsVisible);
            Assert.True(Find<StackPanel>("VpnOverview").IsVisible);
            if (count > 0)
            {
                Find<Button>("VpnAddTunnel").Press();
                Assert.True(Find<StackPanel>("VpnImport").IsVisible);
                Assert.True(Find<Button>("ImportWireGuard").IsEnabled);
                Find<Button>("VpnAddTunnel").Press();
                Assert.False(Find<StackPanel>("VpnImport").IsVisible);
            }
            if (count == 1)
            {
                Assert.Equal("UnitedKingdomLondonS3", cards[0].TunnelTitle.Text);
                Assert.False(Find<Button>("VpnStartTransfer").IsVisible);
            }
            if (count >= 2)
            {
                Assert.True(Find<Button>("VpnStartTransfer").IsEnabled);
                Find<Button>("VpnStartTransfer").Press();
                Assert.True(Find<StackPanel>("VpnTransfer").IsVisible);
                Assert.False(Find<StackPanel>("VpnOverview").IsVisible);
                Assert.Same(cards[0].Tunnel, from.SelectedItem);
                Assert.Equal(count, to.ItemCount);
                Assert.Equal(from.Items.Cast<WireGuardTunnel>(), to.Items.Cast<WireGuardTunnel>());
                Assert.Equal(count == 2, swap.IsEnabled);
            }
            if (count < 2)
            {
                Assert.Null(from.SelectedItem);
                Assert.Null(to.SelectedItem);
                Assert.False(Find<Button>("VpnStage").IsEnabled);
                Assert.False(Find<TextBox>("VpnHost").IsVisible);
                Assert.False(Find<TextBlock>("VpnStatus").IsVisible);
            }
            else if (count == 2)
            {
                Assert.Equal("Wireguard0", Assert.IsType<WireGuardTunnel>(from.SelectedItem).Name);
                Assert.Equal("Wireguard1", Assert.IsType<WireGuardTunnel>(to.SelectedItem).Name);
                Assert.True(from.IsVisible && from.IsEnabled && to.IsVisible && to.IsEnabled);
                Assert.False(Find<TextBox>("VpnHost").IsVisible);
                Assert.Null(window.FindControl<CheckBox>("VpnManual"));
                Assert.Null(window.FindControl<ItemsControl>("VpnServices"));
                var counts = Find<TextBlock>("VpnCounts");
                Assert.Contains("К переносу — 2", counts.Text);
                to.SelectedIndex = 0;
                Assert.Equal(1, from.SelectedIndex);
                Assert.Equal("Wireguard0", Assert.IsType<WireGuardTunnel>(to.SelectedItem).Name);
                Assert.False(Find<Button>("VpnStage").IsVisible);
                Assert.True(swap.IsEnabled);
                Click("VpnSwap");
                Assert.Equal(0, from.SelectedIndex);
                Assert.Equal(1, to.SelectedIndex);
                Assert.Contains("К переносу — 2", counts.Text);
                Assert.True(Find<Button>("VpnStage").IsEnabled);
                from.SelectedIndex = 1;
                Assert.Equal(0, to.SelectedIndex);
            }
            else
            {
                Assert.True(from.IsVisible && to.IsVisible);
                Assert.Equal(0, from.SelectedIndex);
                Assert.Null(to.SelectedItem);
                Assert.False(swap.IsEnabled);
                Assert.False(Find<TextBox>("VpnHost").IsVisible);
                to.SelectedIndex = count - 1;
                Assert.Equal(count - 1, to.SelectedIndex);
                Assert.True(swap.IsEnabled);
                Assert.False(Find<TextBox>("VpnHost").IsVisible);
                to.SelectedIndex = 1;
                Assert.Equal(0, from.SelectedIndex);
                Assert.Contains("Wireguard1", Find<TextBlock>("VpnHostLabel").Text);
                from.SelectedIndex = 1;
                Assert.Equal(0, to.SelectedIndex);
                Click("VpnSwap");
                Assert.Equal(0, from.SelectedIndex);
                Assert.Equal(1, to.SelectedIndex);
                to.SelectedIndex = count - 1;
                Assert.Equal(0, from.SelectedIndex);
                Assert.True(Find<Button>("VpnStage").IsEnabled);
            }
            if (count >= 2)
            {
                Find<Button>("NavigateBack").Press();
                Assert.False(Find<StackPanel>("VpnTransfer").IsVisible);
                Assert.True(Find<StackPanel>("VpnOverview").IsVisible);
                Find<Button>("VpnStartTransfer").Press();
                Assert.Same(cards[0].Tunnel, from.SelectedItem);
                Assert.Equal(count == 2 ? 1 : -1, to.SelectedIndex);
                Click("VpnPageButton");
                Assert.True(Find<StackPanel>("VpnOverview").IsVisible);
            }
            Assert.Equal(0, device.Probes);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); File.Delete(settings); File.Delete(settings + ".language"); }
    }

    [AvaloniaTheory]
    [InlineData("success", 1)]
    [InlineData("google-outside-tunnel", 0)]
    [InlineData("lost-before-apply", 1)]
    [InlineData("other-path", 0)]
    [InlineData("equal-path", 0)]
    [InlineData("no-reply", 0)]
    public async Task Missing_tunnel_status_offers_manual_probe_only_after_request(string scenario, int count)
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
            window.FindControl<Button>("VpnStartTransfer")!.Press();
            Assert.Equal("Wireguard1", Assert.IsType<WireGuardTunnel>(window.FindControl<ComboBox>("VpnTo")!.SelectedItem).Name);
            Assert.False(window.FindControl<TextBox>("VpnHost")!.IsVisible);
            Click("VpnStage");
            while (!window.FindControl<TextBox>("VpnHost")!.IsVisible) await Task.Delay(10, timeout.Token);
            Assert.Equal(0, handler.Probes);
            Assert.Equal("8.8.8.8", window.FindControl<TextBox>("VpnHost")!.Text);
            if (scenario != "google-outside-tunnel") window.FindControl<TextBox>("VpnHost")!.Text = "10.0.0.2";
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
                var row = Assert.IsType<PlanRow>(window.FindControl<ListBox>("PlanList")!.Items[0]);
                Assert.Equal(AddNew + "\n" + RemoveOld, row.Commands);
                Click("ApplyPlanButton");
                while (window.FindControl<ListBox>("PlanList")!.ItemCount > 0 && !window.FindControl<Button>("ApplyPlanButton")!.IsEnabled)
                    await Task.Delay(10, timeout.Token);
                Assert.Equal(scenario == "success" ? 4 : 2, handler.Probes);
                if (scenario == "success")
                {
                    Assert.Equal([AddNew, RemoveOld, "system configuration save"], handler.Commands);
                    Assert.Equal("system configuration save", handler.Commands[^1]);
                    Assert.Contains("ip route 203.0.113.0/24 Wireguard1 auto !KM:Google+Work", handler.Saved);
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

    private const string AddNew = "ip route 203.0.113.0/24 Wireguard1 auto !KM:Google+Work";
    private const string AddOld = "ip route 203.0.113.0/24 Wireguard0 auto !KM:Google+Work";
    private const string RemoveNew = "no ip route 203.0.113.0/24 Wireguard1";
    private const string RemoveOld = "no ip route 203.0.113.0/24 Wireguard0";
    private const string AddProbe = "ip route 8.8.8.8/32 Wireguard1";
    private const string RemoveProbe = "no " + AddProbe;
    private const string BroadOld = "ip route 37.0.0.0/8 Wireguard0 auto !KM:Example";
    private const string BroadNew = "ip route 37.0.0.0/8 Wireguard1 auto !KM:Example";
    private const string RemoveBroadOld = "no ip route 37.0.0.0/8 Wireguard0";
    private const string RemoveBroadNew = "no ip route 37.0.0.0/8 Wireguard1";
    private static readonly string WithBackup = Config
        .Replace("    description \"Old tunnel\"", "    description London\n    up")
        .Replace("    ip address 10.0.0.1", "    description Amsterdam\n    up\n    ip address 10.0.0.1")
        .Replace("        allow-ips 10.0.0.0 255.255.255.0", "        allow-ips 0.0.0.0/0");
    private static readonly string FullTransfer = WithBackup.Replace("    description London",
        "    description London\n    wireguard peer old\n        endpoint 37.1.2.3:2345\n    !") +
        "\n" + ManualOld + "\n" + BroadOld;

    [AvaloniaTheory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Shared_transfer_button_reflows_with_add_and_requires_a_choice_for_multiple_sources(int count)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var config = """
            interface Wireguard0
                description AmsterdamWestOffice
                ip global 99
                no ip name-servers
                up
            !
            interface Wireguard1
                description LondonCentralOffice
                ip global 100
                no ip name-servers
                up
            !
            ip route 203.0.113.0/24 Wireguard1
            """;
        if (count == 4)
            config += "\ninterface Wireguard2\n    description LondonCentralOffice\n    down\n!" +
                "\ninterface Wireguard3\n    description AmsterdamWestOffice\n    up\n!" +
                "\nip route 192.0.2.100/32 Wireguard2";
        var device = new ProbeRouter("success", config);
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Layout() { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<Button>("VpnPageButton").Press();
            Layout();
            var cards = window.TunnelCards();
            Assert.Equal(count, cards.Length);
            Assert.True(cards[0].Bounds.Width > 0 && cards[1].Bounds.Left > cards[0].Bounds.Right);
            Assert.Equal(cards[0].Bounds.Top, cards[1].Bounds.Top);
            var start = Find<Button>("VpnStartTransfer");
            var add = Find<Button>("VpnAddTunnel");
            Assert.True(start.IsEffectivelyEnabled && start.IsEffectivelyVisible);
            Assert.Same(add.Parent, start.Parent);
            Assert.True(start.Bounds.Right < add.Bounds.Left);
            Assert.False(Find<Button>("NavigateBack").IsVisible);
            Assert.Equal("Маршрутов — 1", cards[1].Routes.Text);
            Assert.False(cards[0].UnboundBadge.IsVisible);
            Assert.False(cards[1].UnboundBadge.IsVisible);
            if (count == 4)
            {
                Assert.True(cards[3].UnboundBadge.IsEffectivelyVisible);
                Assert.True(cards[2].Bounds.Top > cards[0].Bounds.Bottom);
                Assert.Equal(cards[1].TunnelTitle.Text, cards[2].TunnelTitle.Text);
                Assert.NotEqual(cards[1].InterfaceId.Text, cards[2].InterfaceId.Text);
            }
            await DocumentationTests.CaptureAfterLayoutAsync(window, $"vpn-grid-{count}");
            window.Width = window.MinWidth;
            Layout();
            for (int i = 1; i < count; i++) Assert.True(cards[i].Bounds.Top > cards[i - 1].Bounds.Bottom);
            DocumentationTests.CaptureWindow(window, $"vpn-stack-{count}");
            Assert.True(start.Bounds.Right < add.Bounds.Left);
            start.Press();
            var from = Find<ComboBox>("VpnFrom");
            var to = Find<ComboBox>("VpnTo");
            if (count == 2)
            {
                Assert.Same(cards[1].Tunnel, from.SelectedItem);
                Assert.Same(cards[0].Tunnel, to.SelectedItem);
                Assert.Contains("LondonCentralOffice  →  AmsterdamWestOffice", Find<TextBlock>("VpnDirection").Text);
            }
            else
            {
                Assert.Null(from.SelectedItem);
                Assert.Null(to.SelectedItem);
                Assert.False(Find<Button>("VpnStage").IsEnabled);
                from.SelectedIndex = 2;
                to.SelectedIndex = 0;
                Assert.Contains("LondonCentralOffice (Wireguard2)", Find<TextBlock>("VpnDirection").Text);
                Assert.Contains("AmsterdamWestOffice (Wireguard0)", Find<TextBlock>("VpnDirection").Text);
            }
            Layout();
            DocumentationTests.CaptureWindow(window, $"vpn-direction-{count}");
            Find<Button>("NavigateBack").Press();
            Assert.False(Find<Button>("NavigateBack").IsVisible);
            start.Press();
            if (count == 4) Assert.Null(from.SelectedItem);
            else Assert.Same(cards[1].Tunnel, from.SelectedItem);
            Find<Button>("RoutesPageButton").Press();
            Find<Button>("VpnPageButton").Press();
            Assert.True(Find<StackPanel>("VpnOverview").IsVisible);
            Assert.False(Find<StackPanel>("VpnTransfer").IsVisible);
            Assert.Equal(2, device.StatusReads);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(false, 1)]
    [InlineData(true, 128)]
    [InlineData(false, null)]
    public async Task Back_from_plan_preserves_direction_and_batch_size_and_back_from_selection_returns_to_cards(bool keyboard, int? size)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var device = new ProbeRouter("status-up", FullTransfer + "\nip route 203.0.114.0/24 Wireguard1");
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Back()
        {
            window.UpdateLayout();
            Assert.True(Find<Button>("NavigateBack").IsEffectivelyVisible);
            if (keyboard) window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            else Find<Button>("NavigateBack").Press();
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<Button>("VpnPageButton").Press();
            Find<Button>("VpnStartTransfer").Press();
            var from = Find<ComboBox>("VpnFrom");
            var to = Find<ComboBox>("VpnTo");
            Assert.Null(from.SelectedItem);
            from.SelectedIndex = 0;
            Assert.Equal(1, to.SelectedIndex);
            Find<Expander>("VpnAdvanced").IsExpanded = true;
            var batch = Find<CheckBox>("VpnBatch");
            var sizes = Find<ComboBox>("VpnBatchSize");
            Assert.Equal(32, sizes.SelectedItem);
            if (size == 1) batch.IsChecked = false;
            else if (size == null) sizes.SelectedIndex = sizes.ItemCount - 1;
            else sizes.SelectedItem = size;
            Assert.Equal(size != 1, sizes.IsEnabled);
            Assert.False(Find<TextBlock>("VpnBatchWarning").IsVisible);
            Assert.Contains(size == 1 ? "до 1." : "до 3.", Find<TextBlock>("VpnBatchDetails").Text);
            var selected = sizes.SelectedItem;
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, timeout.Token);
            Assert.Equal(3, Find<ListBox>("PlanList").ItemCount);
            var summary = Find<TextBlock>("PlanTarget").Text;
            if (size == null) Assert.Contains("Все сразу", summary);
            else if (size == 1) Assert.DoesNotContain("Пакетов", summary);
            else Assert.Contains("до 128", summary);
            Back();
            Assert.True(Find<StackPanel>("VpnTransfer").IsEffectivelyVisible);
            Assert.Equal(size != 1, batch.IsChecked);
            Assert.Equal(selected, sizes.SelectedItem);
            Assert.Equal(0, from.SelectedIndex);
            Assert.Equal(1, to.SelectedIndex);
            Assert.Equal("London  →  Amsterdam", Find<TextBlock>("VpnDirection").Text);
            Assert.Empty(Find<ListBox>("PlanList").Items);
            Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.True(Find<Button>("VpnStage").IsEnabled);
            Find<Button>("VpnSwap").Press();
            Assert.Equal("Amsterdam  →  London", Find<TextBlock>("VpnDirection").Text);
            Back();
            Assert.True(Find<StackPanel>("VpnOverview").IsEffectivelyVisible);
            Assert.True(Find<Button>("VpnStartTransfer").IsEnabled);
            Assert.False(Find<Button>("NavigateBack").IsVisible);
            Assert.Equal(3, device.StatusReads);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Large_plan_shows_peak_rule_overlap_and_how_to_reduce_it_before_writing(string language)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var config = FullTransfer + string.Concat(Enumerable.Range(0, 1496)
            .Select(i => $"\nip route 100.64.{i / 256}.{i % 256}/32 Wireguard0 auto"));
        var device = new ProbeRouter("status-up", config);
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<Button>("VpnPageButton").Press();
            Find<Button>("VpnStartTransfer").Press();
            var sizes = Find<ComboBox>("VpnBatchSize");
            var warning = Find<TextBlock>("VpnBatchWarning");
            var details = Find<TextBlock>("VpnBatchDetails");
            Find<Expander>("VpnAdvanced").IsExpanded = true;
            Assert.Contains("32", details.Text);
            Assert.False(warning.IsVisible);
            sizes.SelectedIndex = sizes.ItemCount - 1;
            Assert.True(warning.IsVisible);
            Assert.Contains("32", warning.Text);
            Assert.Contains("1499", details.Text);
            await DocumentationTests.CaptureAfterLayoutAsync(window, $"vpn-all-{language}");
            sizes.SelectedItem = 16;
            Assert.False(warning.IsVisible);
            Assert.Contains("16", details.Text);
            Assert.Empty(device.Commands);
            Assert.Equal(1, device.StatusReads);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("status-up", "ru")]
    [InlineData("status-up", "en")]
    [InlineData("status-offline", "ru")]
    [InlineData("status-paused", "ru")]
    [InlineData("status-back", "ru")]
    public async Task Desktop_uses_router_status_and_offers_one_complete_transfer(string scenario, string language)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var device = new ProbeRouter(scenario, FullTransfer);
        var window = new MainWindow(path, address => new RouterClient(address, device)) { Height = 610 };
        Task CaptureAsync(string page) => scenario == "status-up"
            ? DocumentationTests.CaptureAfterLayoutAsync(window, $"{page}-{language}") : Task.CompletedTask;
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            await CaptureAsync("vpn-cards");
            Assert.False(window.TunnelCard("Wireguard0").UnboundBadge.IsVisible);
            var empty = window.TunnelCard("Wireguard1");
            Assert.True(empty.UnboundBadge.IsEffectivelyVisible);
            Assert.Equal(language == "ru" ? "Без привязок" : "No bindings", empty.UnboundLabel.Text);
            Assert.Contains("DNS", ToolTip.GetTip(empty.UnboundBadge)?.ToString());
            window.FindControl<Button>("VpnStartTransfer")!.Press();
            Assert.Contains(language == "ru" ? "К переносу — 3" : "Selected for transfer — 3", Find<TextBlock>("VpnCounts").Text);
            Assert.True(Find<CheckBox>("VpnBatch").IsChecked);
            Assert.True(Find<Expander>("VpnAdvanced").IsVisible);
            Assert.False(Find<Expander>("VpnAdvanced").IsExpanded);
            Assert.Equal(language == "ru" ? "Подготовить план переноса" : "Prepare transfer plan", Find<Button>("VpnStage").Content);
            Assert.False(Find<TextBox>("VpnHost").IsVisible);
            Assert.False(Find<CheckBox>("VpnTemporaryProbe").IsVisible);
            window.Height = 660;
            await CaptureAsync("vpn-transfer");
            window.Height = 760;
            Click("VpnStage");
            if (scenario is "status-paused" or "status-back")
            {
                await device.ProbeStarted.Task.WaitAsync(timeout.Token);
                if (scenario == "status-back")
                {
                    Find<Button>("NavigateBack").Press();
                    while (!Find<Button>("VpnStartTransfer").IsEnabled) await Task.Delay(10, timeout.Token);
                    Assert.True(Find<StackPanel>("VpnOverview").IsVisible);
                }
                else
                {
                    Click("VpnSwap");
                    while (Find<TextBlock>("VpnTransferStatus").IsVisible) await Task.Delay(10, timeout.Token);
                }
                Assert.Empty(Find<ListBox>("PlanList").Items);
            }
            else if (scenario == "status-offline")
            {
                while (!Find<Button>("VpnStage").IsEnabled) await Task.Delay(10, timeout.Token);
                Assert.Contains("Нет связи", Find<TextBlock>("VpnTransferStatus").Text);
                Assert.False(Find<TextBox>("VpnHost").IsVisible);
                Assert.Empty(Find<ListBox>("PlanList").Items);
            }
            else
            {
                while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, timeout.Token);
                var rows = Find<ListBox>("PlanList").Items.Cast<PlanRow>().ToArray();
                Assert.Equal(3, rows.Length);
                Assert.All(rows, row => Assert.False(row.CanUndo));
                Assert.Equal(BroadNew + "\n" + RemoveBroadOld, rows[2].Commands);
                Assert.DoesNotContain("ping", Find<TextBlock>("PlanTarget").Text);
                Assert.DoesNotContain(language == "ru" ? "Пакетов" : "Batches", Find<TextBlock>("PlanTarget").Text);
                Assert.Contains(language == "ru" ? "связь с туннелем" : "tunnel connectivity", Find<TextBlock>("PlanTarget").Text);
                Assert.True(Find<Button>("CancelTransferButton").IsVisible);
                Assert.True(Find<Button>("NavigateBack").IsEffectivelyVisible);
                Assert.Contains(language == "ru" ? "выбору направления" : "tunnel selection", Find<Button>("NavigateBack").Content?.ToString());
                await CaptureAsync("vpn-plan");
                Click("CancelTransferButton");
                Assert.True(Find<ScrollViewer>("VpnPage").IsVisible);
                Assert.True(Find<StackPanel>("VpnOverview").IsVisible);
                Assert.False(Find<StackPanel>("VpnTransfer").IsVisible);
                Assert.True(Find<Button>("VpnStartTransfer").IsEnabled);
                Assert.Empty(Find<ListBox>("PlanList").Items);
            }
            Assert.Equal(scenario == "status-up" ? 3 : 2, device.StatusReads);
            Assert.Equal(0, device.Probes);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Theory]
    [InlineData("status-up")]
    [InlineData("status-offline")]
    [InlineData("status-disconnected")]
    [InlineData("status-unknown")]
    [InlineData("status-lost")]
    [InlineData("status-missing")]
    [InlineData("status-lost-before-save")]
    public async Task Router_status_controls_all_routes_without_ping_or_temporary_rules(string scenario)
    {
        var device = new ProbeRouter(scenario, FullTransfer);
        using var client = new RouterClient(Address, device);
        var plan = new RouteDraft(Address, FullTransfer);
        Assert.Equal(3, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", Connected, batchSize: 1).Count);
        Assert.True(plan.IsTunnelTransfer);
        Assert.Null(plan.Transfer!.ProbeHost);
        Assert.Null(plan.Transfer.TemporaryRoute);
        Assert.False(plan.StageAddition("203.0.113.2", "Wireguard0"));
        var journal = RouterClient.RouteStepHashes(plan).ToArray();
        Assert.Equal(6, journal.Length);
        Assert.Equal([AddOld, RemoveNew], RouterClient.PreviewInterruptedRoutes(FullTransfer,
            FullTransfer.Replace(AddOld, AddNew), journal)!);
        var apply = client.ApplyRoutesAsync(plan, null, default);
        string[] forward = [AddNew, RemoveOld, ManualNew, RemoveManualOld, BroadNew, RemoveBroadOld];
        if (scenario == "status-up")
        {
            var saved = await apply;
            Assert.Equal([.. forward, "system configuration save"], device.Commands);
            Assert.Empty(new RouteDraft(Address, saved).TunnelRoutes("Wireguard0"));
            Assert.Contains(BroadNew, saved);
            Assert.Contains(ManualNew, saved);
            Assert.Contains(AddNew, saved);
        }
        else
        {
            var error = await Assert.ThrowsAsync<RouterException>(() => apply);
            if (scenario == "status-lost-before-save")
            {
                Assert.Equal(RouterError.TransferRestored, error.Kind);
                Assert.Equal([.. forward, BroadOld, RemoveBroadNew, ManualOld, RemoveManualNew, AddOld, RemoveNew],
                    device.Commands);
            }
            else if (scenario is "status-lost" or "status-missing")
            {
                Assert.Equal(RouterError.TransferRestored, error.Kind);
                Assert.Equal([AddNew, RemoveNew], device.Commands);
            }
            else
            {
                Assert.Equal(RouterError.TunnelUnavailable, error.Kind);
                Assert.Empty(device.Commands);
            }
            Assert.Equal(FullTransfer, device.Saved);
            Assert.True(plan.MatchesSnapshot(device.Running));
        }
        Assert.Equal(0, device.Probes);
        plan.Undo(plan.Changes.First().Route.Line);
        Assert.False(plan.IsTunnelTransfer);
        Assert.Empty(plan.Changes);
    }

    [Theory]
    [InlineData("status-up", true)]
    [InlineData("status-dependent", false)]
    public async Task Overlap_with_destination_endpoint_requires_an_independent_peer_path(string scenario, bool allowed)
    {
        var config = FullTransfer.Replace("198.51.100.1:2345", "37.2.2.2:2345");
        var plan = new RouteDraft(Address, config);
        var device = new ProbeRouter(scenario, config);
        using var client = new RouterClient(Address, device);
        var status = await client.ReadTunnelStatusAsync("Wireguard0", "Wireguard1", default);
        var result = plan.StageTunnelTransfer("Wireguard0", "Wireguard1", status);
        Assert.Equal(allowed ? null : "VpnEndpointConflict", result.Issue);
        Assert.Equal(allowed ? 3 : 0, plan.Changes.Count);
        Assert.Empty(device.Commands);
    }

    [Fact]
    public async Task Router_confirmation_supersedes_a_fallback_probe_without_changing_the_host_route()
    {
        var device = new ProbeRouter("status-up", WithBackup);
        using var client = new RouterClient(Address, device);
        await client.ApplyRoutesAsync(TemporaryTransfer(), null, default);
        Assert.Equal(3, device.StatusReads);
        Assert.Equal(0, device.Probes);
        Assert.Equal([AddNew, RemoveOld, "system configuration save"], device.Commands);
    }

    [Fact]
    public async Task A_changed_path_to_the_new_server_blocks_the_whole_transfer_before_writing()
    {
        var config = FullTransfer.Replace("198.51.100.1:2345", "37.2.2.2:2345");
        var plan = new RouteDraft(Address, config);
        Assert.Equal(3, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", Connected).Count);
        var device = new ProbeRouter("status-dependent", config);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(plan, null, default));
        Assert.Equal(RouterError.TunnelUnavailable, error.Kind);
        Assert.Empty(device.Commands);
    }

    [Fact]
    public void Large_transfer_includes_each_manual_and_service_route_once_even_when_the_source_is_down()
    {
        const string comment = "home-connect (частично) + Microsoft + xbox";
        var config = FullTransfer.ReplaceLineEndings("\n").Replace("    up\n!", "    down\n!") +
            $"\nip route 20.33.0.0/16 Wireguard0 auto !{comment}" +
            string.Concat(Enumerable.Range(0, 1495)
                .Select(i => $"\nip route 100.64.{i / 256}.{i % 256}/32 Wireguard0" + (i < 209 ? " !KM:Work" : "")));
        var draft = new RouteDraft(Address, config);
        Assert.False(draft.Tunnels[0].Enabled);
        Assert.Equal(1499, draft.StageTunnelTransfer("Wireguard0", "Wireguard1", Connected).Count);
        Assert.Equal(211, draft.Changes.Count(c => RouteDraft.Owners(c.Route).Length > 0));
        Assert.Equal(1499, draft.Changes.Select(c => c.Route.Network).Distinct().Count());
        Assert.Contains(draft.Changes, c => c.AddCommand == $"ip route 20.33.0.0/16 Wireguard1 auto !{comment}");
        Assert.All(draft.Changes, c => Assert.Equal("Wireguard1", c.Target));
        Assert.Contains(draft.Changes, c => c.AddCommand == BroadNew);
    }

    [AvaloniaTheory]
    [InlineData("status-down", "Отключён", false)]
    [InlineData("status-offline", "Нет связи", true)]
    [InlineData("status-disconnected", "Нет связи", true)]
    [InlineData("status-up", "Подключён", true)]
    public async Task Cards_and_transfer_use_current_status_without_changing_saved_switches(string scenario, string label, bool canToggle)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var device = new ProbeRouter(scenario, WithBackup);
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<Button>("VpnPageButton").Press();
            var card = window.TunnelCard("Wireguard1");
            while (card.State.Text != label) await Task.Delay(10, timeout.Token);
            Assert.True(card.Tunnel.Enabled);
            Assert.Equal(canToggle, card.Toggle.IsVisible);
            Assert.Equal(!canToggle, card.StateMismatch.IsVisible);
            Assert.Equal(canToggle, card.UnboundBadge.IsVisible);
            if (scenario == "status-up")
            {
                Find<ComboBox>("ThemePicker").SelectedIndex = 2;
                window.Width = window.MinWidth;
                await DocumentationTests.CaptureAfterLayoutAsync(window, "vpn-cards-dark-ru");
                Assert.True(card.UnboundBadge.IsEffectivelyVisible);
            }
            Find<Button>("VpnStartTransfer").Press();
            Assert.Equal(label, Find<TextBlock>("VpnToState").Text);
            Assert.Equal(canToggle, Find<Button>("VpnStage").IsVisible);
            Assert.Equal(1, device.StatusReads);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transfer_shows_coloured_states_and_previews_the_temporary_route_only_on_request(bool enabled)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var config = enabled ? WithBackup : WithBackup.Replace("Amsterdam\n    up", "Amsterdam\n    down");
        var device = new ProbeRouter("success", config) { Temporary = true };
        var window = new MainWindow(path, address => new RouterClient(address, device)) { Height = 900 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            var card = window.TunnelCard("Wireguard1");
            window.FindControl<Button>("VpnStartTransfer")!.Press();
            var source = Find<TextBlock>("VpnFromState");
            var target = Find<TextBlock>("VpnToState");
            Assert.Equal("Включён по снимку", source.Text);
            Assert.Equal(enabled ? "Включён по снимку" : "Отключён по снимку", target.Text);
            Assert.Equal(target.Text, card.State.Text);
            Assert.Equal(enabled, source.Foreground!.ToString() == target.Foreground!.ToString());
            Assert.Equal(target.Foreground.ToString(), card.State.Foreground!.ToString());
            Assert.Contains("К переносу — 1", Find<TextBlock>("VpnCounts").Text);
            var temporary = Find<CheckBox>("VpnTemporaryProbe");
            Assert.False(temporary.IsVisible);
            Assert.False(temporary.IsChecked);
            if (enabled)
            {
                Click("VpnStage");
                while (!Find<Button>("VpnStage").IsEnabled) await Task.Delay(10, timeout.Token);
                Assert.True(temporary.IsVisible);
                Assert.Contains("не сообщил статус", Find<TextBlock>("VpnTransferStatus").Text);
                Click("VpnStage");
                while (!Find<Button>("VpnStage").IsEnabled) await Task.Delay(10, timeout.Token);
                Assert.Contains("временный маршрут", Find<TextBlock>("VpnTransferStatus").Text);
                Assert.False(Find<Grid>("PlanPage").IsVisible);
                temporary.IsChecked = true;
            }
            else
            {
                Assert.False(Find<Button>("VpnStage").IsVisible);
                Assert.Contains("включите", Find<TextBlock>("VpnTransferStatus").Text);
            }
            void Capture(string name)
            {
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                DocumentationTests.CaptureWindow(window, name);
            }
            Capture(enabled ? "temporary-enabled" : "temporary-disabled");
            if (enabled)
            {
                Click("VpnStage");
                Assert.True(Find<Grid>("PlanPage").IsVisible);
                var summary = Find<TextBlock>("PlanTarget").Text;
                Assert.Contains(AddProbe, summary);
                Assert.Contains(RemoveProbe, summary);
                Assert.Equal(1, Find<ListBox>("PlanList").ItemCount);
                Capture("temporary-plan");
            }
            Assert.Equal(0, device.Probes);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    private static RouteDraft TemporaryTransfer()
    {
        var plan = new RouteDraft(Address, WithBackup);
        var result = plan.StageTunnelTransfer("Wireguard0", "Wireguard1", default, IPAddress.Parse("8.8.8.8"),
            temporaryProbe: true);
        Assert.Null(result.Issue);
        Assert.Equal(1, result.Count);
        return plan;
    }

    [Theory]
    [InlineData("10.0.0.2", "")]
    [InlineData("8.8.8.8", "\nip route 8.8.8.8/32 Wireguard0")]
    [InlineData("8.8.8.8", "\ninterface Home\n    ip address 8.8.8.1 255.255.255.0")]
    [InlineData("8.8.8.8", "\ninterface Wireguard2\n    wireguard peer other\n        endpoint 8.8.8.8:443")]
    public void Temporary_probe_rejects_occupied_private_or_local_addresses(string host, string extra)
    {
        var plan = new RouteDraft(Address, WithBackup + extra);
        Assert.Equal("VpnProbeUnsafe", plan.StageTunnelTransfer("Wireguard0", "Wireguard1", default,
            IPAddress.Parse(host), temporaryProbe: true).Issue);
        Assert.Empty(plan.Changes);
        Assert.Null(plan.Transfer);
    }

    [Fact]
    public void Temporary_probe_recovery_removes_only_verified_rules_in_reverse_order()
    {
        var plan = TemporaryTransfer();
        var journal = RouterClient.RouteStepHashes(plan).ToArray();
        string[]? Restore(string running) => RouterClient.PreviewInterruptedRoutes(WithBackup, running, journal);
        var moved = WithBackup.Replace(AddOld, AddNew);
        Assert.Equal([RemoveProbe], Restore(WithBackup + "\n" + AddProbe)!);
        Assert.Equal([RemoveProbe, RemoveNew], Restore(WithBackup + "\n" + AddNew + "\n" + AddProbe)!);
        Assert.Equal([AddOld, RemoveNew], Restore(moved)!);
        Assert.Equal([RemoveProbe, AddOld, RemoveNew], Restore(moved + "\n" + AddProbe)!);
        Assert.Null(Restore(WithBackup + "\nip route 8.8.8.8/32 Wireguard0"));
        Assert.Null(Restore(moved + "\n" + AddProbe + "\nip route 192.0.2.51/32 Wireguard1"));
        plan.Undo(plan.Changes.Single().Route.Line);
        Assert.Null(plan.Transfer);
        Assert.Empty(RouterClient.RouteStepHashes(plan));
    }

    [Theory]
    [InlineData("success", 3)]
    [InlineData("existing-host", 0)]
    [InlineData("wrong-host", 0)]
    [InlineData("lost-probe-add", 0)]
    [InlineData("lost-probe-remove", 1)]
    [InlineData("no-reply", 1)]
    [InlineData("lost-before-removal", 2)]
    [InlineData("lost-after-switch", 3)]
    [InlineData("cancel-probe", 1)]
    public async Task Temporary_probe_checks_exact_paths_cleans_up_and_never_saves_the_probe_route(string scenario, int probes)
    {
        var device = new ProbeRouter(scenario, WithBackup) { Temporary = true, PauseProbe = scenario == "cancel-probe" };
        using var client = new RouterClient(Address, device);
        var folder = Directory.CreateTempSubdirectory();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var file = Path.Combine(folder.FullName, "pending.db");
            var apply = ApplyJournal.ApplyAsync(file, client, TemporaryTransfer(), _ => { }, stop.Token);
            if (device.PauseProbe)
            {
                await device.ProbeStarted.Task.WaitAsync(stop.Token);
                stop.Cancel();
            }
            if (scenario == "success")
            {
                var saved = await apply;
                Assert.Equal([AddProbe, RemoveProbe, AddNew, AddProbe, RemoveProbe, RemoveOld, AddProbe, RemoveProbe, "system configuration save"], device.Commands);
                Assert.DoesNotContain(AddProbe, saved);
                Assert.Contains(AddNew, saved);
            }
            else
            {
                var error = await Assert.ThrowsAsync<RouterException>(() => apply);
                Assert.Equal(scenario == "existing-host" ? RouterError.TunnelUnavailable : RouterError.TransferRestored, error.Kind);
                Assert.Equal(WithBackup, device.Saved);
                Assert.True(new RouterClient.ConfigurationState(WithBackup).Matches(device.Running));
                Assert.DoesNotContain("system configuration save", device.Commands);
                if (scenario == "existing-host") Assert.Empty(device.Commands);
                else if (scenario == "lost-before-removal")
                    Assert.Equal([AddProbe, RemoveProbe, AddNew, AddProbe, RemoveProbe, RemoveNew], device.Commands);
                else if (scenario != "lost-after-switch") Assert.Equal([AddProbe, RemoveProbe], device.Commands);
            }
            Assert.Equal(probes, device.Probes);
            using var journal = new ApplyJournal(file);
            Assert.Null(await journal.InspectAsync(client, device.Saved, default));
        }
        finally { folder.Delete(true); }
    }

    private static RouteDraft Transfer()
    {
        var draft = new RouteDraft(Address, Config);
        Assert.Equal(1, draft.StageTunnelTransfer("Wireguard0", "Wireguard1", default, IPAddress.Parse("10.0.0.2")).Count);
        return draft;
    }

    [Fact]
    public void Transfer_cannot_be_mixed_with_other_edits_or_lose_its_probe()
    {
        var draft = Transfer();
        Assert.False(draft.StageAddition("192.0.2.7", "Wireguard1"));
        Assert.False(draft.Stage([draft.Changes.Single().Route], null));
        Assert.NotNull(draft.StageServiceRemoval("Work", "Wireguard0").Conflict);
        draft.Undo(draft.Changes.Single().Route.Line);
        Assert.True(draft.StageAddition("192.0.2.7", "Wireguard1"));
        Assert.Equal("VpnSeparate", draft.StageTunnelTransfer("Wireguard0", "Wireguard1", default,
            IPAddress.Parse("10.0.0.2")).Issue);
    }

    [Theory]
    [InlineData("lost-after-switch")]
    [InlineData("inactive")]
    [InlineData("lost-response")]
    public async Task Failure_after_switch_restores_original_rules_before_removing_the_new_path(string scenario)
    {
        var device = new ProbeRouter(scenario);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(Transfer(), null, default));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal([AddNew, RemoveOld, AddOld, RemoveNew], device.Commands);
        Assert.Equal(Config, device.Saved);
        Assert.Contains(AddOld, device.Running);
        Assert.DoesNotContain(AddNew, device.Running);
    }

    [Theory]
    [InlineData("refused", RouterError.TransferRestored)]
    [InlineData("concurrent", RouterError.StateMismatch)]
    public async Task Unconfirmed_parallel_route_never_removes_the_original(string scenario, RouterError expected)
    {
        var device = new ProbeRouter(scenario);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(Transfer(), null, default));
        Assert.Equal(expected, error.Kind);
        Assert.Equal(AddNew, Assert.Single(device.Commands));
        Assert.Equal(Config, device.Saved);
        Assert.Contains(AddOld, device.Running);
    }

    [Fact]
    public async Task Timeout_after_removal_uses_a_fresh_deadline_to_verify_and_restore()
    {
        var device = new ProbeRouter("timeout");
        using var client = new RouterClient(Address, device, TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(Transfer(), null, default));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal([AddNew, RemoveOld, AddOld, RemoveNew], device.Commands);
        Assert.Equal(Config, device.Saved);
    }

    private const string ManualOld = "ip route 203.0.113.77/32 Wireguard0";
    private const string ManualNew = "ip route 203.0.113.77/32 Wireguard1";
    private const string RemoveManualOld = "no " + ManualOld;
    private const string RemoveManualNew = "no " + ManualNew;

    [Fact]
    public async Task A_lost_rollback_response_is_verified_without_repeating_the_command()
    {
        var device = new ProbeRouter("lost-rollback", WithManual);
        using var client = new RouterClient(Address, device);
        var plan = new RouteDraft(Address, WithManual);
        Assert.Equal(2, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", default, IPAddress.Parse("10.0.0.2"), batchSize: 1).Count);
        var progress = new List<TransferProgress>();
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            client.ApplyRoutesAsync(plan, null, default, null, progress.Add));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal([AddNew, RemoveOld, ManualNew, RemoveManualOld, ManualOld, RemoveManualNew, AddOld, RemoveNew],
            device.Commands);
        Assert.Equal(new TransferProgress(1, 2), progress[0]);
        Assert.Equal(new TransferProgress(2, 2), progress[1]);
        Assert.Equal(Enumerable.Range(0, 5).Select(i => new TransferProgress(i, 4, RouterError.TunnelUnavailable)), progress.Skip(2));
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.Equal(WithManual, device.Saved);
    }

    [Fact]
    public async Task Late_probe_failure_rolls_back_manual_and_shared_routes_in_reverse_order()
    {
        var device = new ProbeRouter("lost-after-switch", WithManual);
        using var client = new RouterClient(Address, device);
        var plan = new RouteDraft(Address, WithManual);
        Assert.Equal(2, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", default, IPAddress.Parse("10.0.0.2"), batchSize: 1).Count);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(plan, null, default));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal([AddNew, RemoveOld, ManualNew, RemoveManualOld, ManualOld, RemoveManualNew, AddOld, RemoveNew],
            device.Commands);
        Assert.Equal(WithManual, device.Saved);
    }

    private static readonly string BidirectionalConfig = Config.Replace("    description \"Old tunnel\"", """
                description Amsterdam
                ip address 10.1.0.1 255.255.255.0
                wireguard peer primary
                    endpoint 198.51.100.2:2345
                    allow-ips 10.1.0.0/24
                    allow-ips 203.0.113.0/24
                !
            """).Replace("interface Wireguard1", "interface Wireguard1\n    description London");

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selecting_the_other_destination_checks_and_plans_only_the_current_direction(bool swapDuringProbe)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var config = BidirectionalConfig.Replace(AddOld, AddNew) + "\n" + ManualOld + "\nip route 203.0.113.99/32 Wireguard1";
        var device = new ProbeRouter("failover", config) { PauseProbe = swapDuringProbe };
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            Find<Button>("VpnStartTransfer").Press();
            var from = Find<ComboBox>("VpnFrom");
            var to = Find<ComboBox>("VpnTo");
            Assert.Null(from.SelectedItem);
            Assert.Null(to.SelectedItem);
            to.SelectedIndex = 0;
            Assert.Equal(1, from.SelectedIndex);
            Assert.Equal("London  →  Amsterdam", Find<TextBlock>("VpnDirection").Text);
            Click("VpnSwap");
            Assert.Equal(1, to.SelectedIndex);
            Assert.Equal("Amsterdam  →  London", Find<TextBlock>("VpnDirection").Text);
            to.SelectedIndex = 0;
            Assert.Equal(1, from.SelectedIndex);
            Click("VpnStage");
            while (!Find<TextBox>("VpnHost").IsVisible) await Task.Delay(10, timeout.Token);
            Assert.Contains("Amsterdam", Find<TextBlock>("VpnHostLabel").Text);
            Find<TextBox>("VpnHost").Text = "10.1.0.2";
            Assert.True(Find<Button>("VpnStage").IsEnabled);
            if (swapDuringProbe) window.Width = window.MinWidth;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var page = Find<ScrollViewer>("VpnPage");
            page.ScrollToEnd();
            window.UpdateLayout();
            Assert.True(from.Bounds.Width > 0 && to.Bounds.Width > 0);
            Assert.True(from.Bounds.Right <= Find<Button>("VpnSwap").Bounds.Left);
            if (swapDuringProbe)
            {
                Assert.True(from.Bounds.Bottom < to.Bounds.Top);
                Assert.Equal(from.Bounds.Width, to.Bounds.Width);
            }
            else Assert.True(Find<Button>("VpnSwap").Bounds.Right <= to.Bounds.Left);
            DocumentationTests.CaptureWindow(window, swapDuringProbe ? "vpn-direction-narrow-ru" : "vpn-direction-ru");
            Click("VpnStage");
            if (swapDuringProbe)
            {
                await device.ProbeStarted.Task.WaitAsync(timeout.Token);
                Click("VpnSwap");
                while (Find<TextBlock>("VpnTransferStatus").IsVisible) await Task.Delay(10, timeout.Token);
                Assert.Equal(1, to.SelectedIndex);
                Assert.True(Find<ScrollViewer>("VpnPage").IsVisible);
                Assert.Empty(Find<ListBox>("PlanList").Items);
            }
            else
            {
                while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, timeout.Token);
                var rows = Find<ListBox>("PlanList").Items.Cast<PlanRow>().ToArray();
                Assert.Equal(2, rows.Length);
                Assert.Equal(AddOld + "\n" + RemoveNew, rows[0].Commands);
                Assert.Contains("203.0.113.99/32 Wireguard0", rows[1].Commands);
            }
            Assert.Equal(1, device.Probes);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task Routes_can_move_off_an_inactive_tunnel_and_back_only_after_it_recovers()
    {
        var original = BidirectionalConfig;
        var device = new ProbeRouter("failover", original) { PrimaryDown = true };
        using var client = new RouterClient(Address, device);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(folder.FullName, "operations.db");
            var plan = new RouteDraft(Address, original);
            Assert.Equal(1, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", default, IPAddress.Parse("10.0.0.2")).Count);
            var moved = await ApplyJournal.ApplyAsync(path, client, plan, _ => { }, default);
            Assert.Contains(AddNew, moved);
            Assert.DoesNotContain(AddOld, moved);
            var back = new RouteDraft(Address, moved);
            Assert.Equal(1, back.StageTunnelTransfer("Wireguard1", "Wireguard0", default, IPAddress.Parse("10.1.0.2")).Count);
            var error = await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(path, client, back, _ => { }, default));
            Assert.Equal(RouterError.TunnelUnavailable, error.Kind);
            Assert.Equal([AddNew, RemoveOld, "system configuration save"], device.Commands);
            device.PrimaryDown = false;
            var restored = await ApplyJournal.ApplyAsync(path, client, back, _ => { }, default);
            Assert.True(new RouterClient.ConfigurationState(original).Matches(restored));
            Assert.Equal([AddNew, RemoveOld, "system configuration save", AddOld, RemoveNew, "system configuration save"], device.Commands);
            Assert.Equal(6, device.Probes);
            using var journal = new ApplyJournal(path);
            Assert.Null(await journal.InspectAsync(client, restored, default));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restart_during_transfer_restores_the_original_rule_before_removing_the_backup(bool removed)
    {
        var device = new ProbeRouter("success");
        using var client = new RouterClient(Address, device);
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(folder.FullName, "operations.db");
            using (var writing = new ApplyJournal(path)) writing.Begin(Transfer());
            device.InterruptTransfer(removed);
            using var restarted = new ApplyJournal(path);
            var preview = await restarted.InspectAsync(client, Config, default);
            Assert.Equal(removed ? new[] { AddOld, RemoveNew } : [RemoveNew], preview!.Commands);
            Assert.Empty(device.Commands);
            var result = await restarted.InspectAsync(client, Config, default, preview);
            Assert.Equal("JournalOriginal", result!.Message);
            Assert.Equal(preview.Commands, device.Commands);
            Assert.True(new RouterClient.ConfigurationState(Config).Matches(device.Running));
            Assert.Equal(Config, device.Saved);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Missing_save_response_does_not_trigger_rollback_or_repeat_the_save()
    {
        var device = new ProbeRouter("save-lost");
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(Transfer(), null, default));
        Assert.NotEqual(RouterError.TransferRestored, error.Kind);
        Assert.Equal([AddNew, RemoveOld, "system configuration save"], device.Commands);
        Assert.Contains(AddNew, device.Saved);
        Assert.Equal(device.Saved, device.Running);
    }

    private sealed class ProbeRouter(string scenario, string config = Config) : HttpMessageHandler
    {
        public bool Temporary { get; init; }
        public bool PauseProbe { get; init; }
        public TaskCompletionSource ProbeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Probes { get; private set; }
        public int StatusReads { get; private set; }
        public List<string> Commands { get; } = [];
        public string Saved { get; private set; } = config;
        private string running = config;
        public string Running => running;
        public bool PrimaryDown { get; set; }
        private string probeHost = "10.0.0.2";

        public void InterruptTransfer(bool removed) =>
            running = (removed ? Config.Replace(AddOld, "") : Config) + "\n" + AddNew;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": return new(HttpStatusCode.OK);
                case "/ci/startup-config.txt": return new(HttpStatusCode.OK) { Content = new StringContent(Saved) };
                case "/rci/show/running-config":
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = running.ReplaceLineEndings("\n").Split('\n') }) };
                case "/rci/show/interface":
                    Assert.Equal(HttpMethod.Get, request.Method);
                    StatusReads++;
                    if (!scenario.StartsWith("status-", StringComparison.Ordinal)) return new(HttpStatusCode.NotFound);
                    if (scenario == "status-missing" && StatusReads > 1) return new(HttpStatusCode.NotFound);
                    if (scenario is "status-paused" or "status-back")
                    {
                        if (StatusReads == 1) return new(HttpStatusCode.NotFound);
                        ProbeStarted.SetResult();
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    var online = scenario != "status-offline" && (scenario != "status-lost" || StatusReads == 1) &&
                        (scenario != "status-lost-before-save" || StatusReads < 5);
                    var via = scenario == "status-dependent" ? "Wireguard0" : "PPPoE0";
                    var connected = scenario == "status-disconnected" ? "no" : "yes";
                    object peer = scenario == "status-unknown" ? new { enabled = true } : new { enabled = true, online, via };
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new Dictionary<string, object>
                    {
                        ["Wireguard0"] = new { id = "Wireguard0", type = "Wireguard", state = "up", connected = "yes",
                            wireguard = new { status = "up", peer = new[] { new { enabled = true, online = true } } } },
                        ["Wireguard1"] = new { id = "Wireguard1", type = "Wireguard", state = scenario == "status-down" ? "down" : "up", link = "up", connected,
                            wireguard = new { status = "up", peer = new[] { peer, new { enabled = false, online = false } } } }
                    }) };
                case "/rci/":
                    using (var commandBody = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = commandBody!.RootElement.GetProperty("parse").GetString()!;
                        Commands.Add(command);
                        switch (command)
                        {
                            case AddProbe:
                                running += "\n" + AddProbe;
                                if (scenario == "lost-probe-add") throw new HttpRequestException();
                                break;
                            case RemoveProbe:
                                running = running.Replace(AddProbe, "");
                                if (scenario == "lost-probe-remove") throw new HttpRequestException();
                                break;
                            case RemoveBroadOld: running = running.Replace(BroadOld, ""); break;
                            case RemoveBroadNew: running = running.Replace(BroadNew, ""); break;
                            case BroadOld or BroadNew: running += "\n" + command; break;
                            case RemoveManualOld: running = running.Replace(ManualOld, ""); break;
                            case RemoveManualNew:
                                running = running.Replace(ManualNew, "");
                                if (scenario == "lost-rollback") throw new HttpRequestException();
                                break;
                            case ManualOld or ManualNew: running += "\n" + command; break;
                            case RemoveOld:
                                running = running.Replace(AddOld, "");
                                if (scenario == "timeout") await Task.Delay(Timeout.Infinite, token);
                                if (scenario == "lost-response") throw new HttpRequestException();
                                break;
                            case AddNew:
                                if (scenario == "refused") throw new HttpRequestException();
                                running += "\n" + command;
                                if (scenario == "concurrent") running += "\nip route 192.0.2.9/32 ISP";
                                break;
                            case AddOld: running += "\n" + command; break;
                            case RemoveNew: running = running.Replace(AddNew, ""); break;
                            case "system configuration save":
                                Saved = running;
                                if (scenario == "save-lost") throw new HttpRequestException();
                                break;
                            default: throw new InvalidOperationException("Unexpected configuration change.");
                        }
                    }
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } }) };
                case "/rci/show/ip/route":
                    var routes = new List<object> { new { destination = "0.0.0.0/0", @interface = "ISP" },
                        new { destination = "10.0.0.0/24", @interface = "Wireguard1" } };
                    if (Temporary) routes.Add(new { destination = "8.8.8.0/24", @interface = "Wireguard0" });
                    if (running.Contains(AddProbe) || scenario == "existing-host")
                        routes.Add(new { destination = "8.8.8.8/32", @interface = scenario == "wrong-host" ? "ISP" : "Wireguard1" });
                    if (!PrimaryDown && scenario == "failover")
                        routes.Add(new { destination = "10.1.0.0/24", @interface = "Wireguard0" });
                    if (running.Contains(BroadOld)) routes.Add(new { destination = "37.0.0.0/8", @interface = "Wireguard0" });
                    if (running.Contains(BroadNew)) routes.Add(new { destination = "37.0.0.0/8", @interface = "Wireguard1" });
                    if (!PrimaryDown && running.Contains(ManualOld)) routes.Add(new { destination = "203.0.113.77/32", @interface = "Wireguard0" });
                    if (running.Contains(ManualNew)) routes.Add(new { destination = "203.0.113.77/32", @interface = "Wireguard1" });
                    if (!PrimaryDown && running.Contains(AddOld)) routes.Add(new { destination = "203.0.113.0/24", @interface = "Wireguard0" });
                    if (running.Contains(AddNew) && scenario != "inactive")
                        routes.Add(new { destination = "203.0.113.0/24", @interface = "Wireguard1" });
                    if (scenario is "other-path" or "equal-path")
                        routes.Add(new { destination = scenario == "other-path" ? "10.0.0.2/32" : "10.0.0.0/24", @interface = "ISP" });
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(routes) };
                case "/rci/tools/ping":
                    if (request.Method == HttpMethod.Post)
                    {
                        using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
                        bool returning = scenario == "failover" && Saved.Contains(AddNew);
                        if (Temporary) Assert.Contains(AddProbe, running);
                        probeHost = Temporary ? "8.8.8.8" : returning ? "10.1.0.2" : "10.0.0.2";
                        Assert.Equal(returning ? "Wireguard0" : "Wireguard1", body!.RootElement.GetProperty("source-interface").GetString());
                        Assert.Equal(probeHost, body.RootElement.GetProperty("host").GetString());
                        Probes++;
                        if (PauseProbe)
                        {
                            ProbeStarted.SetResult();
                            await Task.Delay(Timeout.Infinite, token);
                        }
                        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { continued = true }) };
                    }
                    Assert.Equal(HttpMethod.Get, request.Method);
                    var reply = scenario switch
                    {
                        "no-reply" => false,
                        "lost-before-apply" or "lost-before-removal" => Probes == 1,
                        "lost-after-switch" or "lost-rollback" => running.Contains(AddOld) || running.Contains(ManualOld),
                        _ => true
                    };
                    var line = reply
                        ? $"84 bytes from {probeHost}: icmp_req=1, ttl=64" : "0 packets received";
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = new[] { line } }) };
                default: throw new InvalidOperationException("Unexpected router request.");
            }
        }
    }
}
