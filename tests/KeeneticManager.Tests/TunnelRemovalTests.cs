using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class TunnelRemovalTests
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private const string Save = "system configuration save";
    private const string Remove = "no interface Wireguard1";
    private const string Policies = "\nip policy Office\n    permit global ISP\n    no permit global Wireguard1\nexit" +
        "\nip policy Guest\n    no permit global Wireguard1\n    no permit global Wireguard10\nexit";

    private static string Configuration(int count, int skip = -1, bool enabled = false)
    {
        string[] titles = ["London", "Amsterdam", "Amsterdam", "Frankfurt"];
        var blocks = new List<string> { "interface ISP\n    ip global 100\n    up\n!" };
        for (int i = 0; i < count; i++)
        {
            if (i == skip) continue;
            blocks.Add($"""
                interface Wireguard{i}
                    description "{titles[i]}"
                    security-level public
                    ip address 10.20.{i}.1 255.255.255.255
                    ip global {i + 1}
                    ip no name-servers
                    wireguard private-key hidden-test-value
                    wireguard peer example
                        endpoint 198.51.100.{i + 1}:12345
                        allow-ips 0.0.0.0 0.0.0.0
                        connect
                    !
                    {(i == 0 && count > 1 || enabled && i == (count == 1 ? 0 : 1) ? "up" : "down")}
                !
                """.ReplaceLineEndings("\n"));
        }
        if (count > 1) blocks.Add("ip route 203.0.113.0/24 Wireguard0 auto !KM:Work");
        blocks.Add("ip route default ISP");
        return string.Join('\n', blocks);
    }

    [Theory]
    [InlineData("ip route default Wireguard1", "VpnDeleteRoutes")]
    [InlineData("ip route 192.0.2.2/32 Wireguard1 auto !KM:Service", "VpnDeleteRoutes")]
    [InlineData("ip route 192.0.2.2/32 203.0.113.4 Wireguard1", "VpnDeleteRoutes")]
    [InlineData("ipv6 route ::/0 Wireguard1", "VpnDeleteRoutes")]
    [InlineData("ip policy Office\n    permit global Wireguard1", "VpnDeleteReferences")]
    [InlineData("ip nat \"Wireguard1\"", "VpnDeleteReferences")]
    [InlineData("ip route 192.0.2.2/32 office-vpn", "VpnDeleteRoutes")]
    [InlineData("dns-proxy route object-group News Office-VPN auto", "VpnDeleteReferences")]
    [InlineData("interface Bridge0\n    include Office-VPN", "VpnDeleteReferences")]
    public void Dependencies_outside_the_tunnel_block_removal_even_when_the_transfer_list_is_empty(string reference, string issue)
    {
        var config = Configuration(3).Replace("    ip global 2\n", "    rename Office-VPN\n");
        var unbound = new RouteDraft(Address, config);
        Assert.True(TunnelRemoval.IsUnbound(unbound, unbound.Tunnels[1]));
        var draft = new RouteDraft(Address, config + "\n" + reference);
        Assert.False(TunnelRemoval.IsUnbound(draft, draft.Tunnels[1]));
        var result = draft.StageTunnelRemoval("Wireguard1");
        Assert.Equal((issue, 1), (result.Issue, result.Count));
        Assert.Equal((config + "\n" + reference).Split('\n').Length, result.First?.Line);
        Assert.Null(draft.Removal);
        Assert.Equal(0, draft.PlanCount);
    }

    [Theory]
    [InlineData("ip policy private-name\n    no permit global Wireguard1", "ip policy › no permit global")]
    [InlineData("ip policy private-name\n    permit global Wireguard1", "ip policy › permit global")]
    [InlineData("ip nat \"Wireguard1\"", "ip nat")]
    [InlineData("interface Bridge0\n    include Wireguard1", "interface Bridge › include")]
    [InlineData("private-command private-name\n    unknown Wireguard1", "… › …")]
    public void Reference_location_keeps_original_line_number_and_hides_arguments(string reference, string label)
    {
        const string block = "interface Wireguard1\n    description private-name\n    down\nexit\n";
        foreach (var prefix in new[] { "", block })
        {
            var config = prefix + "!\n\n" + reference + "\nip nat Wireguard1\n" + (prefix == "" ? block : "");
            var draft = new RouteDraft(Address, config.ReplaceLineEndings("\r\n"));
            var result = draft.StageTunnelRemoval("Wireguard1");
            Assert.Equal("VpnDeleteReferences", result.Issue);
            Assert.Equal(2, result.Count);
            Assert.Equal(new SnapshotLocation((prefix + "!\n\n" + reference).Split('\n').Length, label), result.First);
            Assert.DoesNotContain("private", result.ToString());
            Assert.Null(draft.Removal);
        }
    }

    [Fact]
    public void Empty_route_count_alone_does_not_make_an_internet_exit_or_uncertain_snapshot_unbound()
    {
        var config = Configuration(1);
        var noExit = config.Replace("    ip global 1\n", "");
        var unused = new RouteDraft(Address, noExit);
        Assert.True(TunnelRemoval.IsUnbound(unused, unused.Tunnels[0]));
        Assert.Equal(0, unused.PlanCount);
        Assert.Null(unused.Removal);
        foreach (var snapshot in new[]
        {
            new RouteDraft(Address, config),
            new RouteDraft(Address, noExit.Replace("    down", "    !")),
            RouteDraft.FromRouter(Address, config, noExit)
        })
        {
            Assert.Empty(snapshot.TunnelRoutes("Wireguard0"));
            Assert.False(TunnelRemoval.IsUnbound(snapshot, snapshot.Tunnels[0]));
        }
    }

    [Fact]
    public void Referenced_ambiguous_unknown_and_malformed_interfaces_cannot_be_removed()
    {
        string original = Configuration(3);
        var draft = new RouteDraft(Address, original);
        var result = draft.StageTunnelRemoval("Wireguard0");
        Assert.Equal(("VpnDeleteRoutes", 1), (result.Issue, result.Count));
        Assert.Equal("ip route", result.First?.Command);
        var active = new RouteDraft(Address, Configuration(3, enabled: true) + "\ndns-proxy route object-group news Wireguard1 auto");
        Assert.Equal("VpnDeleteReferences", active.StageTunnelRemoval("Wireguard1").Issue);
        Assert.Equal(0, active.PlanCount);
        foreach (var name in new[] { "ISP", "Wireguard1; reboot", "Wireguard9", "Wireguard1\nup", "wireguard1" })
            Assert.Equal("VpnDeleteUnknown", draft.StageTunnelRemoval(name).Issue);
        foreach (var config in new[] { original.Replace("    down", "    !"), original + "\ninterface Wireguard1\n    down",
            original + "\ninterface wireguard1\n    down", original.Replace("    down", "    up\n    down") })
            Assert.Equal("VpnDeleteUnknown", new RouteDraft(Address, config).StageTunnelRemoval("Wireguard1").Issue);
        Assert.Equal(0, draft.PlanCount);
        Assert.NotNull(new RouteDraft(null, original).StageTunnelRemoval("Wireguard1").Issue);
    }

    [Fact]
    public void Removing_one_tunnel_is_exclusive_and_preserves_similar_names_and_comments()
    {
        const string extra = "\ninterface Wireguard10\n    description Wireguard1\n    up\n!\nip route 192.0.2.2/32 Wireguard10 !Wireguard1";
        var draft = new RouteDraft(Address, Configuration(4) + extra);
        Assert.Null(draft.StageTunnelRemoval("Wireguard1").Issue);
        Assert.Equal(Remove, draft.Removal!.Command);
        Assert.True(draft.Removal.Expected.Matches(Configuration(4, 1) + extra));
        Assert.True(draft.HasExclusivePlan);
        Assert.False(draft.StageAddition("203.0.113.4", "ISP"));
        Assert.False(draft.StageTunnelRename("Wireguard2", "Other"));
        Assert.False(draft.StageTunnelState("Wireguard2", true));
        Assert.NotNull(draft.StageTunnelRemoval("Wireguard2").Issue);
        Assert.Equal(Remove, draft.Removal.Command);
        draft.Undo(0);
        Assert.False(draft.HasExclusivePlan);
        Assert.Equal(0, draft.PlanCount);
        Assert.True(draft.StageAddition("203.0.113.4", "ISP"));
        Assert.NotNull(draft.StageTunnelRemoval("Wireguard1").Issue);
    }

    [Theory]
    [InlineData("ip policy Office\n    permit global Wireguard1\nexit")]
    [InlineData("ip policy Office\n    no permit global Wireguard1 order 2\nexit")]
    [InlineData("ip policy Office\n    no permit global Wireguard1\n    no permit global Wireguard1\nexit")]
    [InlineData("ip policy Office\n    no permit global Wireguard1\nexit\nip policy OFFICE\n    permit global ISP\nexit")]
    [InlineData("ip policy Office\n  nested\n    no permit global Wireguard1\n!")]
    [InlineData("ip policy Office\n    exit\n    no permit global Wireguard1\n!")]
    [InlineData("ip policy Office\n    no permit global Wireguard1 !comment\n!")]
    [InlineData("ip policy Office\n        no permit global Wireguard1\nexit")]
    [InlineData("ip policy Office\n    no permit global Wireguard1")]
    [InlineData("ip policy Office\nexit\n    no permit global Wireguard1\nexit")]
    [InlineData("ip policy\n    no permit global Wireguard1\nexit")]
    [InlineData("interface Bridge0\n    no permit global Wireguard1\nexit")]
    public void Only_unambiguous_exclusions_in_complete_policies_can_be_removed_with_the_tunnel(string reference)
    {
        var draft = new RouteDraft(Address, Configuration(2) + "\n" + reference);
        Assert.Equal("VpnDeleteReferences", draft.StageTunnelRemoval("Wireguard1").Issue);
        Assert.Null(draft.Removal);
        Assert.Equal(0, draft.PlanCount);
    }

    [Theory]
    [InlineData("ip policy Private\n    permit global Wireguard1\nexit", "VpnDeleteReferences", "ip policy › permit global")]
    [InlineData("ip nat Wireguard1", "VpnDeleteReferences", "ip nat")]
    [InlineData("dns-proxy route object-group News Wireguard1", "VpnDeleteReferences", "dns-proxy")]
    [InlineData("ip route default Wireguard1", "VpnDeleteRoutes", "ip route")]
    public void Exclusions_do_not_hide_another_binding_or_shift_its_line(string binding, string issue, string label)
    {
        var config = Configuration(2) + Policies + "\n" + binding;
        var draft = new RouteDraft(Address, config.ReplaceLineEndings("\r\n"));
        var result = draft.StageTunnelRemoval("Wireguard1");
        Assert.Equal((issue, 1), (result.Issue, result.Count));
        var index = Array.FindLastIndex(config.Split('\n'), line => line.EndsWith(" Wireguard1", StringComparison.Ordinal));
        Assert.Equal(new SnapshotLocation(index + 1, label), result.First);
        Assert.Null(draft.Removal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_a_tunnel_leaves_policy_cleanup_to_the_router_and_checks_the_result(bool enabled)
    {
        var router = new Device(2, enabled: enabled, extra: Policies);
        var draft = new RouteDraft(Address, router.Saved);
        Assert.Null(draft.StageTunnelRemoval("Wireguard1").Issue);
        var expected = Configuration(2, 1) + "\nip policy Office\n    permit global ISP\nexit" +
            "\nip policy Guest\n    no permit global Wireguard10\nexit";
        Assert.Equal(2, draft.Removal!.PolicyExclusions);
        Assert.True(draft.Removal.Expected.Matches(expected));
        using var client = new RouterClient(Address, router);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(enabled ? new[] { "interface Wireguard1 down", Remove, Save } : [Remove, Save], router.Commands);
        Assert.Equal(expected, saved);
    }

    [Theory]
    [InlineData("early-cleanup", 1)]
    [InlineData("stale-exclusion", 2)]
    [InlineData("lost-other-exclusion", 2)]
    [InlineData("changed-policy-after-save", 3)]
    public async Task Only_the_selected_exclusions_may_disappear_and_only_on_interface_removal(string failure, int writes)
    {
        var router = new Device(2, failure, enabled: true, extra: Policies);
        var draft = new RouteDraft(Address, router.Saved);
        Assert.Null(draft.StageTunnelRemoval("Wireguard1").Issue);
        using var client = new RouterClient(Address, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(new[] { "interface Wireguard1 down", Remove, Save }.Take(writes), router.Commands);
    }

    [Theory]
    [InlineData("stale-running", 0)]
    [InlineData("stale-saved", 0)]
    [InlineData("rejected", 1)]
    [InlineData("ignored", 1)]
    [InlineData("wrong-tunnel", 1)]
    [InlineData("extra-change", 1)]
    [InlineData("changed-startup", 1)]
    [InlineData("bad-save", 2)]
    [InlineData("changed-after-save", 2)]
    public async Task Removal_checks_the_selected_tunnel_and_both_snapshots_before_and_after_save(string failure, int writes)
    {
        var draft = new RouteDraft(Address, Configuration(4));
        Assert.Null(draft.StageTunnelRemoval("Wireguard1").Issue);
        var router = new Device(4, failure);
        using var client = new RouterClient(Address, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(failure == "rejected" ? RouterError.CommandFailed : RouterError.StateMismatch, error.Kind);
        Assert.Equal(new[] { Remove, Save }.Take(writes), router.Commands);
    }

    [Theory]
    [InlineData("stale-running", 0)]
    [InlineData("stale-saved", 0)]
    [InlineData("reject-disable", 1)]
    [InlineData("ignore-disable", 1)]
    [InlineData("binding-added", 1)]
    [InlineData("saved-during-disable", 1)]
    [InlineData("disable-other", 1)]
    public async Task Active_tunnel_is_never_removed_until_only_its_own_shutdown_is_verified(string failure, int writes)
    {
        var router = new Device(4, failure, enabled: true);
        var draft = new RouteDraft(Address, router.Saved);
        Assert.Null(draft.StageTunnelRemoval("Wireguard1").Issue);
        Assert.Equal(1, draft.PlanCount);
        Assert.True(draft.HasExclusivePlan);
        Assert.Null(draft.TunnelState);
        using var client = new RouterClient(Address, router);
        await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(new[] { "interface Wireguard1 down" }.Take(writes), router.Commands);
    }

    [Theory]
    [InlineData("reject-remove", true)]
    [InlineData("ignored", true)]
    [InlineData("wrong-tunnel", false)]
    [InlineData("extra-change", false)]
    [InlineData("changed-startup", false)]
    public async Task Rejected_removal_only_restores_an_intact_disabled_tunnel(string failure, bool restore)
    {
        var router = new Device(4, failure, enabled: true);
        var draft = new RouteDraft(Address, router.Saved);
        Assert.Null(draft.StageTunnelRemoval("Wireguard1").Issue);
        using var client = new RouterClient(Address, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(restore ? RouterError.TunnelRemovalRestored : RouterError.StateMismatch, error.Kind);
        Assert.Equal(restore ? new[] { "interface Wireguard1 down", Remove, "interface Wireguard1 up" } :
            ["interface Wireguard1 down", Remove], router.Commands);
    }

    [AvaloniaTheory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    public async Task Each_card_deletes_its_own_tunnel_regardless_of_wizard_choices(int count, bool enabled)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var router = new Device(count, enabled: enabled);
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            var cards = window.TunnelCards();
            Assert.Equal(count, cards.Length);
            int selected = count == 1 ? 0 : 1;
            if (enabled)
            {
                while (cards[selected].State.Text != "Нет связи") await Task.Delay(10, timeout.Token);
                Assert.Empty(router.Commands);
            }
            if (count > 1)
            {
                cards[0].Delete.Press();
                Assert.Contains("Маршрутов через выбранный туннель — 1", cards[0].Notice.Text);
                Assert.False(cards[selected].Notice.IsVisible);
                Assert.Empty(router.Commands);
            }
            if (count >= 3)
            {
                Find<Button>("VpnStartTransfer").Press();
                var source = Find<ComboBox>("VpnFrom");
                var target = Find<ComboBox>("VpnTo");
                source.SelectedIndex = 0;
                Assert.Equal(count, target.ItemCount);
                Assert.Null(target.SelectedItem);
                target.SelectedIndex = target.ItemCount - 1;
                Click("VpnSwap");
                Assert.Equal(0, target.SelectedIndex);
                Assert.Equal(count - 1, source.SelectedIndex);
                Assert.NotSame(target.SelectedItem, cards[selected].Tunnel);
                Find<Button>("NavigateBack").Press();
                Assert.Equal("Amsterdam (Wireguard1)", cards[selected].Tunnel.ChoiceLabel);
                Layout();
                DocumentationTests.CaptureWindow(window, $"vpn-{count}-tunnels-ru");
            }
            cards[selected].Delete.Press();
            Layout();
            var plan = Find<ListBox>("PlanList");
            var row = Assert.Single(plan.Items.Cast<PlanRow>());
            Assert.Contains($"Wireguard{selected}", row.Description);
            Assert.Contains($"no interface Wireguard{selected}", row.Commands);
            Assert.Contains(Save, row.Commands);
            Assert.DoesNotContain("hidden-test-value", row.ToString());
            Assert.Contains($"Wireguard{selected}", Find<TextBlock>("PlanSummary").Text);
            Assert.Equal(enabled, Find<TextBlock>("PlanSummary").Text!.Contains("отключится автоматически"));
            string down = $"interface Wireguard{selected} down";
            if (enabled) Assert.StartsWith($"{down}\nno interface Wireguard{selected}", row.Commands);
            else Assert.DoesNotContain(down, row.Commands);
            Assert.Equal("Удалить туннель", Find<Button>("ApplyPlanButton").Content);
            if (count == 4) DocumentationTests.CaptureWindow(window, enabled ? "vpn-delete-enabled-ru" : "vpn-delete-ru");
            var keep = plan.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, row.UndoLabel));
            keep.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(Find<ScrollViewer>("VpnPage").IsVisible);
            Assert.Empty(router.Commands);
            cards[selected].Delete.Press();
            Assert.Empty(router.Commands);
            Click("ApplyPlanButton");
            while (!Find<ScrollViewer>("VpnPage").IsVisible) await Task.Delay(10, timeout.Token);
            string delete = $"no interface Wireguard{selected}";
            Assert.Equal(enabled ? new[] { down, delete, Save } : [delete, Save], router.Commands);
            Assert.Equal(Configuration(count, selected), router.Saved);
            Assert.Equal(count - 1, window.TunnelCards().Length);
            Assert.DoesNotContain(window.TunnelCards(), card => card.Tunnel.Name == $"Wireguard{selected}");
            Assert.False(Find<StackPanel>("VpnTransfer").IsVisible);
            Assert.Equal(count > 1, Find<Grid>("VpnCards").IsVisible);
            Assert.Contains("удалён", Find<TextBlock>("VpnManagementStatus").Text);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("no permit global", "", null)]
    [InlineData("no permit global", " order 2", "проверить запрет")]
    [InlineData("permit global", "", "разрешает выход")]
    public async Task Card_explains_the_policy_when_an_offline_tunnel_has_no_routes(string command, string suffix, string? blocker)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var padding = string.Concat(Enumerable.Repeat("\n!", 4096));
        var router = new Device(2, enabled: true, extra: $"{padding}\nip policy private-name\n    {command} Wireguard1{suffix}\n!");
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<Button>("VpnPageButton").Press();
            var cards = window.TunnelCards();
            var card = cards[1];
            var referenceLine = router.Saved.Split('\n').Length - 1;
            while (card.State.Text != "Нет связи") await Task.Delay(10, timeout.Token);
            Assert.Equal(0, card.RouteCount);
            card.Delete.Press();
            if (blocker == null)
            {
                var summary = Find<TextBlock>("PlanSummary");
                Assert.True(summary.IsEffectivelyVisible);
                Assert.Contains("политиках подключения — 1", summary.Text);
                Assert.DoesNotContain("private-name", summary.Text);
                var plan = Find<ListBox>("PlanList");
                var row = Assert.Single(plan.Items.Cast<PlanRow>());
                Assert.StartsWith($"interface Wireguard1 down\n{Remove}", row.Commands);
                Assert.DoesNotContain("permit global", row.Commands);
                Assert.Empty(router.Commands);
                await DocumentationTests.CaptureAfterLayoutAsync(window, "vpn-delete-exclusion-ru");
                Find<Button>("ApplyPlanButton").Press();
                while (!Find<ScrollViewer>("VpnPage").IsVisible) await Task.Delay(10, timeout.Token);
                Assert.Equal(["interface Wireguard1 down", Remove, Save], router.Commands);
                Assert.EndsWith("ip policy private-name\n!", router.Saved);
                Assert.Single(window.TunnelCards());
                return;
            }
            Assert.True(card.Notice.IsVisible);
            Assert.Contains(blocker, card.Notice.Text);
            Assert.Contains($"строка {referenceLine} · ip policy › {command}", card.Notice.Text);
            Assert.DoesNotContain("private-name", card.Notice.Text);
            Assert.False(cards[0].Notice.IsVisible);
            Assert.False(cards[0].ShowReference.IsVisible);
            Assert.True(card.ShowReference.IsEffectivelyVisible);
            Assert.Empty(router.Commands);
            if (command == "no permit global")
                await DocumentationTests.CaptureAfterLayoutAsync(window, "vpn-reference-ru");
            card.ShowReference.Press();
            var viewer = Find<AvaloniaEdit.TextEditor>("ConfigurationText");
            Assert.True(viewer.IsReadOnly);
            Assert.True(viewer.IsEffectivelyVisible);
            Assert.Equal($"    {command} Wireguard1{suffix}", viewer.SelectedText);
            Assert.DoesNotContain("hidden-test-value", viewer.Text);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            if (command == "no permit global")
                await DocumentationTests.CaptureAfterLayoutAsync(window, "vpn-reference-line-ru");
            Assert.Contains(referenceLine, viewer.TextArea.TextView.VisualLines.Select(line => line.FirstDocumentLine.LineNumber));
            Assert.Empty(router.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    private sealed class Device(int count, string failure = "", bool enabled = false, string extra = "") : HttpMessageHandler
    {
        internal List<string> Commands { get; } = [];
        internal string Saved { get; private set; } = Configuration(count, enabled: enabled) + extra;
        private string running = Configuration(count, enabled: enabled) + extra;

        private string WithoutExclusions(int selected) => string.Join('\n',
            extra.Split('\n').Where(line => line != $"    no permit global Wireguard{selected}"));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/auth") return new(HttpStatusCode.OK);
            int selected = count == 1 ? 0 : 1;
            if (path == "/rci/show/interface")
            {
                if (!enabled) return new(HttpStatusCode.NotFound);
                var name = $"Wireguard{selected}";
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new Dictionary<string, object>
                {
                    [name] = new { id = name, type = "Wireguard", state = "up", connected = "no" }
                }) };
            }
            if (path == "/ci/startup-config.txt")
                return new(HttpStatusCode.OK) { Content = new StringContent(failure == "stale-saved" ? Saved + "\nhostname stale" : Saved) };
            if (path == "/rci/show/running-config")
            {
                var current = failure == "stale-running" ? running + "\nhostname stale" : running;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = current.Split('\n') }) };
            }
            Assert.Equal("/rci/", path);
            using var data = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
            var command = data!.RootElement.GetProperty("parse").GetString()!;
            Commands.Add(command);
            if (command == Save)
            {
                Saved = failure == "bad-save" ? running + "\nhostname extra" : running;
                if (failure == "changed-after-save") running += "\nhostname extra";
                if (failure == "changed-policy-after-save") Saved = Saved.Replace("    permit global ISP\n", "");
            }
            else if (command == $"interface Wireguard{selected} down")
            {
                Assert.True(enabled);
                if (failure is not ("reject-disable" or "ignore-disable"))
                    running = Configuration(count) + (failure == "early-cleanup" ? WithoutExclusions(selected) : extra);
                if (failure == "binding-added") running += "\nip route default Wireguard1";
                if (failure == "saved-during-disable") Saved = running;
                if (failure == "disable-other") running = running.Replace("    up", "    down");
            }
            else if (command == $"interface Wireguard{selected} up")
            {
                Assert.Equal(Configuration(count) + extra, running);
                running = Configuration(count, enabled: true) + extra;
            }
            else
            {
                Assert.Equal($"no interface Wireguard{selected}", command);
                if (failure is not ("rejected" or "ignored" or "reject-remove"))
                    running = Configuration(count, failure == "wrong-tunnel" ? 2 : selected) +
                        (failure == "stale-exclusion" ? extra : WithoutExclusions(selected));
                if (failure == "lost-other-exclusion") running = running.Replace("    no permit global Wireguard10\n", "");
                if (failure == "extra-change") running += "\nhostname extra";
                if (failure == "changed-startup") Saved += "\nhostname extra";
            }
            var status = failure is "rejected" or "reject-disable" || failure == "reject-remove" && command == Remove
                ? "error" : "message";
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { parse = new { status = new[] { new { status } } } }) };
        }
    }
}
