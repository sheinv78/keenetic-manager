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

    private static string Configuration(int count, int skip = -1)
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
                    {(i == 0 && count > 1 ? "up" : "down")}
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
    [InlineData("interface Bridge0\n    include Office-VPN", "VpnDeleteReferences")]
    public void Dependencies_outside_the_tunnel_block_removal_even_when_the_transfer_list_is_empty(string reference, string issue)
    {
        var config = Configuration(3).Replace("interface Wireguard1\n", "interface Wireguard1\n    rename Office-VPN\n");
        var draft = new RouteDraft(Address, config + "\n" + reference);
        Assert.Equal((issue, 1), draft.StageTunnelRemoval("Wireguard1"));
        Assert.Null(draft.Removal);
        Assert.Equal(0, draft.PlanCount);
    }

    [Fact]
    public void Active_ambiguous_unknown_and_malformed_interfaces_cannot_be_removed()
    {
        string original = Configuration(3);
        var draft = new RouteDraft(Address, original);
        Assert.Equal(("VpnDeleteRoutes", 1), draft.StageTunnelRemoval("Wireguard0"));
        var active = new RouteDraft(Address, Configuration(1).Replace("    down", "    up"));
        Assert.Equal("VpnDeleteActive", active.StageTunnelRemoval("Wireguard0").Issue);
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

    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Each_card_deletes_its_own_tunnel_regardless_of_wizard_choices(int count)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var router = new Device(count);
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
            Assert.Equal("Удалить туннель", Find<Button>("ApplyPlanButton").Content);
            if (count == 4) DocumentationTests.CaptureWindow(window, "vpn-delete-ru");
            var keep = plan.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, row.UndoLabel));
            keep.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(Find<ScrollViewer>("VpnPage").IsVisible);
            Assert.Empty(router.Commands);
            cards[selected].Delete.Press();
            Assert.Empty(router.Commands);
            Click("ApplyPlanButton");
            while (!Find<ScrollViewer>("VpnPage").IsVisible) await Task.Delay(10, timeout.Token);
            Assert.Equal([$"no interface Wireguard{selected}", Save], router.Commands);
            Assert.Equal(Configuration(count, selected), router.Saved);
            Assert.Equal(count - 1, window.TunnelCards().Length);
            Assert.DoesNotContain(window.TunnelCards(), card => card.Tunnel.Name == $"Wireguard{selected}");
            Assert.False(Find<StackPanel>("VpnTransfer").IsVisible);
            Assert.Equal(count > 1, Find<Grid>("VpnCards").IsVisible);
            Assert.Contains("удалён", Find<TextBlock>("VpnManagementStatus").Text);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    private sealed class Device(int count, string failure = "") : HttpMessageHandler
    {
        internal List<string> Commands { get; } = [];
        internal string Saved { get; private set; } = Configuration(count);
        private string running = Configuration(count);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/auth") return new(HttpStatusCode.OK);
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
            }
            else
            {
                int selected = count == 1 ? 0 : 1;
                Assert.Equal($"no interface Wireguard{selected}", command);
                if (failure is not ("rejected" or "ignored"))
                    running = Configuration(count, failure == "wrong-tunnel" ? 2 : selected);
                if (failure == "extra-change") running += "\nhostname extra";
                if (failure == "changed-startup") Saved += "\nhostname extra";
            }
            var status = failure == "rejected" ? "error" : "message";
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { parse = new { status = new[] { new { status } } } }) };
        }
    }
}
