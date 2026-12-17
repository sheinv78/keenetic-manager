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

public class DomainZoneTests
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private const string Config = """
        interface Wireguard0
            wireguard peer example
                allow-ips 0.0.0.0/0
            !
        !
        interface ISP
            ip global 100
        !
        interface Bridge0
            security-level private
        !
        interface WifiMaster0
        !
        interface GigabitEthernet0
        !
        interface OpenVPN0
        !
        dns-proxy
            cache-size 100
        exit
        """;
    private const string Inside = "cdn.www.example.ru";
    private const string Outside = "example.ru.test";
    private const string Examples = Inside + "\n" + Outside;
    private const string DirectIp = "203.0.113.8";
    private const string OtherIp = "198.51.100.4";
    private static readonly ActiveRoute[] Paths =
        [new("0.0.0.0/0", "Wireguard0", "", 10), new("192.0.2.0/24", "ISP", "", 10)];

    private static Task<IPAddress[]> Resolve(string name, CancellationToken token) =>
        Task.FromResult(new[] { IPAddress.Parse(name == Inside ? DirectIp : OtherIp) });

    [Theory]
    [InlineData(".RU.", "ru")]
    [InlineData(".рф", "xn--p1ai")]
    [InlineData("Пример.РФ", "xn--e1afmkfd.xn--p1ai")]
    public void Suffix_is_canonical(string text, string expected) =>
        Assert.Equal(expected, DomainZonePlan.NormalizeSuffix(text));

    [Theory]
    [InlineData(".")]
    [InlineData("..ru")]
    [InlineData("*.ru")]
    [InlineData("ru..")]
    [InlineData("ru\nsystem reboot")]
    [InlineData("192.0.2.1")]
    [InlineData("ru/example")]
    public void Invalid_suffix_cannot_form_a_command(string value) =>
        Assert.Throws<InvalidDataException>(() => DomainZonePlan.NormalizeSuffix(value));

    [Theory]
    [InlineData("Bridge0")]
    [InlineData("WifiMaster0")]
    [InlineData("GigabitEthernet0")]
    [InlineData("OpenVPN0")]
    public async Task Only_a_provider_can_be_the_direct_exit(string exit)
    {
        var draft = new RouteDraft(Address, Config);
        var (_, issue) = await draft.StageZoneAsync("ru", "Wireguard0", exit, Examples, Paths,
            (_, _) => throw new InvalidOperationException(), default);
        Assert.Equal("ZoneSetup", issue);
        Assert.Null(draft.Zone);
    }

    [Theory]
    [InlineData("IKEv1")]
    [InlineData("IKEv1Client0")]
    [InlineData("IKEv2Client0")]
    [InlineData("ikev2client12")]
    public async Task Ike_clients_are_tunnels_even_when_configured_as_internet_uplinks(string exit)
    {
        var draft = new RouteDraft(Address, Config + $"\ninterface {exit}\n    ip global 50\nexit");
        Assert.Contains(exit, draft.ServiceTunnels);
        Assert.DoesNotContain(exit, draft.ServiceProviders);
        var (_, issue) = await draft.StageZoneAsync("ru", "Wireguard0", exit, Examples, Paths,
            (_, _) => throw new InvalidOperationException(), default);
        Assert.Equal("ZoneSetup", issue);
        Assert.Null(draft.Zone);
    }

    [Fact]
    public async Task Zone_matches_whole_labels_and_is_an_exclusive_undoable_plan()
    {
        var draft = new RouteDraft(Address, Config);
        var (preview, issue) = await draft.StageZoneAsync(".ru", "Wireguard0", "ISP", Examples, Paths, Resolve, default);
        Assert.Null(issue);
        Assert.Same(preview, draft.Zone);
        Assert.True(preview!.Matches("RU."));
        Assert.True(preview.Matches("one.two.three.Ru"));
        Assert.False(preview.Matches("a.notru"));
        Assert.False(preview.Matches(Outside));
        Assert.False(draft.StageAddition("192.0.2.6", "ISP"));
        Assert.Equal(1, draft.PlanCount);
        draft.Undo(0);
        Assert.Null(draft.Zone);
        Assert.Equal(0, draft.PlanCount);
    }

    [Theory]
    [InlineData("shared", "ZoneShared")]
    [InlineData("missing", "ZoneSamples")]
    [InlineData("outside", "ZoneSamples")]
    [InlineData("manual", "ZoneStatic")]
    [InlineData("managed", "ZoneStatic")]
    [InlineData("existing", "ZoneExisting")]
    [InlineData("vpn-down", "ZoneDefault")]
    [InlineData("partial", "ZoneDefault")]
    [InlineData("ambiguous", "ZonePath")]
    public async Task Unsafe_samples_or_routing_block_the_plan(string scenario, string expected)
    {
        var config = scenario switch
        {
            "manual" => Config + "\nip route 203.0.113.0/24 ISP",
            "managed" => Config + "\nip route 203.0.113.8/32 Wireguard0 !KM:Work",
            "existing" => Config + "\ndns-proxy route object-group other ISP auto",
            "partial" => Config.Replace("0.0.0.0/0", "0.0.0.0/1"),
            _ => Config
        };
        ActiveRoute[] active = scenario switch
        {
            "vpn-down" => [Paths[1]],
            "ambiguous" => [.. Paths, new(DirectIp + "/32", "ISP", "", 1), new(DirectIp + "/32", "Wireguard0", "", 2)],
            _ => Paths
        };
        var draft = new RouteDraft(Address, config);
        var (_, issue) = await draft.StageZoneAsync("ru", "Wireguard0", "ISP", scenario == "outside" ? Outside : Examples,
            active, (name, token) => scenario == "missing" ? Task.FromResult(Array.Empty<IPAddress>()) :
                Resolve(scenario == "shared" ? Inside : name, token), default);
        Assert.Equal(expected, issue);
        Assert.Equal(0, draft.PlanCount);
    }

    [Theory]
    [InlineData("changed", 0, RouterError.ZonePreflight)]
    [InlineData("rejected", 1, RouterError.ZoneRestored)]
    [InlineData("no-path", 4, RouterError.ZoneRestored)]
    [InlineData("other-edit", 2, RouterError.StateMismatch)]
    public async Task Failure_does_not_save_or_overwrite_other_changes(string fault, int count, RouterError expected)
    {
        var device = new ZoneDevice(fault);
        using var client = new RouterClient(Address, device);
        var draft = new RouteDraft(Address, Config);
        bool changed = false;
        await draft.StageZoneAsync(".ru", "Wireguard0", "ISP", Examples, Paths,
            (name, token) => Resolve(changed ? Outside : name, token), default);
        changed = fault == "changed";
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(expected, error.Kind);
        Assert.Equal(count, device.Commands.Count);
        Assert.Equal(Config, device.Saved);
        if (fault == "other-edit") Assert.Contains("foreign", device.Running);
        else Assert.Equal(Config, device.Running);
    }

    [AvaloniaFact]
    public async Task Provider_default_explains_why_a_vpn_exception_is_unavailable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"zone-{Guid.NewGuid():N}");
        var device = new ZoneDevice("provider-default");
        var window = new MainWindow(path, address => new RouterClient(address, device));
        window.Show();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("ZonesPageButton");
            while (!window.FindControl<Button>("ZoneRefresh")!.IsVisible) await Task.Delay(10, timeout.Token);
            Assert.Contains("ISP", window.FindControl<TextBlock>("ZoneIntro")!.Text);
            Assert.False(window.FindControl<StackPanel>("ZoneForm")!.IsVisible);
            Assert.False(window.FindControl<Button>("ZoneStage")!.IsEnabled);
            window.UpdateLayout();
            var page = window.FindControl<ScrollViewer>("ZonesPage")!;
            var card = Assert.IsType<Border>(page.Content);
            Assert.Equal(page.Viewport.Width, card.Bounds.Width);
            Assert.True(card.Bounds.Height < page.Viewport.Height);
            DocumentationTests.CaptureWindow(window, "zones-provider");
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [AvaloniaFact]
    public async Task Only_an_explicit_default_policy_choice_and_approved_plan_can_install_a_zone()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var device = new ZoneDevice("success");
        var window = new MainWindow(path, address => new RouterClient(address, device), resolveDomain: Resolve);
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("ZonesPageButton");
            var provider = window.FindControl<ComboBox>("ZoneDirect")!;
            Assert.Equal("ISP", Assert.Single(provider.Items.Cast<string>()));
            Assert.Equal("ISP", provider.SelectedItem);
            Assert.False(provider.IsVisible);
            Assert.Equal("ISP", window.FindControl<TextBlock>("ZoneDirectCaption")!.Text);
            window.FindControl<TextBox>("ZoneExamples")!.Text = Examples;
            var stage = window.FindControl<Button>("ZoneStage")!;
            Assert.False(stage.IsEnabled);
            window.FindControl<CheckBox>("ZoneGlobal")!.IsChecked = true;
            Assert.True(stage.IsEnabled);
            Click("ZoneStage");
            var list = window.FindControl<ListBox>("PlanList")!;
            while (list.ItemCount == 0) await Task.Delay(10, timeout.Token);
            var row = Assert.IsType<PlanRow>(list.Items[0]);
            Assert.Contains("include ru", row.Commands);
            Assert.Contains(DirectIp + " → ISP", row.Commands);
            Assert.Contains(OtherIp + " → Wireguard0", row.Commands);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            while (list.ItemCount != 0) await Task.Delay(10, timeout.Token);
            Assert.Equal(3, device.Commands.Count);
            Assert.EndsWith(" include ru", device.Commands[0]);
            Assert.StartsWith("dns-proxy route object-group KMZone", device.Commands[1]);
            Assert.Equal("system configuration save", device.Commands[2]);
            Assert.Contains("include ru", device.Saved);
            Assert.Equal(device.Saved, device.Running);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [Theory]
    [InlineData("net", ".ru", false)]
    [InlineData("ru", ".ru", true)]
    [InlineData("ru", "example.ru", true)]
    [InlineData("example.ru", ".ru", true)]
    public async Task Existing_rules_allow_only_independent_zones(string existing, string requested, bool conflict)
    {
        var first = new RouteDraft(Address, Config);
        var (preview, _) = await first.StageZoneAsync(existing, "Wireguard0", "ISP",
            "site." + existing + "\nexample.org", Paths, (name, token) =>
                Resolve(name == "example.org" ? Outside : Inside, token), default);
        Assert.NotNull(first.Zone);
        var config = Config.Replace("cache-size 100", $"cache-size 100\n    route object-group {preview!.Group} ISP auto") +
            $"\nobject-group fqdn {preview.Group}\n    include {existing}\nexit";
        var draft = new RouteDraft(Address, config);
        var (_, issue) = await draft.StageZoneAsync(requested, "Wireguard0", "ISP", Examples, Paths, Resolve, default);
        Assert.Equal(conflict ? "ZoneExisting" : null, issue);
        Assert.Equal(!conflict, draft.Zone != null);
    }

    private sealed class ZoneDevice(string scenario) : HttpMessageHandler
    {
        private string? group;
        private bool installed;
        public string Saved { get; private set; } = Config;
        public string Running => (installed ? Config.Replace("cache-size 100",
            $"cache-size 100\n    route object-group {group} ISP auto") : Config) +
            (group == null ? "" : $"\nobject-group fqdn {group}\n    include ru\nexit") +
            (scenario == "other-edit" && installed ? "\nforeign" : "");
        public List<string> Commands { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt": response.Content = new StringContent(Saved); break;
                case "/rci/show/running-config": response.Content = JsonContent.Create(new { message = Running.Split('\n') }); break;
                case "/rci/show/ip/route":
                    var paths = Paths.ToList();
                    if (scenario == "provider-default") paths[0] = paths[0] with { Exit = "ISP" };
                    if (installed && scenario != "no-path") paths.Add(new(DirectIp + "/32", "ISP", "", 1));
                    response.Content = JsonContent.Create(paths.Select(p => new { destination = p.Network, @interface = p.Exit }));
                    break;
                case "/rci/":
                    using (var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = body!.RootElement.GetProperty("parse").GetString()!;
                        Commands.Add(command);
                        if (command.StartsWith("object-group fqdn "))
                        {
                            if (scenario != "rejected") group = command.Split(' ')[2];
                        }
                        else if (command == $"dns-proxy route object-group {group} ISP auto") installed = true;
                        else if (command == $"no dns-proxy route object-group {group} ISP") installed = false;
                        else if (command == $"no object-group fqdn {group}") group = null;
                        else if (command == "system configuration save") Saved = Running;
                        else Assert.Fail("Unexpected command.");
                    }
                    response.Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } });
                    break;
                default: Assert.Fail("Unexpected endpoint."); break;
            }
            return response;
        }
    }
}
