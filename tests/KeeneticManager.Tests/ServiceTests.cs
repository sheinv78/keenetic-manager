using System.Net;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ServiceTests
{
    private const string Baseline = "interface ISP\ninterface Wireguard0\nip route default ISP";
    private const string List = """
        # test
        route add 192.0.2.0 mask 255.255.255.0 0.0.0.0
        route add 192.0.2.7 mask 255.255.255.255 0.0.0.0
        route add 203.0.113.1 mask 255.255.255.255 0.0.0.0
        """;
    private static readonly Uri Address = new("http://192.0.2.1");

    [Theory]
    [InlineData("route add 0.0.0.0 mask 0.0.0.0 0.0.0.0")]
    [InlineData("route add 192.0.2.0 mask 255.1.0.0 0.0.0.0")]
    [InlineData("echo example")]
    public void Unsupported_line_rejects_the_whole_profile(string line)
    {
        Assert.Throws<InvalidDataException>(() => ServiceProfile.Parse("Google", List + "\n" + line));
    }

    [Theory]
    [InlineData("192.0.2.128/25")]
    [InlineData("192.0.0.0/16")]
    [InlineData("203.0.113.1/32")]
    public void Overlap_with_another_exit_leaves_the_existing_plan_intact(string network)
    {
        var profile = ServiceProfile.Parse("Google", List);
        var draft = new RouteDraft(Address, Baseline + $"\nip route {network} ISP");
        Assert.True(draft.StageAddition("198.51.100.1", "ISP"));
        Assert.Equal(new ServicePlanResult(0, network), draft.StageService(profile, "Wireguard0"));
        Assert.Equal("198.51.100.1/32", Assert.Single(draft.Changes).Route.Network);
    }

    [Fact]
    public void Existing_broader_route_on_the_same_interface_covers_the_service_range()
    {
        var profile = ServiceProfile.Parse("Google", List);
        var draft = new RouteDraft(Address, Baseline + "\nip route 192.0.0.0/16 Wireguard0");
        Assert.Equal(1, draft.StageService(profile, "Wireguard0").Added);
        Assert.Equal(profile.Fingerprint, Assert.Single(draft.Changes).CatalogFingerprint);
    }

    [Fact]
    public void Service_routes_keep_comments_skip_exact_matches_and_can_be_undone()
    {
        var profile = ServiceProfile.Parse("Google", List);
        var draft = new RouteDraft(Address, Baseline + "\nip route 192.0.2.0/24 Wireguard0 !Other");
        Assert.Equal(2, profile.Networks.Count);
        Assert.Equal(new ServicePlanResult(1, null), draft.StageService(profile, "Wireguard0"));
        var change = Assert.Single(draft.Changes);
        Assert.Equal("ip route 203.0.113.1/32 Wireguard0 !KM:Google", change.AddCommand);
        Assert.Equal(new ServicePlanResult(0, null), draft.StageService(profile, "Wireguard0"));
        draft.Undo(change.Route.Line);
        Assert.Empty(draft.Changes);
    }

    [AvaloniaFact]
    public async Task Custom_profile_survives_restart_and_can_disable_routes_without_a_download()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var first = new MainWindow(path);
        first.Show();
        try
        {
            void Click(MainWindow window, string name) =>
                window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click(first, "ServicesPageButton");
            first.FindControl<TextBox>("CustomName")!.Text = "Work";
            first.FindControl<TextBox>("CustomNetworks")!.Text = "192.0.2.0/24";
            Click(first, "SaveCustomService");
            Assert.Equal("Work", first.FindControl<ComboBox>("CatalogService")!.SelectedItem);
            first.Close();
            var window = new MainWindow(path, address => new RouterClient(address,
                new SnapshotHandler(Baseline + "\nip route 192.0.2.0/24 Wireguard0 !KM:Google+Work")));
            window.Show();
            try
            {
                window.FindControl<TextBox>("Address")!.Text = Address.ToString();
                window.FindControl<TextBox>("Password")!.Text = "example";
                Click(window, "ConnectButton");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!window.FindControl<Grid>("RoutesPage")!.IsVisible)
                    await Task.Delay(10, timeout.Token);
                Click(window, "ServicesPageButton");
                window.FindControl<ComboBox>("CatalogService")!.SelectedItem = "Work";
                Assert.True(window.FindControl<Button>("LoadService")!.IsEnabled);
                window.FindControl<ComboBox>("ServiceExit")!.SelectedItem = "Wireguard0";
                Assert.True(window.FindControl<Button>("DisableService")!.IsEnabled);
                Click(window, "DisableService");
                var change = Assert.Single(window.FindControl<ListBox>("PlanList")!.Items.Cast<PlanRow>());
                Assert.Contains("ip route 192.0.2.0/24 Wireguard0 !KM:Google", change.Commands);
                Assert.DoesNotContain("!KM:Google+Work", change.Commands);
            }
            finally { window.Close(); }
        }
        finally
        {
            if (first.IsVisible) first.Close();
            File.Delete(path);
            File.Delete(Path.Combine(path + ".profiles", "profile-Work.txt"));
            if (Directory.Exists(path + ".profiles")) Directory.Delete(path + ".profiles");
        }
    }

    [Theory]
    [InlineData("Google", "Telegram")]
    [InlineData("Telegram", "Google")]
    public void Identical_ranges_keep_the_remaining_owner_after_reconnect(string first, string second)
    {
        var draft = new RouteDraft(Address, Baseline);
        var a = ServiceProfile.Parse(first, List);
        var b = ServiceProfile.Parse(second, List);
        Assert.Equal(2, draft.StageService(a, "Wireguard0").Added);
        Assert.Equal(2, draft.StageService(b, "Wireguard0").Added);
        Assert.Equal(2, draft.Changes.Count);
        Assert.All(draft.Changes, c => Assert.EndsWith("!KM:Google+Telegram", c.AddCommand));
        var saved = Baseline + "\n" + string.Join('\n', draft.Changes.Select(c => c.AddCommand));
        var restored = new RouteDraft(Address, saved + "\nip route 10.1.0.0/16 Wireguard0 !Google");
        Assert.Equal(2, restored.StageServiceRemoval(first, "Wireguard0").Added);
        Assert.All(restored.Changes, c => Assert.EndsWith("!KM:" + second, c.AddCommand));
        Assert.Equal(2, restored.CountServiceRoutes(second, "Wireguard0", true));
        Assert.Equal(0, restored.CountServiceRoutes(first, "Wireguard0", true));
        Assert.Equal(2, restored.StageService(a, "Wireguard0").Added);
        Assert.Empty(restored.Changes);
        restored.StageServiceRemoval(second, "Wireguard0");
        restored.StageServiceRemoval(first, "Wireguard0");
        Assert.Equal(2, restored.Changes.Count);
        Assert.All(restored.Changes, c => Assert.Null(c.AddCommand));
    }

    [Fact]
    public void Legacy_labels_require_explicit_adoption_of_an_exact_catalog_match()
    {
        var saved = Baseline + "\nip route 192.0.2.0/24 Wireguard0 auto !Google\nip route 10.1.0.0/16 Wireguard0 !Google";
        var draft = new RouteDraft(Address, saved);
        Assert.Equal(0, draft.StageServiceRemoval("Google", "Wireguard0").Added);
        Assert.Equal(1, draft.StageLegacyServiceLabels(ServiceProfile.Parse("Google", List), "Wireguard0").Added);
        Assert.Equal("ip route 192.0.2.0/24 Wireguard0 auto !KM:Google", Assert.Single(draft.Changes).AddCommand);
    }

    [Fact]
    public async Task Applying_a_shared_route_change_saves_and_reloads_the_remaining_owner()
    {
        const string shared = "ip route 192.0.2.0/24 Wireguard0 !KM:Google+Telegram";
        const string remaining = "ip route 192.0.2.0/24 Wireguard0 !KM:Telegram";
        var router = new ServiceApplyHandler(Baseline + "\n" + shared);
        using var client = new RouterClient(Address, router);
        var draft = new RouteDraft(Address, router.Saved);
        draft.StageServiceRemoval("Google", "Wireguard0");
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(new[] { "no ip route 192.0.2.0/24 Wireguard0", remaining, "system configuration save" }, router.Commands);
        Assert.Equal(Baseline + "\n" + remaining, saved);
        var reopened = new RouteDraft(Address, saved);
        Assert.Equal(0, reopened.StageServiceRemoval("Google", "Wireguard0").Added);
        Assert.Equal(1, reopened.CountServiceRoutes("Telegram", "Wireguard0", false));
    }

    [Fact]
    public void Nested_service_survives_removal_of_the_wider_managed_route()
    {
        var draft = new RouteDraft(Address, Baseline + "\nip route 192.0.2.0/24 Wireguard0 !KM:Google");
        var small = ServiceProfile.FromNetworks("Work", "192.0.2.0/25");
        Assert.Equal(1, draft.StageService(small, "Wireguard0").Added);
        Assert.Equal(1, draft.StageServiceRemoval("Google", "Wireguard0").Added);
        Assert.Equal(1, draft.CountServiceRoutes("Work", "Wireguard0", true));
        Assert.Equal(1, draft.StageServiceRemoval("Work", "Wireguard0").Added);
        Assert.Equal("no ip route 192.0.2.0/24 Wireguard0", Assert.Single(draft.Changes).RemoveCommand);
    }

    [AvaloniaFact]
    public async Task Desktop_stages_service_routes_for_the_selected_interface_without_writing_to_the_router()
    {
        var settings = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(settings, address => new RouterClient(address, new SnapshotHandler()),
            downloadCatalog: _ => Task.FromResult(TestCatalog.Create(List)));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible)
                await Task.Delay(10, timeout.Token);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            window.FindControl<ComboBox>("ServiceExit")!.SelectedItem = "Wireguard0";
            Assert.True(window.FindControl<Button>("StageService")!.IsEnabled);
            Click("StageService");
            Assert.True(window.FindControl<Grid>("PlanPage")!.IsVisible);
            var plans = window.FindControl<ListBox>("PlanList")!;
            Assert.Equal(2, plans.ItemCount);
            Assert.All(plans.Items.Cast<PlanRow>(), p => Assert.Contains("Wireguard0 !KM:Google", p.Commands));
        }
        finally { window.Close(); File.Delete(settings); }
    }

    [Fact]
    public void Provider_connections_use_interface_settings_and_default_routes()
    {
        var draft = new RouteDraft(Address, """
            interface Bridge0
                security-level private
                ip address 192.168.1.1 255.255.255.0
            interface GigabitEthernet0
                security-level public
            interface GigabitEthernet1
                security-level public
                ip address dhcp
            interface XGigabitEthernet0
                rename ISP
                ip global 1000
            interface Ethernet2
                rename Backup
            ip route default 192.0.2.1 Backup
            interface OpenVPN0
                description "Office"
            """);
        Assert.Equal(["Ethernet2", "GigabitEthernet1", "OpenVPN0", "XGigabitEthernet0"], draft.OutboundInterfaces);
        Assert.Equal("ISP (XGigabitEthernet0)", draft.InterfaceLabels["XGigabitEthernet0"]);
        Assert.Equal("Office (OpenVPN0)", draft.InterfaceLabels["OpenVPN0"]);
    }

    [AvaloniaFact]
    public async Task Exit_pickers_filter_independently_and_clear_hidden_selections()
    {
        const string config = """
            interface Bridge0
            interface GigabitEthernet0
            interface GigabitEthernet1
            interface PPPoE0
            interface WifiMaster0
            interface WifiMaster1
            interface Wireguard1
                description "Work"
                wireguard peer example
                    description "Peer"
            interface XGigabitEthernet0
            """;
        var settings = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(settings, address => new RouterClient(address, new SnapshotHandler(config)));
        window.Show();
        try
        {
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            window.FindControl<Button>("ConnectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible)
                await Task.Delay(10, timeout.Token);
            var routes = window.FindControl<ComboBox>("TargetExit")!;
            var services = window.FindControl<ComboBox>("ServiceExit")!;
            var allRoutes = window.FindControl<CheckBox>("ShowAllRouteExits")!;
            var allServices = window.FindControl<CheckBox>("ShowAllServiceExits")!;
            Assert.Equal(["PPPoE0", "Wireguard1"], routes.Items.Cast<string>());
            Assert.Equal("Work (Wireguard1)", Assert.IsType<TextBlock>(routes.ItemTemplate!.Build("Wireguard1")).Text);
            allRoutes.IsChecked = true;
            Assert.Equal(8, routes.ItemCount);
            Assert.Equal(2, services.ItemCount);
            routes.SelectedItem = "Bridge0";
            services.SelectedItem = "Wireguard1";
            allServices.IsChecked = true;
            Assert.Equal("Wireguard1", services.SelectedItem);
            services.SelectedItem = "GigabitEthernet0";
            allRoutes.IsChecked = false;
            Assert.Null(routes.SelectedItem);
            Assert.Equal("GigabitEthernet0", services.SelectedItem);
            allServices.IsChecked = false;
            Assert.Null(services.SelectedItem);
        }
        finally { window.Close(); File.Delete(settings); }
    }

    private sealed class ServiceApplyHandler(string baseline) : HttpMessageHandler
    {
        public string Saved { get; private set; } = baseline;
        public List<string> Commands { get; } = [];
        private readonly List<string> running = baseline.Split('\n').ToList();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/ci/startup-config.txt")
                return new(HttpStatusCode.OK) { Content = new StringContent(Saved) };
            if (request.RequestUri.AbsolutePath == "/rci/show/running-config")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = running.ToArray() }) };
            Assert.Equal("/rci/", request.RequestUri.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<Dictionary<string, string>>(token);
            var command = body!["parse"];
            Commands.Add(command);
            if (command == "system configuration save") Saved = string.Join('\n', running);
            else if (command.StartsWith("no ip route ")) Assert.Equal(1, running.RemoveAll(r => r.StartsWith(command[3..] + " ")));
            else running.Add(command);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } }) };
        }
    }

    private sealed class SnapshotHandler(string configuration = Baseline) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains(request.RequestUri!.AbsolutePath, new[] { "/auth", "/ci/startup-config.txt" });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(configuration) });
        }
    }
}
