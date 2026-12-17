using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ResolverPlanTests
{
    private static readonly Uri Address = new("http://192.168.1.1");
    private const string Baseline = "interface ISP\nexit\ndns-proxy\n    route object-group Sites ISP auto\nexit";
    private static readonly EncryptedResolver Dot = EncryptedResolver.Tls("192.0.2.8", "853", "dns.example");
    private static readonly EncryptedResolver Doh = EncryptedResolver.Https("https://dns.example/dns-query");
    private const string DisableTunnel = "interface Wireguard1 no ip name-servers";
    private const string Save = "system configuration save";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirmed_answer_saves_only_the_new_upstream_and_preserves_domain_routes(bool https)
    {
        var resolver = https ? Doh : Dot;
        var device = new Device(resolver);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        Assert.Null((await client.PrepareResolverAsync(draft, resolver, default)).Error);
        Assert.Empty(device.Commands);
        Assert.False(draft.StageAddition("203.0.113.7", "ISP"));
        Assert.Equal(1, draft.PlanCount);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Contains("route object-group Sites ISP auto", saved);
        Assert.Contains(resolver.Upstream, saved);
        Assert.Equal(2, device.Checks);
        Assert.Equal([resolver.AddCommand, Save], device.Commands);
        Assert.False(new RouteDraft(Address, saved).CanAddResolver);
    }

    [Theory]
    [InlineData("failed", 0)]
    [InlineData("recheck", 0)]
    [InlineData("unsupported", 0)]
    [InlineData("stale", 0)]
    [InlineData("changed-servers", 0)]
    [InlineData("cached", 2)]
    [InlineData("plaintext", 2)]
    [InlineData("wrong-server", 2)]
    [InlineData("concurrent-query", 2)]
    [InlineData("network", 2)]
    [InlineData("other-edit", 1)]
    public async Task Failure_never_saves_and_only_known_changes_are_reverted(string fault, int commands)
    {
        var device = new Device(Dot, fault);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        if (fault == "unsupported")
        {
            await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, Dot, default));
            Assert.Equal(0, draft.PlanCount);
        }
        else if (fault == "failed")
        {
            Assert.NotNull((await client.PrepareResolverAsync(draft, Dot, default)).Error);
            Assert.Equal(0, draft.PlanCount);
        }
        else
        {
            await client.PrepareResolverAsync(draft, Dot, default);
            var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
            if (commands == 2)
            {
                Assert.Equal(RouterError.ResolverRestored, error.Kind);
                Assert.Equal(fault switch
                {
                    "network" => DnsFailure.Query,
                    "wrong-server" or "plaintext" => DnsFailure.Proxy,
                    "concurrent-query" => DnsFailure.Traffic,
                    "cached" => DnsFailure.Cached,
                    _ => DnsFailure.Counters
                }, error.DnsFailure);
                Assert.Equal(Dot.RemoveCommand, device.Commands.Last());
                Assert.Equal(Baseline, device.Running);
            }
            if (fault == "other-edit") Assert.Contains("foreign", device.Running);
        }
        Assert.Equal(commands, device.Commands.Count);
        Assert.Equal(Baseline, device.Saved);
    }

    [Theory]
    [InlineData(1, "", null)]
    [InlineData(5, "", null)]
    [InlineData(12, "", null)]
    [InlineData(13, "", DnsFailure.Counters)]
    [InlineData(5, "cached", DnsFailure.Cached)]
    [InlineData(5, "concurrent-query", DnsFailure.Traffic)]
    [InlineData(5, "late-plaintext", DnsFailure.Proxy)]
    public async Task Delayed_proxy_statistics_never_repeat_the_query_or_the_change(int delay, string fault, DnsFailure? failure)
    {
        var device = new Device(Dot, fault) { DelayedReads = delay };
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        await client.PrepareResolverAsync(draft, Dot, default);
        if (failure == null)
        {
            await client.ApplyRoutesAsync(draft, null, default);
            Assert.Equal([Dot.AddCommand, Save], device.Commands);
        }
        else
        {
            var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
            Assert.Equal(RouterError.ResolverRestored, error.Kind);
            Assert.Equal(failure, error.DnsFailure);
            Assert.Equal([Dot.AddCommand, Dot.RemoveCommand], device.Commands);
            Assert.Equal(Baseline, device.Running);
            Assert.Equal(Baseline, device.Saved);
        }
        Assert.Equal(delay, device.WaitingReads);
        Assert.Equal(["example.org"], device.ProbeHosts);
    }

    [Fact]
    public async Task Cancellation_while_waiting_for_counters_restores_the_original_settings()
    {
        using var stop = new CancellationTokenSource();
        var device = new Device(Dot) { DelayedReads = 1, OnWaitingRead = stop.Cancel };
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        await client.PrepareResolverAsync(draft, Dot, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ApplyRoutesAsync(draft, null, stop.Token));
        Assert.Equal([Dot.AddCommand, Dot.RemoveCommand], device.Commands);
        Assert.Equal(Baseline, device.Running);
        Assert.Equal(Baseline, device.Saved);
    }

    [Theory]
    [InlineData(5, "")]
    [InlineData(5, "cached-once")]
    [InlineData(5, "busy-once")]
    [InlineData(13, "")]
    public async Task Router_preflight_and_confirmation_wait_for_separate_samples(int delay, string fault)
    {
        var device = new Device(First, fault, existing: true, second: Second, protectedTunnel: true, tunnelDns: true)
            { DelayedReads = delay };
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, device.Saved);
        var status = await client.ReadDnsStatusAsync(draft, default);
        var result = await client.PrepareStrictDnsAsync(draft, status, First, default);
        Assert.Equal(delay, device.WaitingReads);
        Assert.Empty(device.Commands);
        if (delay == 13)
        {
            Assert.Equal("DnsFailureCounters", result.Error);
            Assert.Equal(0, draft.PlanCount);
            Assert.Equal(["example.org"], device.ProbeHosts);
            return;
        }
        Assert.Null(result.Error);
        await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(fault == "" ? new[] { "example.org", "example.net" } :
            ["example.org", "example.net", "example.com"], device.ProbeHosts);
        Assert.Equal(delay * device.ProbeHosts.Count, device.WaitingReads);
        Assert.Equal([DisableTunnel, Save], device.Commands);
    }

    [Fact]
    public async Task Remote_and_preconfigured_routers_do_not_receive_test_writes()
    {
        var device = new Device(Doh);
        foreach (var url in new[] { Address, new Uri("https://router.example") })
        {
            using var client = device.Client(url);
            var draft = new RouteDraft(url, url == Address ? Baseline + "\n" + Dot.AddCommand : Baseline);
            await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, Doh, default));
            Assert.Empty(device.Commands);
        }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("0.0.0.0")]
    public async Task Local_test_endpoints_cannot_be_used_as_router_upstreams(string ip)
    {
        var resolver = EncryptedResolver.Tls(ip, "853", "dns.example");
        var device = new Device(resolver);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, resolver, default));
        Assert.Empty(device.Commands);
        Assert.Equal(0, draft.PlanCount);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Editing_an_endpoint_invalidates_the_result_and_plan_requires_confirmation(bool failQuery)
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path + ".language", "en");
        var device = new Device(Doh) { FailQuery = failQuery };
        var window = new MainWindow(path, device.Client);
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("ResolverPageButton");
            var strict = window.FindControl<CheckBox>("ResolverOnly")!;
            Assert.True(strict.IsChecked);
            strict.IsChecked = false;
            var field = window.FindControl<TextBox>("ResolverUrl")!;
            Assert.Equal("https://1.1.1.1/dns-query", field.Text);
            field.Text = Doh.Url!.AbsoluteUri;
            var stage = window.FindControl<Button>("ResolverStage")!;
            Assert.False(stage.IsEnabled);
            Click("ResolverTest");
            Assert.True(stage.IsEnabled);
            strict.IsChecked = true;
            Assert.False(stage.IsEnabled);
            Click("ResolverTest");
            Assert.Equal(1, device.Checks);
            Assert.False(stage.IsEnabled);
            strict.IsChecked = false;
            field.Text += "/changed";
            Assert.False(stage.IsEnabled);
            field.Text = Doh.Url.AbsoluteUri;
            Click("ResolverTest");
            Click("ResolverStage");
            var list = window.FindControl<ListBox>("PlanList")!;
            while (list.ItemCount == 0) await Task.Delay(10, timeout.Token);
            var plan = Assert.IsType<PlanRow>(list.Items[0]);
            Assert.Contains(Doh.AddCommand, plan.Commands);
            Assert.Contains("192.0.2.4:53", plan.Commands);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            if (failQuery)
            {
                while (!window.FindControl<Button>("ApplyPlanButton")!.IsEnabled) await Task.Delay(10, timeout.Token);
                var summary = window.FindControl<TextBlock>("PlanSummary")!.Text;
                Assert.Contains("did not return a valid DNS answer", summary);
                Assert.Contains("No changes were saved", summary);
                Assert.True(window.FindControl<Grid>("PlanPage")!.IsVisible);
                Assert.Single(list.Items);
                Assert.Equal([Doh.AddCommand, Doh.RemoveCommand], device.Commands);
                return;
            }
            while (list.ItemCount > 0) await Task.Delay(10, timeout.Token);
            Assert.Equal([Doh.AddCommand, Save], device.Commands);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("network", false)]
    [InlineData("plaintext", false)]
    [InlineData("reject-intercept", false)]
    public async Task Strict_mode_checks_interception_and_restores_in_reverse_order(string fault, bool success)
    {
        var device = new Device(Dot, fault);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        await client.PrepareResolverAsync(draft, Dot, default, true);
        Assert.True(draft.SecureDnsOnly && draft.AddDnsIntercept);
        Assert.Empty(device.Commands);
        if (success)
        {
            var saved = await client.ApplyRoutesAsync(draft, null, default);
            Assert.Contains("intercept enable", saved);
            Assert.Equal([Dot.AddCommand, RouteDraft.InterceptCommand, Save], device.Commands);
        }
        else
        {
            var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
            Assert.Equal(RouterError.ResolverRestored, error.Kind);
            Assert.Equal(Baseline, device.Running);
            Assert.Equal(Baseline, device.Saved);
            Assert.Equal(fault == "plaintext" ? new[] { Dot.AddCommand, Dot.RemoveCommand } :
                fault == "reject-intercept" ? new[] { Dot.AddCommand, RouteDraft.InterceptCommand, Dot.RemoveCommand }
                : [Dot.AddCommand, RouteDraft.InterceptCommand, "no " + RouteDraft.InterceptCommand, Dot.RemoveCommand],
                device.Commands);
        }
    }

    [Fact]
    public async Task Strict_mode_rejects_bootstrap_and_keeps_existing_interception()
    {
        var device = new Device(Dot);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline.Replace("    route", "    intercept enable\n    route"));
        await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, Doh, default, true));
        Assert.Equal(0, device.Checks);
        await client.PrepareResolverAsync(draft, Dot, default, true);
        Assert.True(draft.SecureDnsOnly);
        Assert.False(draft.AddDnsIntercept);
        Assert.Empty(device.Commands);
    }

    [Theory]
    [InlineData("dns-proxy filter profile Family")]
    [InlineData("ip name-server 192.0.2.15")]
    [InlineData("ipv6 name-server 2001:db8::53")]
    public async Task Strict_mode_does_not_override_other_dns_policies(string command)
    {
        var device = new Device(Dot);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline + "\n" + command);
        await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, Dot, default, true));
        Assert.Empty(device.Commands);
        Assert.Equal(0, draft.PlanCount);
    }

    [Fact]
    public async Task Strict_https_with_ip_confirms_upstream_and_interception()
    {
        var resolver = EncryptedResolver.Https("https://192.0.2.8/dns-query");
        var device = new Device(resolver);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        await client.PrepareResolverAsync(draft, resolver, default, true);
        await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal([resolver.AddCommand, RouteDraft.InterceptCommand, Save], device.Commands);
    }

    [AvaloniaFact]
    public async Task Strict_plan_shows_external_dns_commands_before_any_write()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var device = new Device(Dot, dialUp: true, existing: true);
        var window = new MainWindow(path, device.Client);
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("ResolverPageButton");
            window.FindControl<ComboBox>("ResolverKind")!.SelectedIndex = 1;
            window.FindControl<TextBox>("ResolverIp")!.Text = Dot.Server!.Address.ToString();
            window.FindControl<TextBox>("ResolverName")!.Text = Dot.Name;
            window.FindControl<CheckBox>("ResolverOnly")!.IsChecked = true;
            Click("ResolverTest");
            Click("ResolverStage");
            var list = window.FindControl<ListBox>("PlanList")!;
            while (list.ItemCount == 0) await Task.Delay(10, timeout.Token);
            var plan = Assert.IsType<PlanRow>(list.Items[0]);
            Assert.Contains(DisablePpp + "\n" + DisableV6, plan.Commands);
            Assert.DoesNotContain(Dot.AddCommand, plan.Commands);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [Fact]
    public void Mixed_uplinks_skip_lan_and_already_disabled_sources()
    {
        const string config = """
            interface Bridge0
                security-level private
                ip address dhcp
                ipv6 name-servers auto
            interface GigabitEthernet0
                security-level public
                ip address dhcp
                ipv6 name-servers auto
            interface GigabitEthernet1
                ip address dhcp
                ip global 100
                ip dhcp client no name-servers
            interface PPPoE0
                ipcp no name-servers
            interface OpenVPN0
                security-level public
            interface Wireguard1
                rename Office
                ip address 10.0.0.1 255.255.255.0
                wireguard peer example
                    description "Local"
            interface IKEv2Client0
                ip global 50
            interface UsbQmi0
                security-level public
            ip name-server 203.0.113.2 "" on Office
            ipv6 name-server 2001:db8::2 "" on Office
            """;
        var draft = new RouteDraft(Address, config);
        var plan = new ResolverPlan(draft, Dot, true);
        Assert.Equal([Dot.AddCommand, "interface GigabitEthernet0 no ip dhcp client name-servers",
            "interface GigabitEthernet0 no ipv6 name-servers auto", "interface IKEv2Client0 no ipsec name-servers",
            "interface OpenVPN0 no openvpn name-servers", "interface UsbQmi0 no mobile name-servers",
            "no ip name-server 203.0.113.2 \"\" on Office",
            "no ipv6 name-server 2001:db8::2 \"\" on Office", RouteDraft.InterceptCommand],
            plan.Steps.Select(s => s.Command));
        var expected = config.ReplaceLineEndings("\n").Replace("ip address dhcp\n    ipv6 name-servers auto\ninterface GigabitEthernet1",
                "ip address dhcp\n    ip dhcp client no name-servers\ninterface GigabitEthernet1")
            .Replace("interface OpenVPN0", "interface OpenVPN0\n    no openvpn name-servers")
            .Replace("    ip global 50", "    ip global 50\n    ipsec no name-servers")
            .Replace("interface UsbQmi0", "interface UsbQmi0\n    mobile no name-servers")
            .Split("\nip name-server")[0] + "\n" + Dot.AddCommand + "\n" + RouteDraft.InterceptCommand;
        var original = new RouterClient.ConfigurationState(config);
        Assert.True(plan.Matches(expected, plan.Steps.Count, original));
        Assert.False(plan.Matches(expected.Replace("rename Office", "rename Office\n    ip no name-servers"), plan.Steps.Count, original));
        Assert.False(plan.Matches(expected.Replace("ipv6 name-servers auto", ""), plan.Steps.Count, original));
    }

    [Theory]
    [InlineData("ip global 2")]
    [InlineData("ip address 10.0.0.1 255.255.255.0")]
    [InlineData("ip global 2\n    ip address 10.0.0.1 255.255.255.0\n    wireguard peer example\n        ip name-servers")]
    public void WireGuard_address_and_priority_do_not_imply_a_DNS_source(string options)
    {
        var draft = new RouteDraft(Address, $"interface WireGuard1\n    {options}\nexit");
        Assert.Empty(new ExternalDnsPlan(draft).Changes);
    }

    [Fact]
    public void Explicit_WireGuard_DNS_settings_are_still_included()
    {
        var draft = new RouteDraft(Address, """
            interface Wireguard1
                ip global 2
                ip name-servers
                ipv6 name-servers auto
            exit
            """);
        Assert.Equal([DisableTunnel, "interface Wireguard1 no ipv6 name-servers auto"],
            new ExternalDnsPlan(draft).Changes.Select(change => change.Disable));
    }

    [Fact]
    public void Vlan_and_wifi_uplinks_are_distinct_from_local_access_points()
    {
        const string config = """
            interface GigabitEthernet0/Vlan2
                ip address dhcp
                ip global 200
            interface WifiMaster0/WifiStation0
                security-level public
                ip address dhcp
            interface WifiMaster0/AccessPoint0
                security-level private
            interface PPPoE0
            exit
            """;
        var plan = new ResolverPlan(new RouteDraft(Address, config), Dot, true);
        Assert.Equal([Dot.AddCommand, "interface GigabitEthernet0/Vlan2 no ip dhcp client name-servers",
            "interface PPPoE0 no ipcp name-servers", "interface WifiMaster0/WifiStation0 no ip dhcp client name-servers",
            RouteDraft.InterceptCommand], plan.Steps.Select(s => s.Command));
    }

    [Fact]
    public void Existing_strict_configuration_does_not_repeat_commands()
    {
        var config = "interface PPPoE0\n    ipcp no name-servers\nexit\n" + Dot.AddCommand + "\n" + RouteDraft.InterceptCommand;
        var ex = Assert.Throws<RouterException>(() => new ResolverPlan(new RouteDraft(Address, config), Dot, true));
        Assert.Equal(RouterError.ResolverNoChanges, ex.Kind);
    }

    private const string DialUp = "interface PPPoE0\n    ip global 100\n    ipv6 name-servers auto\nexit\n";
    private const string DisablePpp = "interface PPPoE0 no ipcp name-servers";
    private const string DisableV6 = "interface PPPoE0 no ipv6 name-servers auto";
    private const string RestorePpp = "interface PPPoE0 ipcp name-servers";
    private const string RestoreV6 = "interface PPPoE0 ipv6 name-servers auto";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Strict_mode_disables_interface_dns_without_replacing_an_existing_server(bool existing)
    {
        var device = new Device(Dot, dialUp: true, existing: existing);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, device.Saved);
        await client.PrepareResolverAsync(draft, Dot, default, true);
        Assert.Empty(device.Commands);
        Assert.Equal(existing ? new[] { DisablePpp, DisableV6, RouteDraft.InterceptCommand }
            : [Dot.AddCommand, DisablePpp, DisableV6, RouteDraft.InterceptCommand], draft.ResolverCommands);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(draft.ResolverCommands.Append(Save), device.Commands);
        Assert.Contains("ipcp no name-servers", saved);
        Assert.DoesNotContain("ipv6 name-servers auto", saved);
        Assert.Contains(Dot.Upstream, saved);
    }

    [Theory]
    [InlineData("network", false)]
    [InlineData("network", true)]
    [InlineData("lost-v6", false)]
    [InlineData("rejected-v6", true)]
    public async Task Failed_uplink_changes_restore_the_exact_previous_configuration(string fault, bool existing)
    {
        var device = new Device(Dot, fault, true, existing);
        var initial = device.Saved;
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, initial);
        await client.PrepareResolverAsync(draft, Dot, default, true);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.ResolverRestored, error.Kind);
        Assert.Equal(initial, device.Running);
        Assert.Equal(initial, device.Saved);
        Assert.DoesNotContain(Save, device.Commands);
        Assert.Equal(!existing, device.Commands.Contains(Dot.RemoveCommand));
        Assert.Equal(fault != "rejected-v6", device.Commands.Contains(RestoreV6));
        Assert.Contains(RestorePpp, device.Commands);
    }

    private static readonly EncryptedResolver First = EncryptedResolver.Https("https://192.0.2.8/dns-query");
    private static readonly EncryptedResolver Second = EncryptedResolver.Https("https://192.0.2.9/dns-query");

    [AvaloniaTheory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Computer_timeout_and_router_answer_are_independent_of_manual_plan(bool complete, bool timeout, bool routerFirst)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dns-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var device = new Device(First, timeout ? "connect-timeout" : "", existing: true, second: Second,
            protectedTunnel: true, tunnelDns: !complete);
        var window = new MainWindow(path, device.Client);
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, deadline.Token);
            Click("ResolverPageButton");
            while (!Find<Button>("DnsRefresh").IsEnabled) await Task.Delay(10, deadline.Token);
            var manual = Find<Expander>("ResolverManual");
            manual.IsExpanded = true;
            Assert.Equal(complete, manual.Header!.ToString()!.Contains("необязательно"));
            Assert.Equal(!complete, Find<CheckBox>("ResolverOnly").IsVisible);
            Assert.Equal(!complete, Find<TextBlock>("ResolverWarning").IsVisible);
            Assert.Equal(!complete, Find<Button>("ResolverStage").IsVisible);
            if (routerFirst)
            {
                Click("DnsProbe");
                while (!Find<Button>("DnsProbe").IsEnabled) await Task.Delay(10, deadline.Token);
            }
            Click("ResolverTest");
            while (!Find<Button>("ResolverTest").IsEnabled) await Task.Delay(10, deadline.Token);
            Assert.False(Find<Button>("ResolverStage").IsEnabled);
            Assert.Equal(timeout, Find<Button>("ResolverProbe").IsVisible);
            var direct = Find<TextBlock>("ResolverStatus");
            if (timeout)
            {
                Assert.Contains("8 с", direct.Text);
                Assert.Contains("TCP", direct.Text);
                if (!routerFirst)
                {
                    Assert.Empty(device.ProbeHosts);
                    Click("ResolverProbe");
                    while (!Find<Button>("ResolverProbe").IsEnabled) await Task.Delay(10, deadline.Token);
                }
                var result = Find<TextBlock>("ResolverProbeResult");
                Assert.True(Find<TextBlock>("DnsProbeResult").IsVisible);
                Assert.Equal(Find<TextBlock>("DnsProbeResult").Text, result.Text);
                Assert.True(result.IsVisible);
                Assert.Contains("example.org → 203.0.113.5", result.Text);
                Assert.Contains("кеша", result.Text);
                Assert.Contains("TCP", direct.Text);
                Assert.Equal(["example.org"], device.ProbeHosts);
                Assert.False(Find<Button>("ResolverStage").IsEnabled);
                Find<TextBox>("ResolverUrl").Text = Second.Url!.AbsoluteUri;
                Assert.False(result.IsVisible);
                Assert.False(Find<Button>("ResolverProbe").IsVisible);
            }
            else Assert.Contains("example.org → 203.0.113.5", direct.Text);
            Click("ResolverStage");
            Assert.Equal(1, device.Checks);
            Assert.Empty(Find<ListBox>("PlanList").Items);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    [Fact]
    public async Task Stale_snapshot_can_show_live_dns_but_cannot_authorize_changes()
    {
        var device = new Device(First, existing: true, second: Second, protectedTunnel: true);
        using var client = device.Client(Address);
        var stale = new RouteDraft(Address, Baseline);
        var status = await client.ReadDnsStatusAsync(stale, default);
        Assert.False(status.MatchesSnapshot);
        Assert.False(status.StrictSettingsComplete);
        Assert.Equal(DnsMode.Strict, status.Mode);
        Assert.True(status.Intercept);
        Assert.Equal(2, status.Servers.Count());
        Assert.False(status.CanSwitch);
        await Assert.ThrowsAsync<RouterException>(() => client.PrepareStrictDnsAsync(stale, status, First, default));
        Assert.Throws<RouterException>(() => stale.StageDnsReturn(status, [], "PPPoE0"));
        Assert.Empty(device.Commands);
        Assert.Equal(0, device.Checks);
    }

    private static async Task CaptureDnsAsync(Window window, string name)
    {
        if (!DocumentationTests.CaptureEnabled) return;
        // Снимаем кадр после анимации раскрытия и прокрутки.
        await Task.Delay(300);
        DocumentationTests.CaptureWindow(window, name);
    }

    [AvaloniaTheory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Dns_card_fits_content_and_reflows_servers_when_resized(string language)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var device = new Device(First, existing: true, second: Second, protectedTunnel: true);
        var window = new MainWindow(path, device.Client);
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
            Find<Button>("ResolverPageButton").Press();
            while (!Find<Button>("DnsRefresh").IsEnabled) await Task.Delay(10, timeout.Token);
            Layout();
            var page = Find<ScrollViewer>("ResolverPage");
            var card = Assert.IsType<Border>(page.Content);
            var status = Find<StackPanel>("DnsStatusBlock");
            var servers = Find<Border>("DnsServersPanel");
            var advanced = Find<Expander>("DnsAdvanced");
            var manual = Find<Expander>("ResolverManual");
            Assert.True(servers.IsEffectivelyVisible);
            Assert.Contains("192.0.2.8", Find<TextBlock>("DnsServers").Text);
            Assert.Contains("192.0.2.9", Find<TextBlock>("DnsServers").Text);
            Assert.True(status.Bounds.Right < servers.Bounds.Left);
            Assert.Equal(page.Viewport.Width, card.Bounds.Width);
            Assert.True(card.Bounds.Height < page.Viewport.Height);
            Assert.False(Find<TextBlock>("ResolverDetails").IsVisible);
            Assert.True(advanced.IsVisible && manual.IsVisible);
            Assert.Equal(advanced.Bounds.Width, manual.Bounds.Width);
            await CaptureDnsAsync(window, $"dns-{language}");

            window.Width = window.MinWidth;
            Layout();
            Assert.True(status.Bounds.Bottom < servers.Bounds.Top);
            Assert.Equal(status.Bounds.Width, servers.Bounds.Width);
            Assert.Equal(page.Viewport.Width, card.Bounds.Width);
            await CaptureDnsAsync(window, $"dns-narrow-{language}");
            var collapsedHeight = card.Bounds.Height;
            advanced.IsExpanded = manual.IsExpanded = true;
            Layout();
            Assert.True(card.Bounds.Height > collapsedHeight);
            Assert.True(page.Extent.Height > page.Viewport.Height);
            Assert.Equal(page.Viewport.Width, card.Bounds.Width);
            page.ScrollToEnd();
            Layout();
            Assert.True(page.Offset.Y > 0);
            var test = Find<Button>("ResolverTest");
            var corner = test.TranslatePoint(new Point(test.Bounds.Width, test.Bounds.Height), page)!.Value;
            Assert.InRange(corner.Y, test.Bounds.Height, page.Viewport.Height);
            Assert.InRange(corner.X, test.Bounds.Width, page.Viewport.Width);
            await CaptureDnsAsync(window, $"dns-expanded-{language}");

            window.Width = 1500;
            Layout();
            Assert.True(status.Bounds.Right < servers.Bounds.Left);
            Assert.Equal(1120, card.Bounds.Width);
            page.ScrollToHome();
            Layout();
            await CaptureDnsAsync(window, $"dns-wide-{language}");
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("unsupported")]
    [InlineData("network")]
    public async Task Router_dns_probe_is_independent_of_server_diagnostics_and_manual_setup(string fault)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dns-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var device = new Device(First, fault, existing: true, second: Second, protectedTunnel: true);
        var window = new MainWindow(path, device.Client);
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
            Click("ResolverPageButton");
            while (!Find<Button>("DnsRefresh").IsEnabled) await Task.Delay(10, timeout.Token);
            if (fault == "unsupported")
            {
                Assert.Contains("Не удалось сверить", Find<TextBlock>("DnsSummary").Text);
                Assert.False(Find<Button>("DnsEnable").IsEnabled);
            }
            else
            {
                Assert.Equal(First.Url!.AbsoluteUri, Find<TextBox>("ResolverUrl").Text);
                Assert.Contains("Дополнительных изменений не требуется", Find<TextBlock>("DnsSummary").Text);
                Assert.False(Find<Border>("DnsRecommendation").IsVisible);
                Assert.False(Find<Button>("DnsEnable").IsEnabled);
            }
            Assert.False(Find<TextBlock>("DnsProbeResult").IsVisible);
            Click("DnsProbe");
            while (!Find<Button>("DnsProbe").IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Contains(fault == "network" ? "по TCP" : "example.org → 203.0.113.5", Find<TextBlock>("DnsProbeResult").Text);
            Assert.False(Find<Button>("ResolverStage").IsEnabled);
            Find<TextBox>("ResolverUrl").Text = Second.Url!.AbsoluteUri;
            Click("DnsRefresh");
            while (!Find<Button>("DnsRefresh").IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.False(Find<TextBlock>("DnsProbeResult").IsVisible);
            Assert.Equal(Second.Url.AbsoluteUri, Find<TextBox>("ResolverUrl").Text);
            Assert.Empty(device.Commands);
            Assert.Equal(0, device.Checks);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cached")]
    [InlineData("network")]
    [InlineData("concurrent-query")]
    [InlineData("busy-once")]
    [InlineData("cached-once")]
    public async Task Strict_interface_change_checks_the_router_even_when_direct_DNS_is_blocked(string fault)
    {
        var device = new Device(First, fault, existing: true, second: Second, protectedTunnel: true, tunnelDns: true);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, device.Saved);
        var status = await client.ReadDnsStatusAsync(draft, default);
        var check = await client.PrepareStrictDnsAsync(draft, status, Dot, default);
        if (fault == "network")
        {
            Assert.Equal("DnsProbeFailed", check.Error);
            Assert.Empty(device.Commands);
            Assert.Equal(0, draft.PlanCount);
            return;
        }
        Assert.Null(check.Error);
        Assert.Equal(Address.Host, check.Endpoint);
        if (fault is "concurrent-query" or "cached")
        {
            var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
            Assert.Equal(RouterError.ResolverRestored, error.Kind);
            Assert.Equal(fault == "cached" ? DnsFailure.Cached : DnsFailure.Traffic, error.DnsFailure);
            Assert.Equal(["example.org", "example.net", "example.com"], device.ProbeHosts);
            Assert.Equal(device.Saved, device.Running);
            Assert.Equal([DisableTunnel, "interface Wireguard1 ip name-servers"], device.Commands);
            return;
        }
        await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(0, device.Checks);
        Assert.Equal([DisableTunnel, Save], device.Commands);
        Assert.Equal(fault is "busy-once" or "cached-once" ? new[] { "example.org", "example.net", "example.com" } :
            ["example.org", "example.net"], device.ProbeHosts);
        Assert.Contains("no ip name-servers", device.Saved);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Quick_dns_respects_pending_previews_and_cannot_be_interrupted_by_closing(bool preview)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dns-{Guid.NewGuid():N}");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new Device(First, preview ? "duplicates" : "", existing: true, second: Second,
            protectedTunnel: true, tunnelDns: true) { CommandGate = gate.Task };
        var window = new MainWindow(path, device.Client);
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
            if (preview)
            {
                await window.AnalyzeRoutesAsync();
                window.UpdateLayout();
                var items = Find<ItemsControl>("DetailedAnalysisRows");
                var repeat = Assert.Single(items.Items.Cast<RouteAnalysisRow>(), row => row.CanPreviewDuplicate);
                items.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.DataContext, repeat) &&
                    Equals(button.Content, repeat.DuplicateCaption)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Click("ResolverPageButton");
            while (!Find<Button>("DnsRefresh").IsEnabled || !Find<Border>("DnsRecommendation").IsVisible)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(!preview, Find<Button>("DnsEnable").IsEnabled);
            Click("DnsEnable");
            if (preview)
            {
                Assert.True(Assert.Single(Find<ListBox>("PlanList").Items.Cast<PlanRow>()).IsDuplicatePreview);
                Assert.Empty(device.ProbeHosts);
                Assert.Empty(device.Commands);
                return;
            }
            await device.CommandStarted.Task.WaitAsync(timeout.Token);
            window.Close();
            Assert.True(window.IsVisible);
            gate.SetResult();
            while (!Find<Button>("DnsRefresh").IsEnabled || !Find<ScrollViewer>("ResolverPage").IsVisible)
                await Task.Delay(10, timeout.Token);
            Assert.Equal([DisableTunnel, Save], device.Commands);
            window.Close();
            Assert.False(window.IsVisible);
        }
        finally { gate.TrySetResult(); if (window.IsVisible) window.Close(); File.Delete(path); }
    }

    [AvaloniaTheory]
    [InlineData("ignored", "не совпали с планом")]
    [InlineData("cached", "из кеша")]
    [InlineData("command-error", "не подтвердил выполнение команды")]
    [InlineData("concurrent-query", "несколько запросов")]
    public async Task Failed_quick_change_shows_the_cause_and_leaves_no_pending_plan(string fault, string reason)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dns-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var device = new Device(First, fault, existing: true, second: Second, protectedTunnel: true, tunnelDns: true);
        var initial = device.Saved;
        var window = new MainWindow(path, device.Client);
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
            Click("ResolverPageButton");
            while (!Find<Button>("DnsEnable").IsEnabled) await Task.Delay(10, timeout.Token);
            Click("DnsEnable");
            var rollback = Find<TextBlock>("DnsRollback");
            while (!rollback.IsVisible || !Find<Button>("DnsRefresh").IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Contains(reason, rollback.Text);
            Assert.Contains("Изменения не сохранены", rollback.Text);
            Assert.True(Find<ScrollViewer>("ResolverPage").IsVisible);
            Assert.False(Find<Grid>("PlanPage").IsVisible);
            Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.Empty(Find<ListBox>("PlanList").Items);
            Assert.Equal(initial, device.Running);
            Assert.Equal(initial, device.Saved);
            Assert.Single(device.Commands, command => command == DisableTunnel);
            Assert.DoesNotContain(Save, device.Commands);
            Click("DnsRefresh");
            Assert.False(rollback.IsVisible);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    [Fact]
    public async Task Two_encrypted_servers_and_an_idle_tunnel_are_strict_without_any_probe_or_write()
    {
        var device = new Device(First, existing: true, second: Second, protectedTunnel: true);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, device.Saved);
        var status = await client.ReadDnsStatusAsync(draft, default);
        Assert.Equal(DnsMode.Strict, status.Mode);
        Assert.Equal(2, status.Servers.Count());
        Assert.Equal(0, status.PlainCount);
        Assert.True(status.Intercept);
        Assert.Empty(status.Interfaces);
        Assert.True(status.StrictSettingsComplete);
        Assert.False(status.CanSwitch);
        await Assert.ThrowsAsync<RouterException>(() => client.PrepareStrictDnsAsync(draft, status, Dot, default));
        var error = Assert.Throws<RouterException>(() => new ResolverPlan(draft, First, true));
        Assert.Equal(RouterError.ResolverNoChanges, error.Kind);
        Assert.Empty(draft.ResolverCommands);
        Assert.Equal(0, device.Checks);
        Assert.Empty(device.Commands);
    }

    [Theory]
    [InlineData("")]
    [InlineData("network")]
    [InlineData("second-failed")]
    [InlineData("both-replied")]
    public async Task Mixed_mode_preserves_both_servers_and_verifies_one_answer_before_save(string fault)
    {
        var device = new Device(First, fault, dialUp: true, existing: true, second: Second);
        using var client = device.Client(Address);
        var initial = device.Saved;
        var draft = new RouteDraft(Address, initial);
        var status = await client.ReadDnsStatusAsync(draft, default);
        Assert.Equal(DnsMode.Mixed, status.Mode);
        Assert.True(status.CanSwitch);
        var check = await client.PrepareStrictDnsAsync(draft, status, Dot, default);
        if (fault == "second-failed")
        {
            Assert.NotNull(check.Error);
            Assert.Empty(device.Commands);
            Assert.Equal(0, draft.PlanCount);
            return;
        }
        Assert.Null(check.Error);
        Assert.Equal([DisablePpp, DisableV6, RouteDraft.InterceptCommand], draft.ResolverCommands);
        if (fault != "")
        {
            var ex = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
            Assert.Equal(RouterError.ResolverRestored, ex.Kind);
            Assert.Equal(initial, device.Running);
            Assert.Equal(initial, device.Saved);
            Assert.DoesNotContain(Save, device.Commands);
            return;
        }
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(4, device.Checks);
        Assert.Equal([DisablePpp, DisableV6, RouteDraft.InterceptCommand, Save], device.Commands);
        Assert.Contains(Second.Upstream, saved);
        Assert.Contains(First.Upstream, saved);
        var after = await client.ReadDnsStatusAsync(new RouteDraft(Address, saved), default);
        Assert.Equal(DnsMode.Strict, after.Mode);
        Assert.False(after.CanSwitch);
    }

    [Fact]
    public async Task Quick_setup_requires_the_same_snapshot_and_an_empty_plan_before_testing()
    {
        var device = new Device(First);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, device.Saved);
        var status = await client.ReadDnsStatusAsync(draft, default);
        Assert.Equal(DnsMode.Unprotected, status.Mode);
        var other = new RouteDraft(Address, device.Saved);
        var mismatch = await Assert.ThrowsAsync<RouterException>(() => client.PrepareStrictDnsAsync(other, status, First, default));
        Assert.Equal(RouterError.StateMismatch, mismatch.Kind);
        Assert.True(draft.StageAddition("203.0.113.7", "ISP"));
        await Assert.ThrowsAsync<RouterException>(() => client.PrepareStrictDnsAsync(draft, status, First, default));
        Assert.Equal(1, draft.PlanCount);
        Assert.Equal(0, device.Checks);
        Assert.Empty(device.Commands);
    }

    [Fact]
    public async Task Unexpected_upstream_and_remote_session_block_quick_setup()
    {
        var device = new Device(First, "wrong-second", existing: true, second: Second);
        foreach (var address in new[] { Address, new Uri("https://remote.example") })
        {
            using var client = device.Client(address);
            var draft = new RouteDraft(address, device.Saved);
            await Assert.ThrowsAsync<RouterException>(() => client.ReadDnsStatusAsync(draft, default));
        }
        Assert.Empty(device.Commands);
        Assert.Equal(0, device.Checks);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_click_enables_strict_mode_without_a_second_confirmation(bool mixed)
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var fallback = EncryptedResolver.Https("https://1.1.1.1/dns-query");
        var device = new Device(mixed ? First : fallback, dialUp: true, existing: mixed, second: mixed ? Second : null);
        var window = new MainWindow(path, device.Client);
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("ResolverPageButton");
            var enable = window.FindControl<Button>("DnsEnable")!;
            while (!enable.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Empty(device.Commands);
            Assert.Equal(0, device.Checks);
            var preview = window.FindControl<TextBlock>("DnsPreview")!.Text!;
            Assert.Contains("PPPoE0", preview);
            Assert.Equal(!mixed, preview.Contains(fallback.Url!.AbsoluteUri));
            window.UpdateLayout();
            Assert.Equal(mixed, window.FindControl<Border>("DnsServersPanel")!.IsVisible);
            if (!mixed)
                Assert.Equal(window.FindControl<Grid>("DnsFacts")!.Bounds.Width, window.FindControl<StackPanel>("DnsStatusBlock")!.Bounds.Width);
            await CaptureDnsAsync(window, mixed ? "dns-mixed" : "dns-unprotected");
            Click("DnsEnable");
            Click("DnsEnable");
            while (!device.Commands.Contains(Save) || !window.FindControl<ScrollViewer>("ResolverPage")!.IsVisible ||
                !window.FindControl<Button>("DnsRefresh")!.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Equal(mixed ? new[] { DisablePpp, DisableV6, RouteDraft.InterceptCommand, Save } :
                [fallback.AddCommand, DisablePpp, DisableV6, RouteDraft.InterceptCommand, Save], device.Commands);
            Assert.False(window.FindControl<Border>("DnsRecommendation")!.IsVisible);
            Assert.False(enable.IsEnabled);
            Assert.False(window.FindControl<Expander>("DnsAdvanced")!.IsExpanded);
            Assert.True(window.FindControl<Button>("DnsRestore")!.IsEnabled);
            Assert.True(window.FindControl<Button>("DnsAllowProvider")!.IsEnabled);
            var saved = device.Saved;
            device.Commands.Clear();
            window.FindControl<Expander>("DnsAdvanced")!.IsExpanded = true;
            Click(mixed ? "DnsAllowProvider" : "DnsRestore");
            Assert.Empty(device.Commands);
            Assert.Equal(saved, device.Saved);
            Assert.True(window.FindControl<Grid>("PlanPage")!.IsVisible);
            Assert.Equal(window.FindControl<TextBlock>("DnsReturnWarning")!.Text,
                window.FindControl<TextBlock>("PlanSummary")!.Text);
            Click("ApplyPlanButton");
            while (window.FindControl<ListBox>("PlanList")!.ItemCount > 0) await Task.Delay(10, timeout.Token);
            Assert.Equal(mixed ? new[] { RestorePpp, Save } :
                [RestoreV6, RestorePpp, "no " + RouteDraft.InterceptCommand, fallback.RemoveCommand, Save], device.Commands);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".dns-*.json"));
        }
        finally { window.Close(); File.Delete(path); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Restore_point_recovers_only_the_last_changes_and_rolls_back_failed_return(bool existing, bool failed)
    {
        var device = new Device(First, dialUp: true, existing: existing, second: existing ? Second : null);
        using var client = device.Client(Address);
        var initial = device.Saved;
        var draft = new RouteDraft(Address, initial);
        await client.PrepareResolverAsync(draft, First, default, true);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        var strict = new RouteDraft(Address, saved);
        var data = draft.CreateDnsRestorePoint(strict);
        Assert.DoesNotContain("https://", System.Text.Encoding.UTF8.GetString(data));
        Assert.False(new RouteDraft(new Uri("http://192.168.1.2"), saved).CanRestoreDns(data));
        Assert.False(new RouteDraft(Address, saved + "\nother change").CanRestoreDns(data));
        Assert.False(strict.CanRestoreDns("{"u8));
        Assert.False(strict.CanRestoreDns(System.Text.Encoding.UTF8.GetBytes(
            System.Text.Encoding.UTF8.GetString(data).Replace("ipcp name-servers", "shutdown"))));
        Assert.True(strict.CanRestoreDns(data));
        device.Commands.Clear();
        var checks = device.Checks;
        var status = await client.ReadDnsStatusAsync(strict, default);
        strict.StageDnsReturn(status, data);
        Assert.Empty(device.Commands);
        Assert.True(strict.ReturningDns);
        Assert.False(strict.AllowingProviderDns);
        device.FailQuery = failed;
        if (failed)
        {
            var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(strict, null, default));
            Assert.Equal(RouterError.ResolverRestored, error.Kind);
            Assert.Equal(saved, device.Saved);
            Assert.Equal(saved, device.Running);
            Assert.DoesNotContain(Save, device.Commands);
        }
        else
        {
            Assert.Equal(initial, await client.ApplyRoutesAsync(strict, null, default));
            Assert.Equal(!existing, device.Commands.Contains(First.RemoveCommand));
        }
        Assert.Equal(checks, device.Checks);
    }

    [Fact]
    public void Restore_preserves_unrelated_routes_and_reinstates_bound_dns_without_touching_other_settings()
    {
        const string manual = "ip name-server 192.0.2.53 \"\" on PPPoE0";
        var initial = DialUp + Baseline + "\n" + manual + "\n" + RouteDraft.InterceptCommand + "\n" + First.AddCommand;
        var draft = new RouteDraft(Address, initial);
        var plan = new ResolverPlan(draft, First, true);
        var strict = initial.Replace("ipv6 name-servers auto", "ipcp no name-servers").Replace(manual + "\n", "");
        var data = plan.MakeRestorePoint(draft, new RouteDraft(Address, strict));
        const string route = "\nip route 203.0.113.0 255.255.255.0 PPPoE0";
        var later = new RouteDraft(Address, strict + route);
        var reverse = ResolverPlan.Restore(later, data);
        Assert.Equal([manual, RestoreV6, RestorePpp], reverse.Steps.Select(s => s.Command));
        var original = new RouterClient.ConfigurationState(later.Baseline);
        Assert.True(reverse.Matches(initial + route, reverse.Steps.Count, original));
        Assert.False(reverse.Matches(initial, reverse.Steps.Count, original));
    }

    [Fact]
    public async Task Provider_return_requires_a_plain_server_and_does_not_fall_back_automatically()
    {
        var device = new Device(First, dialUp: true, existing: true);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, device.Saved);
        await client.PrepareResolverAsync(draft, First, default, true);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        device.Commands.Clear();
        var strict = new RouteDraft(Address, saved);
        var status = await client.ReadDnsStatusAsync(strict, default);
        Assert.Equal(["PPPoE0"], status.ProviderInterfaces);
        Assert.Throws<RouterException>(() => strict.StageDnsReturn(status, [], "Wireguard1"));
        strict.StageDnsReturn(status, [], "PPPoE0");
        Assert.Empty(device.Commands);
        device.HideProvider = true;
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(strict, null, default));
        Assert.Equal(RouterError.ResolverRestored, error.Kind);
        Assert.Equal([RestorePpp, DisablePpp], device.Commands);
        Assert.Equal(saved, device.Running);
    }

    [Fact]
    public void Provider_choice_excludes_private_networks_and_tunnels_even_with_global_routes()
    {
        var draft = new RouteDraft(Address, """
            interface Bridge0
                security-level private
                ip address dhcp
                ip no name-servers
            interface GigabitEthernet0/Vlan4
                security-level public
                ip address dhcp
                ip no name-servers
            interface PPPoE0
                ip global 100
                ip no name-servers
            interface Wireguard1
                ip global 2
                ip no name-servers
            interface OpenVPN1
                ip global 5
                openvpn no name-servers
            """);
        Assert.Equal(["interface GigabitEthernet0/Vlan4 ip name-servers", "interface PPPoE0 ip name-servers"],
            new ExternalDnsPlan(draft).Provider.Select(c => c.Restore));
    }

    private sealed class Device(EncryptedResolver resolver, string fault = "", bool dialUp = false, bool existing = false,
        EncryptedResolver? second = null, bool protectedTunnel = false, bool tunnelDns = false) : HttpMessageHandler
    {
        public Task? CommandGate { get; init; }
        public TaskCompletionSource CommandStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private const string Duplicates = "\nip route 203.0.113.0/24 ISP\nip route 203.0.113.0/24 ISP";
        private const string Tunnel = "interface Wireguard1\n    ip global 2\n    ip igmp upstream\nexit\n";
        private static string TunnelConfig(bool enabled) => enabled ? Tunnel.Replace("exit", "    ip name-servers\nexit") : Tunnel;
        private string tunnelConfig = protectedTunnel ? TunnelConfig(tunnelDns) : "";
        private int queries, publishedQueries, staleReads;
        public int DelayedReads { get; init; }
        public int WaitingReads { get; private set; }
        public Action? OnWaitingRead { get; init; }
        private bool installed = existing, intercept = protectedTunnel, pppDisabled, ipv6Disabled;
        public int Checks { get; private set; }
        public List<string> ProbeHosts { get; } = [];
        public bool FailQuery { get; set; }
        public bool HideProvider { get; set; }
        public string Saved { get; private set; } = (dialUp ? DialUp : "") +
            (protectedTunnel ? TunnelConfig(tunnelDns) : "") + Config(existing, resolver, second, protectedTunnel)
            + (fault == "duplicates" ? Duplicates : "");
        private static string Config(bool installed, EncryptedResolver first, EncryptedResolver? other, bool intercept) =>
            installed ? Baseline.Replace("\n    route", "\n    " + first.Upstream +
                (other != null ? "\n    " + other.Upstream : "") +
                (intercept ? "\n    intercept enable" : "") + "\n    route") : Baseline;

        public string Running => (dialUp ? DialUp.Replace("    ipv6 name-servers auto\n",
            (pppDisabled ? "    ipcp no name-servers\n" : "") + (ipv6Disabled ? "" : "    ipv6 name-servers auto\n")) : "")
            + tunnelConfig + Config(installed, resolver, second, intercept)
            + (fault == "duplicates" ? Duplicates : "")
            + (fault == "stale" || installed && fault == "other-edit" ? "\nforeign" : "");
        public List<string> Commands { get; } = [];

        public RouterClient Client(Uri address) => new(address, this)
        {
            ProxyPollInterval = TimeSpan.Zero,
            CheckResolver = (value, _) =>
            {
                Assert.Equal(second != null && Checks % 2 == 1 ? second.AddCommand : resolver.AddCommand, value.AddCommand);
                Checks++;
                if (fault == "connect-timeout") return Task.FromResult(new ResolverCheck("ResolverTimeout", null, null, 8024));
                return Task.FromResult(fault == "failed" || fault == "recheck" && Checks > 1 || fault == "second-failed" && Checks == 2 ?
                    new ResolverCheck("ResolverNetwork", null, null, 5) :
                    new ResolverCheck(null, "192.0.2.8", IPAddress.Parse("203.0.113.5"), 5));
            },
            QueryProxy = (ip, host, _) =>
            {
                Assert.Equal(Address.Host, ip.ToString());
                Assert.True(installed || dialUp && !pppDisabled);
                ProbeHosts.Add(host);
                if (fault == "network" || FailQuery) throw new IOException();
                queries++;
                staleReads = DelayedReads;
                return Task.FromResult(IPAddress.Parse("203.0.113.5"));
            }
        };

        private object Statistics()
        {
            if (fault == "unsupported") return new { message = "n/a" };
            if (staleReads > 0)
            {
                staleReads--;
                WaitingReads++;
                OnWaitingRead?.Invoke();
            }
            else publishedQueries = queries;
            int received = publishedQueries * (fault == "concurrent-query" ? 2 : 1);
            if (fault == "busy-once" && publishedQueries >= 2) received++;
            int forwarded = fault == "cached" ? 0 : fault == "cached-once" && publishedQueries >= 2 ? publishedQueries - 1 : publishedQueries;
            bool plaintext = fault == "plaintext" || fault == "late-plaintext" && publishedQueries > 0;
            int plain = publishedQueries > 0 && (plaintext || !installed || dialUp && !pppDisabled) ? 1 : 0;
            int secure = forwarded - plain;
            var text = $"Total incoming requests: {received}\nProxy requests sent: {forwarded}\nDNS Servers\n" +
                "Ip Port R.Sent A.Rcvd NX.Rcvd\n";
            var source = fault == "changed-servers" && Checks > 1 ? "192.0.2.5" : "192.0.2.4";
            if (!installed || plaintext || dialUp && !pppDisabled && !HideProvider) text += $"{source} 53 {plain} {plain} 0\n";
            var result = new Dictionary<string, object>();
            if (installed)
            {
                if (second != null)
                {
                    int first = fault == "both-replied" ? secure : 0;
                    text += $"127.0.0.1 40500 {first} {first} 0\n127.0.0.1 40501 {secure} {secure} 0\n";
                    result["server-https"] = new[] {
                        new { uri = (fault == "wrong-second" ? resolver : second).Url!.AbsoluteUri, format = "dnsm" },
                        new { uri = resolver.Url!.AbsoluteUri, format = "dnsm" } };
                }
                else text += $"127.0.0.1 40500 {secure} {secure} 0\n";
                if (second == null && resolver.Url != null) result["proxy-https"] = new Dictionary<string, object>
                    { ["server-https"] = new[] { new { uri = resolver.Url.AbsoluteUri, format = "dnsm" } } };
                else if (resolver.Url == null) result["proxy-tls"] = new Dictionary<string, object>
                    { ["server-tls"] = new[] { new { address = "192.0.2.8", port = 853,
                        sni = fault == "wrong-server" ? "wrong.example" : resolver.Name } } };
            }
            result["proxy-stat"] = text;
            return result;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt": response.Content = new StringContent(Saved); break;
                case "/rci/show/running-config": response.Content = JsonContent.Create(new { message = Running.Split('\n') }); break;
                case "/rci/show/dns-proxy": response.Content = JsonContent.Create(Statistics()); break;
                case "/rci/":
                    using (var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = json!.RootElement.GetProperty("parse").GetString()!;
                        Commands.Add(command);
                        if (CommandGate is { } gate)
                        {
                            CommandStarted.TrySetResult();
                            await gate.WaitAsync(token);
                        }
                        if (command == resolver.AddCommand) installed = true;
                        else if (command == resolver.RemoveCommand) installed = false;
                        else if (command == RouteDraft.InterceptCommand) intercept = fault != "reject-intercept";
                        else if (command == "no " + RouteDraft.InterceptCommand) intercept = false;
                        else if (command == DisablePpp) pppDisabled = true;
                        else if (command == RestorePpp) pppDisabled = false;
                        else if (command == RestoreV6) ipv6Disabled = false;
                        else if (command == DisableV6)
                        {
                            ipv6Disabled = fault != "rejected-v6";
                            if (fault == "lost-v6") throw new HttpRequestException();
                        }
                        else if (command == DisableTunnel)
                        {
                            if (fault == "command-error")
                            {
                                response.Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "error" } } } });
                                return response;
                            }
                            if (fault != "ignored") tunnelConfig = Tunnel.Replace("exit", "    no ip name-servers\nexit");
                        }
                        else if (command == "interface Wireguard1 ip name-servers") tunnelConfig = TunnelConfig(tunnelDns);
                        else if (command == Save) { Saved = Running; queries = 0; }
                        else Assert.Fail("Unexpected command.");
                    }
                    response.Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } });
                    break;
                default: Assert.Fail("Unexpected request."); break;
            }
            return response;
        }
    }
}
