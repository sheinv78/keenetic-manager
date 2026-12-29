using System.Net;
using System.Net.Http.Json;
using System.Text;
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

public class WireGuardImportTests
{
    private static readonly Uri Router = new("http://192.0.2.1");
    private const string Original = "interface Wireguard0\n    down\n!\ninterface Home\n    ip address 192.0.2.1 255.255.255.0\n!\nip route default ISP";
    private static string Key(byte value) => Convert.ToBase64String(Enumerable.Repeat(value, 32).ToArray());
    private static readonly string Packet = "<b 0x" + new string('a', 2400) + ">";
    private static string Amnezia => $"""
        [Interface]
        Address = 10.77.0.9/32
        PrivateKey = {Key(1)}
        DNS = 192.0.2.53
        Jc = 4
        Jmin = 40
        Jmax = 90
        S1 = 11
        S2 = 12
        S3 = 13
        S4 = 14
        H1 = 100-199
        H2 = 200-299
        H3 = 300-399
        H4 = 4000000000-4294967295
        i1 = {Packet}

        [Peer]
        PublicKey = {Key(2)}
        AllowedIPs = 0.0.0.0/0
        Endpoint = 198.51.100.7:51820
        PersistentKeepalive = 24
        """;

    [Fact]
    public async Task Extended_profile_preserves_packet_and_header_ranges_without_disclosing_the_packet()
    {
        var draft = new RouteDraft(Router, Original);
        Assert.Null(draft.StageWireGuardFile(Amnezia, true));
        var router = new ImportRouter();
        using var client = new RouterClient(Router, router);
        var progress = new List<string>();
        string saved = await client.ApplyRoutesAsync(draft, progress.Add, default);
        string asc = "wireguard asc 4 40 90 11 12 100-199 200-299 300-399 4000000000-4294967295 13 14 " +
            $"\"{Packet}\" \"\" \"\" \"\" \"\"";
        Assert.Contains("interface Wireguard1 " + asc, router.Commands);
        Assert.Contains(asc, saved);
        Assert.Contains("ip global 1000", saved);
        Assert.DoesNotContain("0xaaaa", string.Join('\n', progress));
        Assert.DoesNotContain(Key(1), string.Join('\n', progress));
        Assert.DoesNotContain(Key(2), string.Join('\n', progress));
        Assert.DoesNotContain(router.Commands, c => c.Contains("192.0.2.53"));
        Assert.Equal("system configuration save", router.Commands.Last());
    }

    [Theory]
    [InlineData("Jc = 4", "Jc = -1")]
    [InlineData("Jc = 4", "Jc = 4\njc = 3")]
    [InlineData("Jmax = 90", "Jmax = 1")]
    [InlineData("S3 = 13", "")]
    [InlineData("S3 = 13", "S3 = 65536")]
    [InlineData("H1 = 100-199", "H1 = 199-100")]
    [InlineData("H1 = 100-199", "H1 = 100-200")]
    [InlineData("H1 = 100-199", "H1 = 4294967296")]
    [InlineData("H1 = 100-199", "H1 = 3; reboot")]
    [InlineData("i1 =", "i1 = <b 0x123> #")]
    [InlineData("i1 =", "i1 = <b 0xaa>\" down #")]
    [InlineData("i1 =", "i1 = <r 10><t><t> #")]
    [InlineData("i1 =", "i1 = <b 0xaa><r 2; reboot> #")]
    [InlineData("[Peer]", "[Peer]\nI2 = <r 12>")]
    public void Malformed_or_incomplete_asc_cannot_create_a_partial_plan(string original, string replacement)
    {
        var draft = new RouteDraft(Router, Original);
        var error = Assert.Throws<WireGuardFileException>(() => draft.StageWireGuardFile(Amnezia.Replace(original, replacement), true));
        Assert.DoesNotContain(Key(1), error.ToString());
        Assert.Null(draft.Import);
        Assert.Equal(0, draft.PlanCount);
    }

