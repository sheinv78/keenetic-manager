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
            2 => Config,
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
            var managed = Find<ComboBox>("VpnManaged").SelectedItem;
            Assert.Equal(count < 2 ? 0 : count, to.ItemCount);
            Assert.Equal(from.Items.Cast<WireGuardTunnel>(), to.Items.Cast<WireGuardTunnel>());
            Assert.Equal(count == 2, swap.IsEnabled);
            Assert.True(Find<StackPanel>("VpnImport").IsVisible);
            Assert.True(Find<Button>("ImportWireGuard").IsEnabled);
            Assert.Equal(count >= 2, Find<StackPanel>("VpnTransfer").IsVisible);
            Assert.Equal(count == 1, Find<TextBlock>("VpnSingle").IsVisible);
            if (count == 1) Assert.Equal("UnitedKingdomLondonS3", Find<TextBlock>("VpnSingle").Text);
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
                Assert.True(Find<TextBox>("VpnHost").IsVisible);
                Assert.Contains("Wireguard1", Find<TextBlock>("VpnHostLabel").Text);
                var manual = Find<CheckBox>("VpnManual");
                var counts = Find<TextBlock>("VpnCounts");
                Assert.Contains("К переносу — 1", counts.Text);
                manual.IsChecked = true;
                Assert.Contains("К переносу — 2", counts.Text);
                to.SelectedIndex = 0;
                Assert.Equal(1, from.SelectedIndex);
                Assert.Equal("Wireguard0", Assert.IsType<WireGuardTunnel>(to.SelectedItem).Name);
                Assert.False(manual.IsChecked);
                Assert.False(manual.IsVisible);
                Assert.False(Find<Button>("VpnStage").IsVisible);
                Assert.False(Find<ItemsControl>("VpnServices").IsVisible);
                Assert.True(swap.IsEnabled);
                Click("VpnSwap");
                Assert.Equal(0, from.SelectedIndex);
                Assert.Equal(1, to.SelectedIndex);
                Assert.Contains("К переносу — 1", counts.Text);
                Assert.True(Find<Button>("VpnStage").IsEnabled);
                Assert.True(Find<ItemsControl>("VpnServices").IsVisible);
                from.SelectedIndex = 1;
                Assert.Equal(0, to.SelectedIndex);
            }
            else
            {
                Assert.True(from.IsVisible && to.IsVisible);
                Assert.Null(from.SelectedItem);
                Assert.Null(to.SelectedItem);
                to.SelectedIndex = count - 1;
                Assert.Null(from.SelectedItem);
                Assert.False(swap.IsEnabled);
                Assert.False(Find<TextBox>("VpnHost").IsVisible);
                from.SelectedIndex = 0;
                Assert.Equal(count - 1, to.SelectedIndex);
                Assert.True(swap.IsEnabled);
                Assert.True(Find<TextBox>("VpnHost").IsVisible);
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
            Assert.Same(managed, Find<ComboBox>("VpnManaged").SelectedItem);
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
            Assert.Equal("Wireguard1", Assert.IsType<WireGuardTunnel>(window.FindControl<ComboBox>("VpnTo")!.SelectedItem).Name);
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
                Assert.Equal(scenario == "success" ? 3 : 2, handler.Probes);
                if (scenario == "success")
                {
                    Assert.Equal([AddNew, RemoveOld, "system configuration save"], handler.Commands);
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

    private const string AddNew = "ip route 203.0.113.0/24 Wireguard1 auto !KM:Google+Work";
    private const string AddOld = "ip route 203.0.113.0/24 Wireguard0 auto !KM:Google+Work";
    private const string RemoveNew = "no ip route 203.0.113.0/24 Wireguard1";
    private const string RemoveOld = "no ip route 203.0.113.0/24 Wireguard0";
    private const string AddProbe = "ip route 8.8.8.8/32 Wireguard1";
    private const string RemoveProbe = "no " + AddProbe;
    private const string Protected = "ip route 198.0.0.0/8 Wireguard0 auto !KM:Example";
    private static readonly string WithBackup = Config
        .Replace("    description \"Old tunnel\"", "    description London\n    up")
        .Replace("    ip address 10.0.0.1", "    description Amsterdam\n    up\n    ip address 10.0.0.1")
        .Replace("        allow-ips 10.0.0.0 255.255.255.0", "        allow-ips 0.0.0.0/0") +
        "\nip route 8.8.8.0/24 Wireguard0\n" + Protected;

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
            Find<ComboBox>("VpnManaged").SelectedIndex = 1;
            var source = Find<TextBlock>("VpnFromState");
            var target = Find<TextBlock>("VpnToState");
            Assert.Equal("Включён", source.Text);
            Assert.Equal(enabled ? "Включён" : "Отключён", target.Text);
            Assert.Equal(target.Text, Find<TextBlock>("VpnState").Text);
            Assert.Equal(enabled, source.Foreground!.ToString() == target.Foreground!.ToString());
            Assert.Equal(target.Foreground.ToString(), Find<TextBlock>("VpnState").Foreground!.ToString());
            Assert.Contains("198.0.0.0/8", Find<TextBlock>("VpnRetained").Text);
            Assert.Contains("К переносу — 1", Find<TextBlock>("VpnCounts").Text);
            var temporary = Find<CheckBox>("VpnTemporaryProbe");
            Assert.Equal(enabled, temporary.IsVisible);
            Assert.False(temporary.IsChecked);
            if (enabled)
            {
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
                Assert.Contains("198.0.0.0/8", summary);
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
        var result = plan.StageTunnelTransfer("Wireguard0", "Wireguard1", false, IPAddress.Parse("8.8.8.8"),
            temporaryProbe: true, retainProtected: true);
        Assert.Null(result.Issue);
        Assert.Equal(1, result.Count);
        Assert.Equal("198.0.0.0/8", Assert.Single(plan.RetainedTunnelNetworks));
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
        Assert.Equal("VpnProbeUnsafe", plan.StageTunnelTransfer("Wireguard0", "Wireguard1", false,
            IPAddress.Parse(host), temporaryProbe: true, retainProtected: true).Issue);
        Assert.Empty(plan.Changes);
        Assert.Null(plan.TemporaryProbeRoute);
    }

    [Fact]
    public void Temporary_probe_recovery_removes_only_verified_rules_in_reverse_order()
    {
        var plan = TemporaryTransfer();
        var journal = RouterClient.RouteStepHashes(plan).ToArray();
        string[]? Restore(string running) => RouterClient.PreviewInterruptedRoutes(WithBackup, running, journal);
        var moved = WithBackup.Replace(AddOld, AddNew);
        Assert.Equal([RemoveProbe], Restore(WithBackup + "\n" + AddProbe)!);
        Assert.Equal([AddOld, RemoveNew], Restore(moved)!);
        Assert.Equal([RemoveProbe, AddOld, RemoveNew], Restore(moved + "\n" + AddProbe)!);
        Assert.Null(Restore(WithBackup + "\nip route 8.8.8.8/32 Wireguard0"));
        Assert.Null(Restore(moved + "\n" + AddProbe + "\nip route 192.0.2.51/32 Wireguard1"));
        plan.Undo(plan.Changes.Single().Route.Line);
        Assert.Null(plan.TemporaryProbeRoute);
        Assert.Empty(plan.RetainedTunnelNetworks);
        Assert.Empty(RouterClient.RouteStepHashes(plan));
    }

    [Theory]
    [InlineData("success", 2)]
    [InlineData("existing-host", 0)]
    [InlineData("wrong-host", 0)]
    [InlineData("lost-probe-add", 0)]
    [InlineData("lost-probe-remove", 1)]
    [InlineData("no-reply", 1)]
    [InlineData("lost-after-switch", 2)]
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
                Assert.Equal([AddProbe, RemoveProbe, AddNew, RemoveOld, AddProbe, RemoveProbe, "system configuration save"], device.Commands);
                Assert.DoesNotContain(AddProbe, saved);
                Assert.Contains(Protected, saved);
                Assert.Contains("ip route 8.8.8.0/24 Wireguard0", saved);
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
        Assert.Equal(1, draft.StageTunnelTransfer("Wireguard0", "Wireguard1", false, IPAddress.Parse("10.0.0.2")).Count);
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
        Assert.Equal("VpnSeparate", draft.StageTunnelTransfer("Wireguard0", "Wireguard1", false,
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
    public async Task Late_probe_failure_rolls_back_manual_and_shared_routes_in_reverse_order()
    {
        var device = new ProbeRouter("lost-after-switch");
        using var client = new RouterClient(Address, device);
        var plan = new RouteDraft(Address, Config);
        Assert.Equal(2, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", true, IPAddress.Parse("10.0.0.2")).Count);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(plan, null, default));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal([AddNew, RemoveOld, ManualNew, RemoveManualOld, ManualOld, RemoveManualNew, AddOld, RemoveNew],
            device.Commands);
        Assert.Equal(Config, device.Saved);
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
        var config = BidirectionalConfig.Replace(AddOld, AddNew) + "\nip route 203.0.113.99/32 Wireguard1";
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
            var from = Find<ComboBox>("VpnFrom");
            var to = Find<ComboBox>("VpnTo");
            Assert.Equal(1, to.SelectedIndex);
            to.SelectedIndex = 0;
            Assert.Equal(1, from.SelectedIndex);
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
            Assert.True(Find<Button>("VpnSwap").Bounds.Right <= to.Bounds.Left);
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
                var row = Assert.Single(Find<ListBox>("PlanList").Items.Cast<PlanRow>());
                Assert.Equal(AddOld + "\n" + RemoveNew, row.Commands);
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
            Assert.Equal(1, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", false, IPAddress.Parse("10.0.0.2")).Count);
            var moved = await ApplyJournal.ApplyAsync(path, client, plan, _ => { }, default);
            Assert.Contains(AddNew, moved);
            Assert.Contains(ManualOld, moved);
            Assert.DoesNotContain(AddOld, moved);
            var back = new RouteDraft(Address, moved);
            Assert.Equal(1, back.StageTunnelTransfer("Wireguard1", "Wireguard0", false, IPAddress.Parse("10.1.0.2")).Count);
            var error = await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(path, client, back, _ => { }, default));
            Assert.Equal(RouterError.TunnelUnavailable, error.Kind);
            Assert.Equal([AddNew, RemoveOld, "system configuration save"], device.Commands);
            device.PrimaryDown = false;
            var restored = await ApplyJournal.ApplyAsync(path, client, back, _ => { }, default);
            Assert.True(new RouterClient.ConfigurationState(original).Matches(restored));
            Assert.Equal([AddNew, RemoveOld, "system configuration save", AddOld, RemoveNew, "system configuration save"], device.Commands);
            Assert.Equal(4, device.Probes);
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
                            case RemoveManualOld: running = running.Replace(ManualOld, ""); break;
                            case RemoveManualNew: running = running.Replace(ManualNew, ""); break;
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
                    var line = scenario != "no-reply" && (scenario is not ("lost-before-apply" or "lost-after-switch") || Probes == 1)
                        ? $"84 bytes from {probeHost}: icmp_req=1, ttl=64" : "0 packets received";
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = new[] { line } }) };
                default: throw new InvalidOperationException("Unexpected router request.");
            }
        }
    }
}