    [Theory]
    [InlineData("5.00.C.8.0-0")]
    [InlineData("5.01.A.2.0-0")]
    [InlineData("unknown")]
    public async Task Unsupported_firmware_stops_before_creating_the_interface(string release)
    {
        var draft = new RouteDraft(Router, Original);
        draft.StageWireGuardFile(Amnezia, false);
        var router = new ImportRouter(release: release);
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.WireGuardAscUnsupported, error.Kind);
        Assert.Empty(router.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Router_default_peer_connection_survives_verification_after_allow_ips(bool enable)
    {
        var draft = new RouteDraft(Router, Original);
        Assert.Null(draft.StageWireGuardFile(Amnezia, enable));
        var router = new ImportRouter(peerConnection: "connect");
        using var client = new RouterClient(Router, router);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Contains("        connect\n", saved);
        Assert.Equal("system configuration save", router.Commands.Last());
        Assert.Equal(enable, router.Commands.Contains("interface Wireguard1 up"));
    }

    [Theory]
    [InlineData("no connect")]
    [InlineData("connect via ISP")]
    [InlineData("connect\n    !\n    connect")]
    [InlineData("connect\n        connect")]
    [InlineData("connect\n        allow-ips 203.0.113.0/24")]
    public async Task A_different_or_ambiguous_peer_connection_stops_before_enable_and_save(string connection)
    {
        var draft = new RouteDraft(Router, Original);
        Assert.Null(draft.StageWireGuardFile(Amnezia, true));
        var router = new ImportRouter(peerConnection: connection);
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(connection.Contains("allow-ips") ? "AllowedIPs" : "connect", error.WireGuardSetting);
        Assert.Contains("allow-ips", router.Commands.Last());
        Assert.DoesNotContain("system configuration save", router.Commands);
    }

    [Theory]
    [InlineData("wireguard asc ", "AmneziaWG (ASC)")]
    [InlineData("ip global ", "ip global")]
    [InlineData("missing-peer-field", "Endpoint")]
    public async Task Missing_tunnel_settings_prevent_save(string missing, string setting)
    {
        var draft = new RouteDraft(Router, Original);
        draft.StageWireGuardFile(Amnezia, true);
        var router = new ImportRouter(missing);
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(setting, error.WireGuardSetting);
        Assert.DoesNotContain("interface Wireguard1 up", router.Commands);
        Assert.DoesNotContain("system configuration save", router.Commands);
    }

    [Fact]
    public void Enabling_an_existing_tunnel_checks_other_networks_but_excludes_its_own_address()
    {
        var conflict = Original.Replace("    down", "    ip address 192.0.2.77 255.255.255.255\n    down");
        Assert.False(new RouteDraft(Router, conflict).StageTunnelState("Wireguard0", true));
        var safe = conflict.Replace("192.0.2.77", "10.77.0.2");
        Assert.True(new RouteDraft(Router, safe).StageTunnelState("Wireguard0", true));
        var withPeer = safe.Replace("    down", "    wireguard peer example\n        endpoint 10.77.0.2:1234\n    !\n    down");
        Assert.False(new RouteDraft(Router, withPeer).StageTunnelState("Wireguard0", true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_preserves_per_policy_exclusions_for_only_the_new_global_tunnel(bool enable)
    {
        const string baseline = Original + "\nip policy Office\n    permit global Home\nexit\nip policy Guest\n    no permit global Wireguard10\nexit";
        var draft = new RouteDraft(Router, baseline);
        Assert.Null(draft.StageWireGuardFile(Amnezia, enable));
        var router = new ImportRouter(baseline: baseline)
        {
            AfterSetup = text => text.Replace("\nexit", "\n    no permit global Wireguard1\nexit")
        };
        using var client = new RouterClient(Router, router);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(2, saved.Split('\n').Count(l => l == "    no permit global Wireguard1"));
        Assert.Contains("    no permit global Wireguard10", saved);
        Assert.DoesNotContain(router.Commands, c => c.Contains("permit") || c.Contains("ip policy"));
        Assert.Equal("system configuration save", router.Commands.Last());
        Assert.False(new RouterClient.ConfigurationState(saved).Matches(saved.Replace("    no permit global Wireguard1\n", "")));
    }

    [Theory]
    [InlineData("    permit global Wireguard1")]
    [InlineData("    no permit global Wireguard1 order 2")]
    [InlineData("    no permit global Wireguard10")]
    [InlineData("    no permit global Wireguard1\n    no permit global Wireguard1")]
    [InlineData("        no permit global Wireguard1")]
    [InlineData("exit\n    no permit global Wireguard1")]
    [InlineData("    no permit global Wireguard1\n    permit global Other")]
    [InlineData("    no permit global Wireguard1\nip route 198.51.100.0/24 Home")]
    public async Task Unexpected_policy_changes_stop_before_enable_and_save(string addition)
    {
        const string baseline = Original + "\nip policy Office\n    permit global Home\nexit";
        var draft = new RouteDraft(Router, baseline);
        Assert.Null(draft.StageWireGuardFile(Amnezia, true));
        var router = new ImportRouter(baseline: baseline)
        {
            AfterSetup = text => text.Replace("\nexit", $"\n{addition}\nexit")
        };
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.NotNull(error.Difference);
        Assert.DoesNotContain("Office", error.Difference.ToString());
        Assert.DoesNotContain("interface Wireguard1 up", router.Commands);
        Assert.DoesNotContain("system configuration save", router.Commands);
    }

    [Theory]
    [InlineData("enable")]
    [InlineData("save")]
    [InlineData("readback")]
    public async Task Import_does_not_accept_a_disappearing_exclusion_after_verification(string stage)
    {
        const string baseline = Original + "\nip policy Office\n    permit global Home\nexit";
        var draft = new RouteDraft(Router, baseline);
        Assert.Null(draft.StageWireGuardFile(Amnezia, true));
        var router = new ImportRouter(baseline: baseline);
        int afterSave = 0;
        router.AfterSetup = text =>
        {
            bool drop = stage == "enable" ? router.Commands.Contains("interface Wireguard1 up") :
                router.Commands.Contains("system configuration save") && (stage == "save" || ++afterSave == 2);
            return drop ? text : text.Replace("\nexit", "\n    no permit global Wireguard1\nexit");
        };
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal("ip policy › no permit global", error.Difference?.Before?.Command);
        Assert.Equal(stage != "enable", router.Commands.Contains("system configuration save"));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("ignored")]
    [InlineData("foreign")]
    public async Task Switching_never_saves_an_unexpected_configuration(string failure)
    {
        var draft = new RouteDraft(Router, Original);
        Assert.True(draft.StageTunnelState("Wireguard0", true));
        var router = new SwitchRouter(failure);
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(failure == "stale" ? 0 : 1, router.Writes);
    }

    private sealed class SwitchRouter(string failure) : HttpMessageHandler
    {
        public int Writes { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/ci/startup-config.txt")
                return new(HttpStatusCode.OK) { Content = new StringContent(Original) };
            if (request.RequestUri.AbsolutePath == "/rci/show/running-config")
            {
                var running = Writes == 0 || failure == "ignored" ? Original : Original.Replace("    down", "    up");
                if (failure == "stale" || Writes > 0 && failure == "foreign") running += "\nip route 203.0.113.0/24 ISP";
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = running.Split('\n') }) };
            }
            using var command = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
            Assert.Equal("interface Wireguard0 up", command!.RootElement.GetProperty("parse").GetString());
            Writes++;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } }) };
        }
    }

    [Fact]
    public void Tunnel_choices_use_titles_and_distinguish_duplicates_without_using_peer_names()
    {
        var tunnels = new RouteDraft(Router, """
            interface Wireguard0
                description "North"
                wireguard peer example
                    description "Peer"
                !
                down
            interface Wireguard1
                description North
                up
            interface Wireguard2
                rename Office
                up
            interface Wireguard3
                wireguard peer example
                    description "Peer"
                !
                down
            """).Tunnels;
        Assert.Equal(["North (Wireguard0)", "North (Wireguard1)", "Office", "Wireguard3"],
            tunnels.Select(t => t.ChoiceLabel));
    }

    [Fact]
    public void A_file_name_cannot_supply_a_path_or_an_extra_command()
    {
        var draft = new RouteDraft(Router, Original);
        Assert.Null(draft.StageWireGuardFile(Profile, false, fileName: "/private/Room\";\nup.conf"));
        Assert.Equal("Room up", draft.Import!.Description);
        Assert.Equal("interface Wireguard1 description \"Room up\"",
            draft.Import.Preview.Single(step => step.Purpose == "WgDescription").Command);
        Assert.Null(TunnelRename.FromFile("...🔥.conf"));
    }

    [Fact]
    public async Task Import_never_saves_a_tunnel_when_the_router_drops_its_name()
    {
        var draft = new RouteDraft(Router, Original);
        Assert.Null(draft.StageWireGuardFile(Profile, true, fileName: "Office.conf"));
        var router = new ImportRouter("description");
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal("description", error.WireGuardSetting);
        Assert.DoesNotContain("interface Wireguard1 up", router.Commands);
        Assert.DoesNotContain("system configuration save", router.Commands);
    }

    [Theory]
    [InlineData("  ")]
    [InlineData("x; reboot")]
    [InlineData("Title\nup")]
    [InlineData("x\" reboot")]
    [InlineData("x\\x22")]
    [InlineData("x\u2028down")]
    [InlineData("x\u202Etest")]
    public void Unsafe_tunnel_titles_never_create_commands(string title)
    {
        var draft = new RouteDraft(Router, Original);
        Assert.False(draft.StageTunnelRename("Wireguard0", title));
        Assert.Equal(0, draft.PlanCount);
    }

    [Fact]
    public void Renaming_an_existing_tunnel_is_exclusive_and_undoable()
    {
        var baseline = Original.Replace("    down", "    description \"North\"\n    down");
        var draft = new RouteDraft(Router, baseline);
        Assert.False(draft.StageTunnelRename("Wireguard0; reboot", "Office"));
        Assert.False(draft.StageTunnelRename("Wireguard0", "North"));
        Assert.True(draft.StageTunnelRename("Wireguard0", "South"));
        Assert.Equal(1, draft.PlanCount);
        Assert.False(draft.StageAddition("203.0.113.1", "Wireguard0"));
        Assert.False(draft.StageTunnelState("Wireguard0", true));
        Assert.Equal("WgSeparate", draft.StageWireGuardFile(Profile, false));
        var edit = draft.Rename!;
        Assert.True(edit.Matches(baseline.Replace("\"North\"", "South"), edit.Expected(baseline)));
        draft.Undo(0);
        Assert.Null(draft.Rename);
        Assert.Equal(0, draft.PlanCount);
        Assert.False(new RouteDraft(Router, baseline + "\ninterface Wireguard0").StageTunnelRename("Wireguard0", "South"));
        Assert.False(new RouteDraft(Router, baseline.Replace("    down", "    description Other\n    down"))
            .StageTunnelRename("Wireguard0", "South"));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("ignored")]
    [InlineData("other")]
    [InlineData("duplicate")]
    [InlineData("peer")]
    public async Task Renaming_cannot_save_an_unexpected_change(string failure)
    {
        var draft = new RouteDraft(Router, Original);
        Assert.True(draft.StageTunnelRename("Wireguard0", "Office"));
        var updated = Original.Replace("    down", "    description Office\n    down");
        var router = new ImportRouter(failure, renameResult: failure switch
        {
            "ignored" => Original,
            "other" => updated + "\nip route 203.0.113.0/24 ISP",
            "duplicate" => updated.Replace("    down", "    description Office\n    down"),
            "peer" => Original.Replace("    down", "    wireguard peer example\n        description Office\n    !\n    down"),
            _ => updated
        });
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(failure == "stale" ? 0 : 1, router.Commands.Count);
        Assert.DoesNotContain("system configuration save", router.Commands);
    }

    [AvaloniaFact]
    public async Task Naming_a_saved_tunnel_updates_its_card_and_destination_only_after_confirmation()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var baseline = Original + "\ninterface Wireguard1\n    description London\n    up\n!\nip route 203.0.113.0/24 Wireguard1";
        var router = new ImportRouter(baseline: baseline,
            renameResult: baseline.Replace("    down", "    description \"\\xd0\\xae\\xd0\\xb3 1\"\n    down"));
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Router.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            var first = window.TunnelCard("Wireguard0");
            var second = window.TunnelCard("Wireguard1");
            first.Rename.Press();
            Assert.True(first.NameEditor.IsVisible);
            first.NewName.Text = "unsafe; reboot";
            Assert.False(first.StageName.IsEnabled);
            second.Rename.Press();
            Assert.False(first.NameEditor.IsVisible);
            Assert.Equal("London", second.NewName.Text);
            second.CancelName.Press();
            first.Rename.Press();
            first.NewName.Text = "Юг 1";
            Assert.True(first.StageName.IsEnabled);
            first.StageName.Press();
            var row = Assert.Single(Find<ListBox>("PlanList").Items.Cast<PlanRow>());
            Assert.Contains("Wireguard0 → Юг 1", row.Description);
            Assert.Empty(router.Commands);
            Click("ApplyPlanButton");
            while (Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, timeout.Token);
            Assert.Equal(["interface Wireguard0 description \"Юг 1\"", "system configuration save"], router.Commands);
            Assert.Equal("Юг 1", window.TunnelCard("Wireguard0").TunnelTitle.Text);
            Assert.False(Find<StackPanel>("VpnTransfer").IsVisible);
            Find<Button>("VpnStartTransfer").Press();
            Assert.Equal("Юг 1", Assert.IsType<WireGuardTunnel>(Find<ComboBox>("VpnTo").SelectedItem).ChoiceLabel);
            Assert.Equal("Wireguard1", Assert.IsType<WireGuardTunnel>(Find<ComboBox>("VpnFrom").SelectedItem).Name);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(Find<Border>("VpnTransferCard").IsVisible);
            Assert.False(Find<StackPanel>("VpnOverview").IsVisible);
            Assert.False(Find<Button>("VpnCancelImport").IsVisible);
            DocumentationTests.CaptureWindow(window, "vpn-import-ru");
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task Basic_asc_uses_nine_values_and_extended_packets_keep_empty_slots()
    {
        var basic = Profile.Replace("MTU = 1380", "Jc=3\nJmin=20\nJmax=50\nS1=4\nS2=9\nH1=1\nH2=2\nH3=3\nH4=4");
        var draft = new RouteDraft(Router, Original);
        Assert.Null(draft.StageWireGuardFile(basic, false));
        var router = new ImportRouter(release: "4.02.C.8.0-0");
        using var client = new RouterClient(Router, router);
        await client.ApplyRoutesAsync(draft, null, default);
        Assert.Contains("interface Wireguard1 wireguard asc 3 20 50 4 9 1 2 3 4", router.Commands);
        var packets = basic.Replace("[Peer]", "i1 =\nI2 = <r 2><b 0x01aB><rd 5><t><rc 2>\n[Peer]");
        var next = new RouteDraft(Router, Original);
        Assert.Null(next.StageWireGuardFile(packets, false));
        Assert.EndsWith("0 0 \"\" \"<r 2><b 0x01aB><rd 5><t><rc 2>\" \"\" \"\" \"\"", next.Import!.Asc!.Arguments(false));
    }

    [Fact]
    public void State_changes_are_exclusive_and_ignore_peer_state()
    {
        var draft = new RouteDraft(Router, Original.Replace("    down", "    wireguard peer example\n        up\n    !\n    down"));
        Assert.False(draft.StageTunnelState("Wireguard0", false));
        Assert.False(draft.StageTunnelState("Wireguard0; reboot", true));
        Assert.True(draft.StageTunnelState("Wireguard0", true));
        Assert.True(draft.HasExclusivePlan);
        Assert.Equal(1, draft.PlanCount);
        Assert.False(draft.StageAddition("203.0.113.1", "Wireguard0"));
        Assert.Equal("WgSeparate", draft.StageWireGuardFile(Amnezia, true));
        draft.Undo(0);
        Assert.Null(draft.TunnelState);
        Assert.True(draft.StageAddition("203.0.113.1", "Wireguard0"));
        Assert.False(draft.StageTunnelState("Wireguard0", true));
        var ambiguous = new RouteDraft(Router, Original + "\ninterface Wireguard0\n    up");
        Assert.False(ambiguous.StageTunnelState("Wireguard0", true));
        Assert.False(ambiguous.StageTunnelState("Wireguard0", false));
    }
    private static string Profile => $"""
        [Interface]
        Address = 10.77.0.9/24
        PrivateKey = {Key(1)}
        DNS = 192.0.2.53
        MTU = 1380
        [Peer]
        PublicKey = {Key(2)}
        PresharedKey = {Key(3)}
        AllowedIPs = 0.0.0.0/0, 198.51.100.0/24
        Endpoint = vpn.example:51820
        PersistentKeepalive = 25
        """;

    [Fact]
    public void Repeated_dns_lines_are_combined_for_preview_only()
    {
        var draft = new RouteDraft(Router, Original);
        var text = Profile.Replace("MTU = 1380", "Dns = 192.0.2.54, 192.0.2.55 # дополнительные серверы");
        Assert.Null(draft.StageWireGuardFile(text, false));
        Assert.Equal("192.0.2.53, 192.0.2.54, 192.0.2.55", draft.Import!.Dns);
        Assert.DoesNotContain(draft.Import.Preview, step => step.Command.Contains("192.0.2."));
    }

    [Fact]
    public void Bare_ipv4_address_and_disabled_keepalive_use_the_same_commands_as_explicit_defaults()
    {
        var draft = new RouteDraft(Router, Original);
        var text = Profile.Replace("10.77.0.9/24", "10.77.0.9").Replace("PersistentKeepalive = 25", "PersistentKeepalive = off");
        Assert.Null(draft.StageWireGuardFile(text, true));
        Assert.Equal("10.77.0.9/32", draft.Import!.Address);
        Assert.Contains(draft.Import.Preview, step => step.Command.EndsWith("ip address 10.77.0.9 255.255.255.255"));
        Assert.DoesNotContain(draft.Import.Preview, step => step.Purpose == "WgKeepalive");
        var conflict = new RouteDraft(Router, Original);
        Assert.Equal("WgAddressConflict", conflict.StageWireGuardFile(text.Replace("10.77.0.9", "192.0.2.1"), true));
    }

    [Theory]
    [InlineData("DNS = 192.0.2.54, ")]
    [InlineData("DNS = 192.0.2.54; reboot")]
    [InlineData("Address = 10.77.0.10")]
    [InlineData("MTU = 0")]
    public void Invalid_interface_field_keeps_its_line_number_and_leaves_the_plan_empty(string line)
    {
        var draft = new RouteDraft(Router, Original);
        var error = Assert.Throws<WireGuardFileException>(() => draft.StageWireGuardFile(Profile.Replace("MTU = 1380", line), false));
        Assert.Equal(5, error.Line);
        Assert.Equal(line.Split(' ')[0], error.Field);
        Assert.Null(draft.Import);
    }

    [Theory]
    [InlineData("PreUp = echo test")]
    [InlineData("AllowedIPs = 192.0.2.1/32")]
    [InlineData("[Peer]")]
    [InlineData("Endpoint = host:80; reboot")]
    public void Unsupported_fields_are_rejected_without_staging_a_partial_profile(string extra)
    {
        var draft = new RouteDraft(Router, Original);
        Assert.Throws<WireGuardFileException>(() => draft.StageWireGuardFile(Profile + "\n" + extra, false));
        Assert.Equal(0, draft.PlanCount);
        Assert.Throws<WireGuardFileException>(() => draft.StageWireGuardFile(Profile.Replace("0.0.0.0/0", "::/0"), false));
    }

    [Fact]
    public void Overlapping_address_can_only_be_prepared_disabled_and_import_can_be_cancelled()
    {
        var draft = new RouteDraft(Router, Original);
        var conflicting = Profile.Replace("10.77.0.9/24", "192.0.2.99/32");
        Assert.Equal("WgAddressConflict", draft.StageWireGuardFile(conflicting, true));
        Assert.Null(draft.Import);
        Assert.Null(draft.StageWireGuardFile(conflicting, false));
        Assert.Equal("Wireguard1", draft.Import!.Name);
        Assert.False(draft.StageAddition("203.0.113.1", "Wireguard0"));
        draft.Undo(0);
        Assert.True(draft.StageAddition("203.0.113.1", "Wireguard0"));
        Assert.Equal("WgSeparate", draft.StageWireGuardFile(Profile, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmed_import_verifies_and_saves_only_the_new_interface(bool enable)
    {
        var draft = new RouteDraft(Router, Original);
        Assert.Null(draft.StageWireGuardFile(Profile, enable));
        var router = new ImportRouter();
        using var client = new RouterClient(Router, router);
        var progress = new List<string>();
        var saved = await client.ApplyRoutesAsync(draft, progress.Add, default);
        Assert.StartsWith(Original + "\n", saved);
        Assert.Equal("system configuration save", progress[^1]);
        Assert.Contains(enable ? "    up" : "    down", saved.Split("interface Wireguard1")[1]);
        Assert.Contains("interface Wireguard1 wireguard private-key " + Key(1), router.Commands);
        Assert.DoesNotContain(Key(1), string.Join('\n', progress));
        Assert.DoesNotContain(Key(3), string.Join('\n', progress));
        Assert.DoesNotContain(router.Commands, c => c.Contains("ip route") || c.Contains("name-server"));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("collision")]
    [InlineData("rejected")]
    [InlineData("missing-peer-field")]
    [InlineData("foreign-change")]
    public async Task Failed_import_stops_before_save(string failure)
    {
        var draft = new RouteDraft(Router, Original);
        draft.StageWireGuardFile(Profile, false);
        var router = new ImportRouter(failure);
        using var client = new RouterClient(Router, router);
        var progress = new List<string>();
        await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, progress.Add, default));
        Assert.DoesNotContain("system configuration save", router.Commands);
        if (failure == "stale") Assert.Empty(router.Commands);
        if (failure == "collision") Assert.Equal("interface Wireguard1", Assert.Single(router.Commands));
        if (failure == "rejected") Assert.EndsWith("private-key •••", progress[^1]);
    }

    [AvaloniaFact]
    public async Task Invalid_line_explains_the_reason_without_exposing_keys_or_staging_a_plan()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var router = new ImportRouter();
        var window = new MainWindow(path, address => new RouterClient(address, router));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            window.FindControl<TextBox>("Address")!.Text = Router.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            Click("VpnAddTunnel");
            var language = window.FindControl<ComboBox>("Language")!;
            var status = window.FindControl<TextBlock>("VpnStatus")!;
            async Task Reject(string line)
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Profile.Replace("MTU = 1380", line)));
                await window.StageWireGuardStreamAsync(stream, false);
                Assert.True(status.IsVisible);
                Assert.Contains("5", status.Text);
                Assert.DoesNotContain(Key(1), status.Text);
                Assert.DoesNotContain(Key(3), status.Text);
                Assert.True(window.FindControl<Button>("ImportWireGuard")!.IsEnabled);
                Assert.Empty(router.Commands);
            }

            language.SelectedIndex = 2;
            await Reject("PrivateKey = " + Key(3));
            Assert.Contains("повтор", status.Text);
            Assert.Contains("PrivateKey", status.Text);
            language.SelectedIndex = 1;
            Assert.Contains("PrivateKey", status.Text);
            await Reject("MTU = " + Key(3));
            Assert.Contains("MTU", status.Text);
            await Reject("PreUp = " + Key(3));
            Assert.Contains("PreUp", status.Text);
            await Reject(Key(3));
            Assert.DoesNotContain(Key(3).TrimEnd('='), status.Text);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    [AvaloniaTheory]
    [InlineData("reject-allowed", "не подтвердил команду", "allow-ips")]
    [InlineData("missing-peer-field", "при сверке", "Endpoint")]
    [InlineData("foreign-change", "за пределами туннеля", "ip route")]
    public async Task Import_error_distinguishes_command_rejection_from_configuration_mismatch(string failure, string reason, string field)
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path + ".language", "ru");
        var router = new ImportRouter(failure);
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Router.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            Click("VpnAddTunnel");
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Amnezia));
            await window.StageWireGuardStreamAsync(stream, true);
            Click("ApplyPlanButton");
            while (Find<ListBox>("PlanList").ItemCount > 0) await Task.Delay(10, timeout.Token);
            var message = Find<TextBlock>("PlanSummary").Text;
            Assert.Contains(reason, message);
            Assert.Contains(field, message);
            Assert.Contains("Wireguard1", message);
            Assert.DoesNotContain(Key(1), message);
            Assert.DoesNotContain(Key(2), message);
            Assert.DoesNotContain("0xaaaa", message);
            if (failure == "missing-peer-field") Assert.DoesNotContain("allow-ips", message);
            Assert.Contains("allow-ips", router.Commands.Last());
            Assert.False(Find<Button>("PlanReconnect").IsVisible);
            Assert.True(Find<TextBlock>("JournalNotice").IsVisible);
            Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
            Click("VpnPageButton");
            Assert.Equal(failure != "foreign-change", Find<Button>("VpnCancelImport").IsVisible);
            Assert.Equal(failure != "foreign-change", Find<Button>("ImportWireGuard").IsEnabled);
            Assert.Equal(1, router.Logins);
            Assert.DoesNotContain("system configuration save", router.Commands);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    [AvaloniaFact]
    public async Task Strict_dns_import_and_both_switches_require_approval_and_preserve_the_provider()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var router = new ImportRouter(peerConnection: "connect", baseline: Original + "\ninterface ISP\n    ip global 100\n    up\n!\n" +
            "dns-proxy\n    intercept enable\n    tls upstream 192.0.2.10 sni dns.example\n!");
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Approve()
        {
            Assert.True(Find<Grid>("PlanPage").IsVisible);
            Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
            Click("ApplyPlanButton");
            while (Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, timeout.Token);
            Assert.True(Find<ScrollViewer>("VpnPage").IsVisible);
            Assert.Equal("system configuration save", router.Commands.Last());
        }
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = "http://192.168.1.1";
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            Find<Button>("VpnAddTunnel").Press();
            Assert.True(Find<CheckBox>("InternetImported").IsChecked);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Amnezia));
            await window.StageWireGuardStreamAsync(stream, false);
            var row = Assert.Single(Find<ListBox>("PlanList").Items.Cast<PlanRow>());
            Assert.Contains("ip global 99", row.Commands);
            Assert.Contains("no ip name-servers", row.Commands);
            Assert.DoesNotContain("0xaaaa", row.Commands);
            Assert.Empty(router.Commands);
            await Approve();
            Assert.Contains("interface Wireguard1 no ip name-servers", router.Commands);
            Assert.DoesNotContain(router.Commands, c => c.Contains("192.0.2.53") || c.Contains("interface ISP"));
            foreach (var action in new[] { "up", "down" })
            {
                var card = window.TunnelCard("Wireguard1");
                var tunnel = card.Tunnel;
                Assert.Equal("Wireguard1", tunnel.Name);
                Assert.True(tunnel.InternetAccess);
                Assert.True(tunnel.IgnoresDns);
                Assert.Equal(action == "down", tunnel.Enabled);
                Assert.True(card.Toggle.IsEnabled);
                int count = router.Commands.Count;
                card.Toggle.Press();
                Assert.Equal(count, router.Commands.Count);
                await Approve();
                Assert.Equal([$"interface Wireguard1 {action}", "system configuration save"], router.Commands.Skip(count));
            }
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task File_selection_previews_without_writes_and_approval_refreshes_the_tunnel_list()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var router = new ImportRouter();
        var window = new MainWindow(path, address => new RouterClient(address, router));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            window.FindControl<TextBox>("Address")!.Text = Router.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            Click("VpnAddTunnel");
            Assert.True(window.FindControl<Button>("ImportWireGuard")!.IsEnabled);
            Assert.False(window.FindControl<StackPanel>("VpnTransfer")!.IsVisible);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes("\uFEFF# Рабочий туннель\n" + Profile));
            await window.StageWireGuardStreamAsync(stream, true, @"C:\private\Лондон 2.conf");
            Assert.True(window.FindControl<Grid>("PlanPage")!.IsVisible);
            var row = Assert.Single(window.FindControl<ListBox>("PlanList")!.Items.Cast<PlanRow>());
            Assert.Contains("Лондон 2 (Wireguard1)", row.Description);
            Assert.Contains("interface Wireguard1 description \"Лондон 2\"", row.Commands);
            Assert.DoesNotContain(@"C:\private", row.Commands);
            Assert.Contains("192.0.2.53", row.Description);
            Assert.DoesNotContain(Key(1), row.ToString());
            Assert.DoesNotContain(Key(3), row.ToString());
            Assert.Empty(router.Commands);
            Click("ApplyPlanButton");
            while (window.FindControl<Grid>("PlanPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Assert.False(window.FindControl<StackPanel>("VpnTransfer")!.IsVisible);
            Assert.Equal(2, window.TunnelCards().Length);
            Assert.Equal("Лондон 2", window.TunnelCard("Wireguard1").TunnelTitle.Text);
            Assert.False(window.FindControl<Button>("VpnStartTransfer")!.IsEnabled);
            Assert.False(window.FindControl<StackPanel>("VpnImport")!.IsVisible);
        }
        finally { window.Close(); File.Delete(path); }
    }

    private const string SavedBeforeImport = """
        interface Wireguard1
            ip global 2
            up
        !
        dns-proxy
            intercept enable
            tls upstream 192.0.2.10 sni dns.example
        !
        """;

    // Действующая конфигурация содержит отдельный отключённый туннель. В образце только тестовые значения.
    private static string Interrupted => $"""
        interface Wireguard0
            security-level public
            ip address 10.77.0.9 255.255.255.255
            ip global 1
            ip no name-servers
            wireguard asc 4 40 90 11 12 100-199 200-299 300-399 4000000000-4294967295 13 14 "{Packet}" "" "" "" ""
            wireguard peer {Key(2)}
                endpoint 198.51.100.7:51820
                keepalive-interval 24
                allow-ips 0.0.0.0 0.0.0.0
                connect
            !
            down
        !
        {SavedBeforeImport}
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Duplicate_import_matches_one_tunnel_and_one_peer_even_with_a_hidden_private_key(bool enable)
    {
        var existing = Interrupted.Replace("ip address 10.77.0.9 255.255.255.255", "ip address 10.77.0.9/32")
            .Replace(Key(2), Key(2) + " !server");
        var draft = new RouteDraft(Router, existing);
        Assert.Equal("WgDuplicateTunnel", draft.StageWireGuardFile(Amnezia, enable, fileName: "copy.conf"));
        Assert.Null(draft.Import);
        Assert.Equal(0, draft.PlanCount);
        Assert.Null(draft.StageWireGuardFile(Amnezia.Replace("10.77.0.9", "10.77.0.8"), enable));

        var differentPeer = existing.Replace("endpoint 198", $"!\n    wireguard peer {Key(4)}\n        endpoint 198");
        Assert.Null(new RouteDraft(Router, differentPeer).StageWireGuardFile(Amnezia, false));
        var differentClient = existing.Replace("security-level public", "wireguard private-key " + Key(4));
        Assert.Null(new RouteDraft(Router, differentClient).StageWireGuardFile(Amnezia, false));
    }

    [AvaloniaTheory]
    [InlineData("running")]
    [InlineData("saved")]
    [InlineData("duplicate")]
    public async Task Second_tunnel_preflight_preserves_session_and_plan_until_a_verified_retry(string mismatch)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var baseline = Interrupted.Replace(SavedBeforeImport, "ip route default ISP");
        var device = new ImportRouter(baseline: baseline);
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Router.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            Click("VpnAddTunnel");
            using var duplicate = new MemoryStream(Encoding.UTF8.GetBytes(Amnezia));
            await window.StageWireGuardStreamAsync(duplicate, false);
            var notice = Find<TextBlock>("VpnStatus");
            Assert.True(notice.IsVisible);
            Assert.Contains("уже есть", notice.Text);
            Assert.DoesNotContain(Key(2), notice.Text);
            Assert.Empty(Find<ListBox>("PlanList").Items);

            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Amnezia.Replace("10.77.0.9", "10.77.0.8")));
            await window.StageWireGuardStreamAsync(stream, false);
            if (mismatch == "saved") device.SavedOverride = baseline + "\nhostname changed";
            else if (mismatch == "duplicate")
                device.PendingConfig = baseline + "\n" + baseline.Replace("Wireguard0", "Wireguard1").Replace("10.77.0.9", "10.77.0.8");
            else device.PendingConfig = baseline.Replace("    down", "    up");
            Click("ApplyPlanButton");
            while (!Find<Button>("ApplyPlanButton").IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Contains(mismatch switch
            {
                "saved" => "Сохранённая конфигурация",
                "duplicate" => "уже появился",
                _ => "Действующая конфигурация"
            }, Find<TextBlock>("PlanSummary").Text);
            Assert.Single(Find<ListBox>("PlanList").Items);
            Assert.Contains("Подключено", Find<TextBlock>("ConnectionState").Text);
            Assert.Empty(device.Commands);
            device.SavedOverride = device.PendingConfig = null;
            Click("ApplyPlanButton");
            while (Find<ListBox>("PlanList").ItemCount > 0) await Task.Delay(10, timeout.Token);
            Assert.Equal("system configuration save", device.Commands.Last());
            Assert.True(Find<ScrollViewer>("VpnPage").IsVisible);
            Assert.False(window.TunnelCard("Wireguard1").Tunnel.Enabled);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public void Existing_wireguard_address_and_dns_notation_can_differ_without_hiding_foreign_changes()
    {
        var saved = new RouterClient.ConfigurationState(Interrupted);
        var running = Interrupted.Replace("10.77.0.9 255.255.255.255", "10.77.0.9/32")
            .Replace("ip no name-servers", "no ip name-servers").Replace("0.0.0.0 0.0.0.0", "0.0.0.0/0");
        Assert.True(saved.Matches(running));
        Assert.False(saved.Matches(running.Replace("10.77.0.9", "10.77.0.8")));
        Assert.False(saved.Matches(running.Replace("no ip name-servers", "ip name-servers")));
        Assert.False(saved.Matches(running.Replace("0.0.0.0/0", "0.0.0.0/1")));
        Assert.False(saved.Matches(running.Replace(Key(2), Key(3))));
    }

    [AvaloniaFact]
    public async Task Reopening_the_profile_after_interruption_offers_only_save_and_requires_confirmation()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        var journal = ApplyJournal.FileFor(path, Router);
        var before = new RouteDraft(Router, SavedBeforeImport);
        Assert.Null(before.StageWireGuardFile(Amnezia, true));
        using (var writing = new ApplyJournal(journal)) writing.Begin(before);
        var router = new ImportRouter(baseline: SavedBeforeImport) { PendingConfig = Interrupted };
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Router.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            Assert.False(Find<CheckBox>("EnableImported").IsVisible);
            Assert.False(window.TunnelCard("Wireguard1").Toggle.IsEnabled);
            using var wrong = new MemoryStream(Encoding.UTF8.GetBytes(Amnezia.Replace("51820", "51821")));
            await window.StageWireGuardStreamAsync(wrong, true);
            Assert.True(Find<TextBlock>("VpnStatus").IsVisible);
            Assert.False(Find<Grid>("PlanPage").IsVisible);
            using var matching = new MemoryStream(Encoding.UTF8.GetBytes(Amnezia));
            await window.StageWireGuardStreamAsync(matching, true, "Old profile.conf");
            Assert.True(Find<Grid>("PlanPage").IsVisible);
            var row = Assert.Single(Find<ListBox>("PlanList").Items.Cast<PlanRow>());
            Assert.Equal("system configuration save", row.Commands);
            Assert.Contains("Wireguard0", row.Description);
            Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.Empty(router.Commands);
            Click("ApplyPlanButton");
            while (Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, timeout.Token);
            Assert.Equal("system configuration save", Assert.Single(router.Commands));
            var tunnel = window.TunnelCard("Wireguard0").Tunnel;
            Assert.Equal("Wireguard0", tunnel.Name);
            Assert.False(tunnel.Enabled);
            Assert.True(tunnel.InternetAccess);
            Assert.True(tunnel.IgnoresDns);
            Assert.True(window.TunnelCard("Wireguard0").Toggle.IsEnabled);
            Assert.False(Find<TextBlock>("JournalNotice").IsVisible);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    private const string BeforePolicyImport =
        "interface GigabitEthernet1\n    rename Uplink\n    ip global 2\n    up\n!\nip policy Guest\n    permit global Uplink\nexit";
    private static string InterruptedPolicyImport => Interrupted.ReplaceLineEndings("\n")
        .Replace("    ip no name-servers\n", "")
        .Replace("    security-level public", "    description Office\n    security-level public")
        .Replace(SavedBeforeImport.ReplaceLineEndings("\n"), BeforePolicyImport.Replace("permit global Uplink",
            "permit global GigabitEthernet1\n    no permit global Wireguard0"));

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_recovery_with_a_policy_exclusion_previews_only_save_or_cancel(bool cancel)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var address = new Uri("https://office.example.org");
        var journal = ApplyJournal.FileFor(path, address);
        var before = new RouteDraft(address, BeforePolicyImport);
        Assert.Null(before.StageWireGuardFile(Amnezia, true, fileName: "Office.conf"));
        using (var writing = new ApplyJournal(journal)) writing.Begin(before);
        var router = new ImportRouter(baseline: BeforePolicyImport) { PendingConfig = InterruptedPolicyImport };
        var window = new MainWindow(path, origin => new RouterClient(origin, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<Button>("VpnPageButton").Press();
            Assert.True(Find<StackPanel>("VpnPendingDetails").IsVisible);
            Assert.Contains("— 1", Find<TextBlock>("VpnPendingHint").Text);
            Assert.False(Find<CheckBox>("EnableImported").IsVisible);
            if (cancel) Find<Button>("VpnCancelImport").Press();
            else
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Amnezia));
                await window.StageWireGuardStreamAsync(stream, true, "Office.conf");
            }
            Assert.True(Find<Grid>("PlanPage").IsVisible);
            var row = Assert.Single(Find<ListBox>("PlanList").Items.Cast<PlanRow>());
            Assert.Equal(cancel ? "no interface Wireguard0" : "system configuration save", row.Commands);
            if (!cancel) Assert.Contains("— 1", row.Description);
            Assert.DoesNotContain("Guest", row.Description);
            Assert.Empty(router.Commands);
            Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
            Find<Button>("ApplyPlanButton").Press();
            while (!Find<Button>("VpnPageButton").IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.False(Find<Grid>("PlanPage").IsVisible, Find<TextBlock>("PlanSummary").Text);
            Assert.Equal(row.Commands, Assert.Single(router.Commands));
            Assert.False(ApplyJournal.HasPending(journal));
            if (!cancel) Assert.False(window.TunnelCard("Wireguard0").Tunnel.Enabled);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("no-peer")]
    [InlineData("no-address")]
    [InlineData("no-global")]
    [InlineData("other-policy")]
    [InlineData("existing-alias")]
    [InlineData("preexisting-rule")]
    [InlineData("foreign-route")]
    [InlineData("foreign-permit")]
    public void Journal_does_not_attribute_ambiguous_policy_changes_to_the_import(string reason)
    {
        var before = BeforePolicyImport;
        var draft = new RouteDraft(Router, before);
        Assert.Null(draft.StageWireGuardFile(Amnezia, true));
        var tag = reason == "legacy" ? "" : PendingTunnel.ImportTag(draft.Import!);
        var current = InterruptedPolicyImport;
        switch (reason)
        {
            case "no-peer": current = current.Replace($"wireguard peer {Key(2)}", ""); break;
            case "no-address": current = current.Replace("ip address 10.77.0.9 255.255.255.255", ""); break;
            case "no-global": current = current.Replace("ip global 1", ""); break;
            case "other-policy": current = current.Replace("ip policy Guest", "ip policy Other"); break;
            case "existing-alias":
                before += "\ninterface Bridge1\n    rename Wireguard0";
                current += "\ninterface Bridge1\n    rename Wireguard0";
                break;
            case "preexisting-rule":
                before = before.Replace("\nexit", "\n    no permit global Wireguard0\nexit");
                current = current.Replace("\nexit", "\n    no permit global Wireguard0\nexit");
                break;
            case "foreign-route": current += "\nip route 198.51.100.0/24 Uplink"; break;
            case "foreign-permit": current = current.Replace("no permit global", "permit global"); break;
        }
        Assert.Null(PendingTunnel.Detect("id", tag, before, current));
    }

    [AvaloniaTheory]
    [InlineData("save-no-ack")]
    [InlineData("save-delayed")]
    [InlineData("save-read-failed")]
    [InlineData("rejected")]
    public async Task Interrupted_tunnel_rechecks_the_save_or_cancel_without_resending_a_command(string outcome)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var address = new Uri("https://office.example.org");
        var journal = ApplyJournal.FileFor(path, address);
        var before = new RouteDraft(address, BeforePolicyImport);
        Assert.Null(before.StageWireGuardFile(Amnezia, true, fileName: "Office.conf"));
        using (var writing = new ApplyJournal(journal)) writing.Begin(before);
        var router = new ImportRouter(outcome, baseline: BeforePolicyImport) { PendingConfig = InterruptedPolicyImport };
        var window = new MainWindow(path, origin => new RouterClient(origin, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<Button>("VpnPageButton").Press();
            if (outcome == "rejected") Find<Button>("VpnCancelImport").Press();
            else
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Amnezia));
                await window.StageWireGuardStreamAsync(stream, true, "Office.conf");
            }
            Assert.Empty(router.Commands);
            Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
            Find<Button>("ApplyPlanButton").Press();
            while (!Find<Button>("VpnPageButton").IsEnabled) await Task.Delay(10, timeout.Token);
            var notice = Find<TextBlock>("JournalNotice");
            if (outcome == "rejected")
            {
                Assert.Contains("подтвердить удаление", Find<TextBlock>("PlanSummary").Text);
                Assert.Contains("Импорт туннеля не завершён", notice.Text);
                Find<Button>("VpnPageButton").Press();
                Assert.True(Find<Button>("VpnCancelImport").IsVisible);
                Assert.True(ApplyJournal.HasPending(journal));
                Assert.Equal("no interface Wireguard0", Assert.Single(router.Commands));
                return;
            }
            if (outcome is "save-delayed" or "save-read-failed")
            {
                if (outcome == "save-delayed")
                {
                    Assert.Contains("Отмена и повторное сохранение заблокированы", notice.Text);
                    Assert.Contains("interface Wireguard", notice.Text);
                }
                else Assert.Contains("Не удалось связаться с роутером", notice.Text);
                Assert.DoesNotContain("Guest", notice.Text);
                Assert.DoesNotContain(Key(2), notice.Text);
                Assert.True(ApplyJournal.HasPending(journal));
                Find<Button>("VpnPageButton").Press();
                Assert.False(Find<Button>("VpnCancelImport").IsVisible);
                Assert.False(Find<Button>("ImportWireGuard").IsEnabled);
                router.SavedOverride = InterruptedPolicyImport;
                var refresh = Find<Button>("JournalRefresh");
                Assert.True(refresh.IsEffectivelyVisible);
                refresh.Press();
                while (!Find<Button>("RefreshRouter").IsEnabled) await Task.Delay(10, timeout.Token);
            }
            Assert.False(Find<Button>("JournalRefresh").IsVisible);
            Assert.Contains("сохранение подтверждено", notice.Text);
            Assert.False(ApplyJournal.HasPending(journal));
            Find<Button>("VpnPageButton").Press();
            Assert.False(window.TunnelCard("Wireguard0").Tunnel.Enabled);
            Assert.False(Find<Button>("VpnCancelImport").IsVisible);
            Assert.Equal(1, router.Logins);
            Assert.Equal("system configuration save", Assert.Single(router.Commands));
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_rechecks_the_exact_exclusions_before_save_or_removal(bool cancel)
    {
        var draft = new RouteDraft(Router, BeforePolicyImport);
        Assert.Null(draft.StageWireGuardFile(Amnezia, false, fileName: "Office.conf"));
        var pending = PendingTunnel.Detect("id", PendingTunnel.ImportTag(draft.Import!), BeforePolicyImport, InterruptedPolicyImport);
        Assert.Equal(1, pending?.PolicyExclusions);
        if (cancel)
        {
            draft.Undo(0);
            Assert.True(draft.StageImportCancellation(pending!));
        }
        else Assert.True(draft.Import!.Resume(pending!, InterruptedPolicyImport, new(BeforePolicyImport)));
        var router = new ImportRouter(baseline: BeforePolicyImport)
        {
            PendingConfig = InterruptedPolicyImport.Replace("    no permit global Wireguard0\n", "")
        };
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Empty(router.Commands);
    }

    [Fact]
    public void Resuming_a_named_tunnel_checks_the_saved_spelling_and_does_not_repeat_the_description()
    {
        var running = Interrupted.Replace("    security-level public", "    description \"\\xd0\\xae\\xd0\\xb3 1\"\n    security-level public");
        var pending = new PendingTunnel("test", "Wireguard0", new RouterClient.ConfigurationState(running).Fingerprint(), true, true);
        var draft = new RouteDraft(Router, SavedBeforeImport);
        Assert.Null(draft.StageWireGuardFile(Amnezia, false, fileName: "North.conf"));
        Assert.False(draft.Import!.Resume(pending, running, new(SavedBeforeImport)));
        draft.Undo(0);
        Assert.Null(draft.StageWireGuardFile(Amnezia, false, fileName: "Юг 1.conf"));
        Assert.True(draft.Import!.Resume(pending, running, new(SavedBeforeImport)));
        Assert.Empty(draft.Import.Preview);
    }

    [AvaloniaFact]
    public async Task Cancelling_on_a_separate_tile_previews_only_the_new_interface_and_requires_confirmation()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var journal = ApplyJournal.FileFor(path, Router);
        var draft = new RouteDraft(Router, SavedBeforeImport);
        Assert.Null(draft.StageWireGuardFile(Amnezia, false, fileName: "London.conf"));
        using (var writing = new ApplyJournal(journal)) writing.Begin(draft);
        var router = new ImportRouter(baseline: SavedBeforeImport)
        {
            PendingConfig = Interrupted.Replace("    security-level public", "    description London\n    security-level public")
        };
        var window = new MainWindow(path, address => new RouterClient(address, router)) { Width = 1100 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Router.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            Layout();
            var management = Find<Grid>("VpnCards");
            var card = window.TunnelCard("Wireguard1");
            var import = Find<Border>("VpnImportCard");
            Assert.True(import.IsVisible);
            Assert.True(import.Bounds.Bottom < management.Bounds.Top);
            Assert.Contains(import, Find<Button>("VpnCancelImport").GetVisualAncestors());
            Assert.Contains(management, card.Toggle.GetVisualAncestors());
            Assert.Equal("London (Wireguard0)", Find<TextBlock>("VpnPendingName").Text);
            Assert.Equal("Wireguard1", card.TunnelTitle.Text);
            Assert.False(Find<TextBlock>("JournalNotice").IsVisible);
            Assert.False(Find<StackPanel>("VpnInternetOption").IsVisible);
            Assert.False(Find<CheckBox>("EnableImported").IsVisible);
            Assert.True(Find<Button>("VpnCancelImport").IsEnabled);
            Assert.False(card.Rename.IsEnabled);
            DocumentationTests.CaptureWindow(window, "vpn-pending-ru");
            window.Width = 720;
            Layout();
            Assert.True(import.Bounds.Bottom < management.Bounds.Top);
            DocumentationTests.CaptureWindow(window, "vpn-pending-narrow-ru");

            Click("VpnCancelImport");
            Layout();
            var plan = Find<ListBox>("PlanList");
            var row = Assert.Single(plan.Items.Cast<PlanRow>());
            Assert.Equal("no interface Wireguard0", row.Commands);
            Assert.Contains("London (Wireguard0)", Find<TextBlock>("PlanSummary").Text);
            Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
            var keep = plan.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, row.UndoLabel));
            keep.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(Find<ScrollViewer>("VpnPage").IsVisible);
            Assert.True(Find<Button>("ImportWireGuard").IsEnabled);
            Assert.Empty(router.Commands);
            Click("VpnCancelImport");
            Assert.Empty(router.Commands);
            Click("ApplyPlanButton");
            while (Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, timeout.Token);
            Assert.Equal("no interface Wireguard0", Assert.Single(router.Commands));
            Assert.Equal(SavedBeforeImport, router.PendingConfig);
            Assert.False(Find<Button>("VpnCancelImport").IsVisible);
            Assert.True(Find<Button>("ImportWireGuard").IsEnabled);
            Assert.True(window.TunnelCard("Wireguard1").Toggle.IsEnabled);
            Assert.Contains("Импорт отменён", Find<TextBlock>("VpnManagementStatus").Text);
            using var check = new ApplyJournal(journal);
            using var client = new RouterClient(Router, new ImportRouter(baseline: SavedBeforeImport));
            Assert.Null(await check.InspectAsync(client, SavedBeforeImport, default));
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task Legacy_cancellation_requires_a_matching_file_and_never_saves()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "test.db");
            var draft = new RouteDraft(Router, SavedBeforeImport);
            var router = new ImportRouter(baseline: SavedBeforeImport) { PendingConfig = Interrupted };
            using var client = new RouterClient(Router, router);
            PendingTunnel pending;
            using (var journal = new ApplyJournal(path))
            {
                // В старом журнале шаги импорта не записывались.
                journal.Begin(draft);
                pending = (await journal.InspectAsync(client, SavedBeforeImport, default))!.Tunnel!;
            }
            Assert.False(draft.StageImportCancellation(pending));
            Assert.Null(draft.StageWireGuardFile(Amnezia.Replace("51820", "51821"), false));
            Assert.False(draft.Import!.Resume(pending, Interrupted, new(SavedBeforeImport)));
            Assert.False(draft.StageImportCancellation(pending));
            draft.Undo(0);
            Assert.Null(draft.StageWireGuardFile(Amnezia, false));
            Assert.True(draft.Import!.Resume(pending, Interrupted, new(SavedBeforeImport)));
            Assert.True(draft.StageImportCancellation(pending));
            Assert.Null(draft.Import);
            Assert.Equal(1, draft.PlanCount);
            Assert.False(draft.StageTunnelState("Wireguard1", false));
            Assert.Equal(SavedBeforeImport, await ApplyJournal.ApplyAsync(path, client, draft, _ => { }, default));
            Assert.Equal("no interface Wireguard0", Assert.Single(router.Commands));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("foreign")]
    [InlineData("other-interface")]
    [InlineData("other-peer")]
    [InlineData("other-address")]
    [InlineData("duplicate")]
    [InlineData("two-new")]
    public void Cancellation_requires_a_unique_disabled_import_without_other_changes(string failure)
    {
        var draft = new RouteDraft(Router, SavedBeforeImport);
        Assert.Null(draft.StageWireGuardFile(Amnezia, false));
        var running = failure switch
        {
            "enabled" => Interrupted.Replace("    down", "    up"),
            "foreign" => Interrupted + "\nhostname changed",
            "other-interface" => Interrupted.Replace("Wireguard0", "Wireguard2"),
            "other-peer" => Interrupted.Replace(Key(2), Key(3)),
            "other-address" => Interrupted.Replace("10.77.0.9", "10.77.0.8"),
            "duplicate" => Interrupted + "\ninterface Wireguard0\n    down",
            _ => Interrupted + "\ninterface Wireguard2\n    down"
        };
        var tag = PendingTunnel.ImportTag(draft.Import!);
        Assert.Null(PendingTunnel.Detect("test", tag, SavedBeforeImport, running));
    }

    [Theory]
    [InlineData("new-snapshot")]
    [InlineData("saving")]
    [InlineData("ignored")]
    [InlineData("rejected")]
    public async Task Cancellation_rechecks_the_journal_and_snapshot_and_keeps_the_record_on_failure(string failure)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "test.db");
            var draft = new RouteDraft(Router, SavedBeforeImport);
            Assert.Null(draft.StageWireGuardFile(Amnezia, false));
            var router = new ImportRouter(failure, baseline: SavedBeforeImport)
                { PendingConfig = "interface Wireguard0\n    down\n!\n" + SavedBeforeImport };
            using var client = new RouterClient(Router, router);
            using (var journal = new ApplyJournal(path))
            {
                journal.Begin(draft);
                draft.Undo(0);
                var review = await journal.InspectAsync(client, SavedBeforeImport, default);
                Assert.True(draft.StageImportCancellation(review!.Tunnel!));
                if (failure == "saving") journal.Saving(Interrupted);
            }
            if (failure == "new-snapshot") router.PendingConfig = Interrupted;
            await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(path, client, draft, _ => { }, default));
            if (failure is "ignored" or "rejected") Assert.Equal("no interface Wireguard0", Assert.Single(router.Commands));
            else Assert.Empty(router.Commands);
            using var check = new ApplyJournal(path);
            Assert.True((await check.InspectAsync(client, SavedBeforeImport, default))!.Blocks);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("other-change")]
    [InlineData("missing-asc")]
    [InlineData("changed-after-preview")]
    [InlineData("already-saving")]
    public async Task Interrupted_import_never_saves_unapproved_changes(string failure)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(folder.FullName, "test.db");
            var draft = new RouteDraft(Router, SavedBeforeImport);
            Assert.Null(draft.StageWireGuardFile(Amnezia, false));
            var router = new ImportRouter(baseline: SavedBeforeImport) { PendingConfig = failure switch
            {
                "other-change" => Interrupted + "\nip route 203.0.113.0/24 ISP",
                "missing-asc" => Interrupted.Replace("wireguard asc", "unknown"),
                _ => Interrupted
            }};
            using var client = new RouterClient(Router, router);
            ApplyReview review;
            using (var journal = new ApplyJournal(path))
            {
                journal.Begin(draft);
                if (failure == "already-saving") journal.Saving(Interrupted);
                review = (await journal.InspectAsync(client, SavedBeforeImport, default))!;
            }
            Assert.True(review.Blocks);
            if (failure is "already-saving" or "other-change") Assert.Null(review.Tunnel);
            else
            {
                bool matches = draft.Import!.Resume(review.Tunnel!, router.PendingConfig, new(SavedBeforeImport));
                if (failure == "changed-after-preview")
                {
                    Assert.True(matches);
                    router.PendingConfig += "\nhostname foreign";
                    var error = await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(path, client, draft, _ => { }, default));
                    Assert.Equal(RouterError.StateMismatch, error.Kind);
                    using var journal = new ApplyJournal(path);
                    Assert.NotNull(await journal.InspectAsync(client, SavedBeforeImport, default));
                }
                else Assert.False(matches);
            }
            Assert.Empty(router.Commands);
        }
        finally { folder.Delete(true); }
    }

    private const string StrictBeforeReuse = Original +
        "\ninterface ISP\n    ip global 100\n    up\n!\ndns-proxy\n    intercept enable\n    tls upstream 192.0.2.10 sni dns.example\n!";
    private const string EmptyTunnel = "\ninterface Wireguard1\n    security-level public\n    ip no name-servers\n    down";

    [Theory]
    [InlineData("ip no name-servers", true)]
    [InlineData("no ip name-servers", false)]
    public async Task Reused_interface_preserves_the_initial_dns_block_without_sending_it_twice(string dns, bool enable)
    {
        var address = new Uri("http://192.168.1.1");
        var draft = new RouteDraft(address, StrictBeforeReuse);
        var router = new ImportRouter(baseline: StrictBeforeReuse, peerConnection: "connect", initialDns: dns);
        using var client = new RouterClient(address, router);
        var status = await client.ReadDnsStatusAsync(draft, default);
        Assert.Equal(DnsMode.Strict, status.Mode);
        Assert.Null(draft.StageWireGuardFile(Amnezia, enable, status, "London.conf"));
        Assert.True(draft.Import!.IgnoreDns);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        var tunnel = new RouteDraft(address, saved).Tunnels.Single(t => t.Name == "Wireguard1");
        Assert.True(tunnel.IgnoresDns);
        Assert.True(tunnel.InternetAccess);
        Assert.Equal("London", tunnel.DisplayName);
        Assert.Equal(enable, tunnel.Enabled);
        Assert.DoesNotContain(router.Commands, c => c.Contains("name-servers"));
        Assert.Equal("system configuration save", router.Commands.Last());
    }

    [Theory]
    [InlineData("ip name-servers", "DNS")]
    [InlineData("ip no name-servers\n    no ip name-servers", "DNS")]
    [InlineData("ip address 192.0.2.7 255.255.255.255", "Address")]
    [InlineData("wireguard peer unrelated", "PublicKey")]
    [InlineData("wireguard private-key unrelated", "PrivateKey")]
    [InlineData("up", "up/down")]
    public async Task Unexpected_initial_settings_block_the_first_write_after_creation(string setting, string field)
    {
        var draft = new RouteDraft(Router, Original);
        Assert.Null(draft.StageWireGuardFile(Amnezia, false));
        var router = new ImportRouter(initialDns: setting);
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(field, error.WireGuardSetting);
        Assert.Equal("interface Wireguard1", Assert.Single(router.Commands));
    }

    [Fact]
    public async Task An_inherited_dns_block_must_still_be_present_before_enabling_even_without_a_dns_plan()
    {
        var draft = new RouteDraft(Router, Original);
        Assert.Null(draft.StageWireGuardFile(Amnezia, true));
        var router = new ImportRouter("drop-dns", initialDns: "ip no name-servers");
        using var client = new RouterClient(Router, router);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal("DNS", error.WireGuardSetting);
        Assert.DoesNotContain("interface Wireguard1 up", router.Commands);
        Assert.DoesNotContain("system configuration save", router.Commands);
    }

    [AvaloniaFact]
    public async Task Reopening_an_empty_interface_offers_the_missing_steps_and_keeps_it_disabled()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var address = new Uri("http://192.168.1.1");
        var journalPath = ApplyJournal.FileFor(path, address);
        var before = new RouteDraft(address, StrictBeforeReuse);
        Assert.Null(before.StageWireGuardFile(Amnezia, true, fileName: "London.conf"));
        using (var writing = new ApplyJournal(journalPath)) writing.Begin(before);
        var router = new ImportRouter(baseline: StrictBeforeReuse, peerConnection: "connect",
            initialDns: "ip no name-servers", continuing: true);
        var window = new MainWindow(path, uri => new RouterClient(uri, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Select(string text)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
            await window.StageWireGuardStreamAsync(stream, true, "London.conf");
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("VpnPageButton");
            Assert.Contains("без адреса", Find<TextBlock>("VpnPendingHint").Text);
            Assert.True(Find<Button>("VpnCancelImport").IsEnabled);
            foreach (var wrong in new[] { Amnezia.Replace(Key(2), Key(3)), Amnezia.Replace("10.77.0.9", "10.77.0.8") })
            {
                await Select(wrong);
                Assert.False(Find<Grid>("PlanPage").IsVisible);
                Assert.True(Find<TextBlock>("VpnStatus").IsVisible);
            }
            await Select(Amnezia);
            var row = Assert.Single(Find<ListBox>("PlanList").Items.Cast<PlanRow>());
            Assert.Contains("Продолжить настройку", row.Description);
            Assert.DoesNotContain("будет создан", row.Description);
            Assert.Contains("London (Wireguard1)", row.Description);
            Assert.Contains("interface Wireguard1 ip global 99", row.Commands);
            Assert.Contains("wireguard asc", row.Commands);
            Assert.Contains("system configuration save", row.Commands);
            Assert.DoesNotContain(Key(1), row.ToString());
            Assert.Empty(router.Commands);
            Click("ApplyPlanButton");
            while (Find<Grid>("PlanPage").IsVisible && Find<ListBox>("PlanList").ItemCount > 0)
                await Task.Delay(10, timeout.Token);
            Assert.True(Find<ScrollViewer>("VpnPage").IsVisible, Find<TextBlock>("PlanSummary").Text);
            var tunnel = window.TunnelCard("Wireguard1").Tunnel;
            Assert.Equal("London", tunnel.DisplayName);
            Assert.False(tunnel.Enabled);
            Assert.True(tunnel.IgnoresDns);
            Assert.True(tunnel.InternetAccess);
            Assert.DoesNotContain(router.Commands, c => c is "interface Wireguard1" or "interface Wireguard1 up" or
                "interface Wireguard1 down" || c.Contains("name-servers") || c.Contains("security-level"));
            Assert.Contains("interface Wireguard1 wireguard private-key " + Key(1), router.Commands);
            Assert.Equal("system configuration save", router.Commands.Last());
            Assert.False(Find<Button>("VpnCancelImport").IsVisible);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task Changes_to_an_empty_interface_after_preview_stop_recovery_before_the_first_write()
    {
        var draft = new RouteDraft(Router, StrictBeforeReuse);
        Assert.Null(draft.StageWireGuardFile(Amnezia, false, fileName: "London.conf"));
        var running = StrictBeforeReuse + EmptyTunnel;
        var pending = PendingTunnel.Detect("test", PendingTunnel.ImportTag(draft.Import!), StrictBeforeReuse, running);
        Assert.NotNull(pending);
        Assert.True(draft.Import!.Resume(pending, running, new(StrictBeforeReuse)));
        var router = new ImportRouter(baseline: StrictBeforeReuse)
        {
            PendingConfig = running + "\n    ip tcp adjust-mss pmtu"
        };
        using var client = new RouterClient(Router, router);
        await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Empty(router.Commands);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("address")]
    [InlineData("key")]
    [InlineData("state")]
    [InlineData("changed")]
    public void Empty_interface_recovery_requires_the_original_operation_and_unchanged_defaults(string reason)
    {
        var draft = new RouteDraft(Router, StrictBeforeReuse);
        Assert.Null(draft.StageWireGuardFile(Amnezia, false, fileName: "London.conf"));
        var running = StrictBeforeReuse + EmptyTunnel + (reason switch
        {
            "address" => "\n    ip address 10.77.0.9 255.255.255.255",
            "key" => "\n    wireguard private-key foreign",
            "state" => "\n    up",
            _ => ""
        });
        var tag = reason == "legacy" ? "" : PendingTunnel.ImportTag(draft.Import!);
        var pending = PendingTunnel.Detect("test", tag, StrictBeforeReuse, running);
        if (reason == "changed") running += "\n    ip tcp adjust-mss pmtu";
        Assert.False(pending != null && draft.Import!.Resume(pending, running, new(StrictBeforeReuse)));
    }

    private sealed class ImportRouter(string failure = "", string release = "5.01.C.3.0-0", string baseline = Original,
        string? peerConnection = null, string? renameResult = null, string? initialDns = null, bool continuing = false) : HttpMessageHandler
    {
        private string? saved;
        private readonly List<string> settings = [], peerSettings = [];
        public List<string> Commands { get; } = [];
        public string? PendingConfig { get; set; }
        public string? SavedOverride { get; set; }
        public Func<string, string>? AfterSetup { get; set; }
        public int Logins { get; private set; }

        private string Running()
        {
            if (PendingConfig != null) return PendingConfig;
            if (continuing && Commands.Count == 0) return baseline + EmptyTunnel;
            if (Commands.Count == 0) return failure == "stale" ? baseline + "\ninterface Wireguard1" : baseline;
            if (!continuing && Commands.Count == 1 && initialDns != null)
                return baseline + EmptyTunnel.Replace("ip no name-servers", initialDns);
            if (Commands.Count == 1) return baseline + "\ninterface Wireguard1\n    down" +
                (failure == "collision" ? "\n    ip address 192.0.2.15 255.255.255.0" : "");
            string block = "interface Wireguard1\n" + (continuing ? "    security-level public\n" : "") +
                (initialDns != null && failure != "drop-dns" ? "    " + initialDns + "\n" : "") +
                string.Join('\n', settings.Select(s => "    " +
                (s == "no ip name-servers" ? "ip no name-servers" : s))) +
                "\n    wireguard peer " + Key(2) + "\n" + string.Join('\n', peerSettings.Select(s => "        " + s)) +
                (peerConnection == null ? "" : "\n        " + peerConnection) +
                "\n    !\n    " + (Commands.LastOrDefault(c => c is "interface Wireguard1 up" or "interface Wireguard1 down") == "interface Wireguard1 up" ? "up" : "down");
            var result = baseline + "\n" + block + (failure == "foreign-change" ? "\nip route 192.0.2.0/24 ISP" : "");
            return AfterSetup?.Invoke(result) ?? result;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/auth")
            {
                Logins++;
                return new(HttpStatusCode.OK);
            }
            if (request.RequestUri.AbsolutePath == "/rci/show/interface") return new(HttpStatusCode.NotFound);
            if (request.RequestUri.AbsolutePath == "/rci/show/version")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { release }) };
            if (request.RequestUri.AbsolutePath == "/rci/show/dns-proxy")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new Dictionary<string, object>
                {
                    ["server-tls"] = new { address = "192.0.2.10", port = 853, sni = "dns.example" },
                    ["proxy-stat"] = "Total incoming requests: 1\nProxy requests sent: 1\nR.Sent A.Rcvd NX.Rcvd\n127.0.0.1 1053 1 1 0"
                }) };
            if (request.RequestUri.AbsolutePath == "/ci/startup-config.txt")
            {
                if (failure == "save-read-failed" && saved != null && SavedOverride == null)
                    throw new HttpRequestException("Temporary failure");
                return new(HttpStatusCode.OK) { Content = new StringContent(SavedOverride ?? saved ?? baseline) };
            }
            if (request.RequestUri.AbsolutePath == "/rci/show/running-config")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = Running().Split('\n') }) };
            Assert.Equal("/rci/", request.RequestUri.AbsolutePath);
            using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
            var cmd = body!.RootElement.GetProperty("parse").GetString()!;
            Commands.Add(cmd);
            string status = "message";
            if (cmd == "system configuration save")
            {
                if (failure != "save-delayed") saved = Running();
                if (failure is "save-no-ack" or "save-delayed" or "save-read-failed") status = "error";
            }
            else if (cmd == "no interface Wireguard0")
            {
                if (failure == "rejected") status = "error";
                else if (failure != "ignored") PendingConfig = baseline;
            }
            else if (renameResult != null) PendingConfig = renameResult;
            else
            {
                const string iface = "interface Wireguard1";
                Assert.StartsWith(iface, cmd);
                var part = cmd[iface.Length..].TrimStart();
                var peer = "wireguard peer " + Key(2);
                if (part.StartsWith("wireguard private-key ")) { if (failure == "rejected") status = "error"; }
                else if (part.StartsWith(peer + " "))
                {
                    var setting = part[(peer.Length + 1)..];
                    if (failure == "reject-allowed" && setting.StartsWith("allow-ips ")) status = "error";
                    else if (!setting.StartsWith("preshared-key ") && !(failure == "missing-peer-field" && setting.StartsWith("endpoint ")))
                        peerSettings.Add(setting);
                }
                else if (part != peer && part is not ("" or "up" or "down") &&
                    (failure.Length == 0 || !part.StartsWith(failure, StringComparison.Ordinal))) settings.Add(part);
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { parse = new { status = new[] { new { status } } } }) };
        }
    }
}
