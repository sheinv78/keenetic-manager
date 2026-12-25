using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public partial class ServiceTests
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
    public async Task Services_follow_the_loaded_snapshot_without_local_profiles()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var config = Baseline + "\nip route 192.0.2.0/24 Wireguard0 !Microsoft+LinkedIn" +
            "\nip route 198.51.100.0/24 Wireguard0 !KM:Microsoft";
        var window = new MainWindow(path, address => new RouterClient(address, new SnapshotHandler(config)));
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
            var names = window.FindControl<ListBox>("CatalogService")!;
            Assert.DoesNotContain("LinkedIn", names.Items.Cast<string>());
            Assert.Contains("Microsoft", names.Items.Cast<string>());
            Assert.False(window.FindControl<Button>("RouteDirect")!.IsEnabled);

            using var file = new MemoryStream("ip route 203.0.113.0/24 ISP !Work"u8.ToArray());
            await window.ReadConfigurationAsync("other.conf", file);
            Click("ServicesPageButton");
            Assert.DoesNotContain("Microsoft", names.Items.Cast<string>());
            Assert.DoesNotContain("Work", names.Items.Cast<string>());
            Assert.DoesNotContain("LinkedIn", names.Items.Cast<string>());
        }
        finally
        {
            window.Close();
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Direct_routing_loads_a_saved_profile_and_protects_other_services_on_the_same_addresses()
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
            Assert.Equal("Work", first.FindControl<ListBox>("CatalogService")!.SelectedItem);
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
                window.FindControl<ListBox>("CatalogService")!.SelectedItem = "Work";
                Assert.True(window.FindControl<Button>("RouteDirect")!.IsEnabled);
                Click(window, "RouteDirect");
                var status = window.FindControl<TextBlock>("ServiceStatus")!;
                while (status.Text?.Contains("192.0.2.0/24") != true) await Task.Delay(10, timeout.Token);
                Assert.Empty(window.FindControl<ListBox>("PlanList")!.Items);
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
    public async Task Applying_combined_and_partial_comments_preserves_exits_without_assigning_services()
    {
        const string first = "ip route 192.0.2.0/24 Wireguard0 auto";
        const string second = "ip route 198.51.100.0/24 ISP auto reject";
        var router = new ServiceApplyHandler(Baseline + "\n" + first + "\n" + second);
        using var client = new RouterClient(Address, router);
        var draft = new RouteDraft(Address, router.Saved);
        Assert.True(draft.StageComments([(draft.Report.Routes[1], "Microsoft + xbox"),
            (draft.Report.Routes[2], "Example (частично)")]));
        Assert.Empty(router.Commands);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Contains(first + " !Microsoft + xbox", saved);
        Assert.Contains(second + " !Example (частично)", saved);
        Assert.Single(router.Commands, command => command == "system configuration save");
        Assert.Empty(new RouteDraft(Address, saved).ConfiguredServiceNames);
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
            Assert.True(window.FindControl<Border>("ServiceNetworks")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<ComboBox>("ServiceTunnel")!.IsVisible);
            Assert.False(window.FindControl<ComboBox>("ServiceProvider")!.IsVisible);
            Assert.True(window.FindControl<Button>("RouteViaTunnel")!.IsEnabled);
            Assert.True(window.FindControl<Button>("RouteDirect")!.IsEnabled);
            Click("RouteViaTunnel");
            Assert.True(window.FindControl<Grid>("PlanPage")!.IsVisible);
            var plans = window.FindControl<ListBox>("PlanList")!;
            var preview = Assert.Single(plans.Items.Cast<PlanRow>());
            window.UpdateLayout();
            Assert.Contains(plans.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == preview.Commands);
            Assert.Contains("Google → Wireguard0", preview.Description);
            Assert.Equal(2, preview.Commands.Split("Wireguard0 !KM:Google").Length - 1);
        }
        finally { window.Close(); File.Delete(settings); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Selected_comparison_ranges_preserve_all_owners_and_apply_only_after_review(bool file)
    {
        const string manual = "ip route 192.0.2.0/26 ISP !Manual";
        var config = Baseline + "\n" + manual;
        var router = new ServiceApplyHandler(config);
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(path, address => new RouterClient(address, router),
            downloadCatalog: _ => Task.FromResult(TestCatalog.Create("route add 192.0.2.0 mask 255.255.255.0 0.0.0.0\nroute add 203.0.113.1 mask 255.255.255.255 0.0.0.0")));
        void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Show();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (file)
            {
                using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(config));
                await window.ReadConfigurationAsync("example.txt", input);
            }
            else
            {
                window.FindControl<TextBox>("Address")!.Text = Address.ToString();
                window.FindControl<TextBox>("Password")!.Text = "example";
                Click("ConnectButton");
                while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            }
            Click("ServicesPageButton");
            await window.CheckUpdatesAsync(catalogOnly: true);
            foreach (var name in new[] { "Telegram", "Google" })
            {
                window.FindControl<ListBox>("CatalogService")!.SelectedItem = name;
                window.FindControl<ComboBox>("ServiceExit")!.SelectedItem = "Wireguard0";
                Click("AddComparisonProfile");
            }
            await window.CompareProfilesAsync();
            var results = window.FindControl<ListBox>("ComparisonResults")!;
            var rows = results.Items.Cast<ComparisonRangeRow>().ToArray();
            Assert.False(rows.Single(r => r.Network == "192.0.2.0/26").Selectable);
            foreach (var row in rows.Where(r => r.Network.StartsWith("192.") && r.Selectable))
                results.SelectedItems!.Add(row);
            Assert.True(window.FindControl<Button>("StageComparisonRanges")!.IsEnabled);
            Click("StageComparisonRanges");
            var list = window.FindControl<ListBox>("PlanList")!;
            Assert.Equal(2, list.ItemCount);
            Assert.All(list.Items.Cast<PlanRow>(), r => Assert.Contains("Wireguard0 !KM:Google+Telegram", r.Commands));
            Assert.Empty(router.Commands);
            window.UpdateLayout();
            var undo = list.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is PlanRow r &&
                r.Commands.Contains("192.0.2.64/26"));
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(list.Items);
            Assert.Equal(!file, window.FindControl<Button>("ApplyPlanButton")!.IsEnabled);
            if (!file)
            {
                Click("ApplyPlanButton");
                while (list.ItemCount != 0) await Task.Delay(10, timeout.Token);
                const string add = "ip route 192.0.2.128/25 Wireguard0 !KM:Google+Telegram";
                Assert.Equal(new[] { add, "system configuration save" }, router.Commands);
                Assert.Equal(config + "\n" + add, router.Saved);
            }
        }
        finally { window.Close(); File.Delete(path); }
    }

    [Fact]
    public void Revalidates_entire_range_selection_before_adding_any_part_to_existing_draft()
    {
        var profile = ServiceProfile.FromNetworks("Work", "192.0.2.0/24\n203.0.113.0/24");
        var assignments = new[] { new AssignedProfile(profile, "Wireguard0") };
        var draft = new RouteDraft(Address, Baseline);
        Assert.True(draft.StageAddition("203.0.113.1", "ISP"));
        var result = draft.StageProfileRanges(assignments, ["192.0.2.0/24", "203.0.113.0/24"]);
        Assert.Equal(0, result.Added);
        Assert.Equal("203.0.113.1/32", result.Conflict);
        Assert.Single(draft.Changes);
        var conflicting = new AssignedProfile(ServiceProfile.FromNetworks("Private", "192.0.2.0/24"), "ISP");
        Assert.Equal(0, draft.StageProfileRanges([assignments[0], conflicting], ["192.0.2.0/24"]).Added);
        Assert.Single(draft.Changes);
        var empty = new RouteDraft(Address, "interface Wireguard0");
        Assert.Equal(1, empty.StageProfileRanges(assignments, ["192.0.2.0/24", "192.0.2.0/24"]).Added);
        Assert.Equal(profile.Fingerprint, Assert.Single(empty.Changes).Sources!["Work"]);
    }

    [Fact]
    public async Task Removing_stale_bindings_preserves_shared_routes_and_refuses_partial_or_new_demand()
    {
        const string shared = "ip route 192.0.2.0/24 Wireguard0 auto !KM:Work+Calls";
        const string exclusive = "ip route 203.0.113.1/32 Wireguard0 !KM:Work";
        const string partial = "ip route 198.51.100.0/24 Wireguard0 !KM:Work";
        const string manual = "ip route 192.0.2.7/32 ISP !Manual";
        var config = string.Join('\n', Baseline, shared, exclusive, partial, manual);
        var plan = new RouteDraft(Address, config);
        var work = new AssignedProfile(ServiceProfile.FromNetworks("Work", "198.51.100.0/25"), "Wireguard0");
        var newOwner = new AssignedProfile(ServiceProfile.FromNetworks("New", "203.0.113.1"), "ISP");
        Assert.Equal(0, plan.StageDroppedBindings([work], [(4, "Work"), (6, "Work")]).Added);
        Assert.Equal(0, plan.StageDroppedBindings([work, newOwner], [(4, "Work"), (5, "Work")]).Added);
        Assert.Empty(plan.Changes);
        Assert.Equal(2, plan.StageDroppedBindings([work], [(4, "Work"), (5, "Work")]).Added);
        var router = new ServiceApplyHandler(config);
        using var client = new RouterClient(Address, router);
        var saved = await client.ApplyRoutesAsync(plan, null, default);
        Assert.Contains("ip route 192.0.2.0/24 Wireguard0 auto !KM:Calls", saved);
        Assert.DoesNotContain(exclusive, saved);
        Assert.Contains(partial, saved);
        Assert.Contains(manual, saved);
        Assert.Equal(new[] { "no ip route 192.0.2.0/24 Wireguard0", "ip route 192.0.2.0/24 Wireguard0 auto !KM:Calls",
            "no ip route 203.0.113.1/32 Wireguard0", "system configuration save" }, router.Commands);
    }

    [AvaloniaFact]
    public async Task Tile_coverage_changes_only_after_router_save_and_clears_on_disconnect()
    {
        var path = Path.Combine(Path.GetTempPath(), $"coverage-{Guid.NewGuid():N}");
        var router = new ServiceApplyHandler(Baseline);
        var window = new MainWindow(path, address => new RouterClient(address, router),
            downloadCatalog: _ => Task.FromResult(TestCatalog.Create(List)));
        window.Show();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var filter = window.FindControl<ComboBox>("CoverageFilter")!;
            var details = window.FindControl<TextBlock>("CoverageDetails")!;
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            while (!filter.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Contains("257", details.Text);
            Click("RouteViaTunnel");
            Click("ServicesPageButton");
            while (!filter.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.DoesNotContain("Wireguard0", details.Text);
            Assert.Empty(router.Commands);
            Click("PlanPageButton");
            Click("ApplyPlanButton");
            while (window.FindControl<ListBox>("PlanList")!.ItemCount != 0) await Task.Delay(10, timeout.Token);
            Click("ServicesPageButton");
            while (!filter.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Contains("Wireguard0", details.Text);
            filter.SelectedIndex = 1;
            Assert.Equal(["Google", "Telegram", "YouTube"], window.FindControl<ListBox>("CatalogService")!.Items.Cast<string>());
            filter.SelectedIndex = 3;
            Assert.Equal(["Telegram", "YouTube"], window.FindControl<ListBox>("CatalogService")!.Items.Cast<string>());
            Click("RouterPageButton");
            Click("DisconnectButton");
            Click("ServicesPageButton");
            Assert.False(filter.IsVisible);
            Assert.DoesNotContain("Wireguard0", details.Text);
        }
        finally
        {
            window.Close();
            File.Delete(path);
            File.Delete(path + ".updates.json");
        }
    }

    [AvaloniaFact]
    public async Task Catalog_reflows_with_the_window_and_keeps_the_selected_service_visible()
    {
        var path = Path.Combine(Path.GetTempPath(), $"layout-{Guid.NewGuid():N}");
        var profiles = Enumerable.Range(0, 142).Select(i => ServiceProfile.Parse($"RB.Site{i}", List)).ToArray();
        var catalog = new RockBlackCatalog(new string('a', 40), DateTimeOffset.UnixEpoch, profiles);
        var window = new MainWindow(path, address => new RouterClient(address,
            new SnapshotHandler(Baseline + "\nip route 192.0.2.0/24 Wireguard0 !KM:RB.Site0" +
                "\nip route 198.51.100.0/24 Wireguard0 !Notes")),
            downloadCatalog: _ => Task.FromResult(catalog));
        window.Show();
        try
        {
            T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            while (!Find<ComboBox>("CoverageFilter").IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.True(Find<Border>("ServiceNetworks").IsEffectivelyVisible);
            var page = Find<ScrollViewer>("ServicesPage");
            var catalogPane = Find<Border>("CatalogPane");
            var details = Find<Border>("ServicePane");
            var tiles = Find<ListBox>("CatalogService");
            Assert.Equal(142, tiles.ItemCount);
            Assert.DoesNotContain("Notes", tiles.Items.Cast<string>());
            foreach (var (width, height) in new[] { (2263, 1164), (1100, 700), (720, 440), (1366, 738) })
            {
                window.Width = width;
                window.Height = height;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.Equal("RB.Site0", tiles.SelectedItem);
                var tileBottom = tiles.TranslatePoint(new Point(0, tiles.Bounds.Height), catalogPane)!.Value.Y;
                Assert.InRange(catalogPane.Bounds.Height - tileBottom, catalogPane.Padding.Bottom, catalogPane.Padding.Bottom + 2);
                Assert.Equal("Wireguard0", Find<ComboBox>("ServiceTunnel").SelectedItem);
                Assert.True(details.Bounds.Right <= page.Bounds.Width);
                Assert.True(tiles.ContainerFromIndex(1)!.Bounds.Y == tiles.ContainerFromIndex(0)!.Bounds.Y);
                if (width == 720)
                {
                    Assert.True(details.Bounds.Top > catalogPane.Bounds.Bottom);
                    Assert.True(page.ScrollBarMaximum.Y > 0);
                    continue;
                }
                Assert.True(details.Bounds.Left > catalogPane.Bounds.Right);
                Assert.Equal(0, page.ScrollBarMaximum.Y);
                if (width == 2263)
                {
                    Assert.True(tiles.Bounds.Height >= 800);
                    Assert.Equal(tiles.ContainerFromIndex(0)!.Bounds.Y, tiles.ContainerFromIndex(7)!.Bounds.Y);
                }
                foreach (var name in new[] { "ServiceCurrent", "RouteViaTunnel", "RouteDirect" })
                {
                    var control = Find<Control>(name);
                    var bottomRight = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), details)!.Value;
                    Assert.True(bottomRight.X <= details.Bounds.Width - details.Padding.Right);
                    Assert.True(bottomRight.Y <= details.Bounds.Height - details.Padding.Bottom);
                }
            }
        }
        finally
        {
            window.Close();
            File.Delete(path);
            File.Delete(path + ".updates.json");
        }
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

    [Theory]
    [InlineData(@"VPN \xD0\xA0\xD0\xA4 #1", "VPN РФ #1")]
    [InlineData(@"Office\x20\xF0\x9F\x8C\x90", "Office 🌐")]
    [InlineData("Офис", "Офис")]
    [InlineData(@"\xd0\xzz", @"\xd0\xzz")]
    [InlineData(@"\xff\xfe", @"\xff\xfe")]
    [InlineData(@"WAN\x0aVPN", @"WAN\x0aVPN")]
    [InlineData(@"WAN\\x41", @"WAN\\x41")]
    public void Escaped_names_are_decoded_only_in_display_labels(string raw, string expected)
    {
        var config = $"interface PPPoE0\n    rename \"{raw}\"\ninterface Wireguard1\n    description \"{raw}\"";
        var draft = new RouteDraft(Address, config);
        Assert.Equal($"{expected} (PPPoE0)", draft.InterfaceLabels["PPPoE0"]);
        Assert.Equal($"{expected} (Wireguard1)", Assert.Single(draft.Tunnels).Label);
        Assert.Equal(config, draft.Baseline);
        Assert.False(draft.StageAddition("192.0.2.0/24", draft.InterfaceLabels["PPPoE0"]));
        Assert.True(draft.StageAddition("192.0.2.0/24", "PPPoE0"));
        Assert.Equal("ip route 192.0.2.0/24 PPPoE0", Assert.Single(draft.Changes).AddCommand);
    }

    [AvaloniaFact]
    public async Task Exit_pickers_filter_independently_and_clear_hidden_selections()
    {
        const string config = """
            interface Bridge0
            interface GigabitEthernet0
            interface GigabitEthernet1
                description "Very long interface description that must stay within the width of the interface picker even when it contains many words"
            interface PPPoE0
                description "\xd0\xa0\xd0\xbe\xd1\x81\xd1\x82\xd0\xb5\xd0\xbb\xd0\xb5\xd0\xba\xd0\xbe\xd0\xbc"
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
            foreach (var picker in new[] { routes, services, window.FindControl<ComboBox>("ZoneDirect")!,
                window.FindControl<ComboBox>("DnsProvider")! })
            {
                var caption = Assert.IsType<TextBlock>(picker.ItemTemplate!.Build("PPPoE0"));
                Assert.Equal("Ростелеком (PPPoE0)", caption.Text);
                Assert.Equal(caption.Text, ToolTip.GetTip(caption));
            }
            Assert.Equal("Work (Wireguard1)", Assert.IsType<TextBlock>(routes.ItemTemplate!.Build("Wireguard1")).Text);
            allRoutes.IsChecked = true;
            Assert.Equal(8, routes.ItemCount);
            var longLabel = Assert.IsType<TextBlock>(routes.ItemTemplate.Build("GigabitEthernet1"));
            longLabel.Measure(Avalonia.Size.Infinity);
            Assert.True(longLabel.DesiredSize.Width <= routes.MaxWidth);
            Assert.Equal(2, longLabel.MaxLines);
            Assert.EndsWith("(GigabitEthernet1)", Assert.IsType<string>(ToolTip.GetTip(longLabel)));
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

            window.FindControl<TabControl>("RouteTabs")!.SelectedItem = window.FindControl<TabItem>("DnsRoutesTab");
            window.FindControl<Button>("DnsListAdd")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dns = window.FindControl<ComboBox>("DnsListExit")!;
            Assert.Equal(["", "PPPoE0", "Wireguard1"], dns.Items.Cast<string>());
            Assert.Equal("", dns.SelectedItem);
            Assert.Equal("Ростелеком (PPPoE0)", Assert.IsType<TextBlock>(dns.ItemTemplate!.Build("PPPoE0")).Text);
        }
        finally { window.Close(); File.Delete(settings); }
    }

    [Fact]
    public async Task Switching_one_service_splits_a_shared_route_and_verifies_both_exits_before_save()
    {
        const string left = "192.0.2.0/25", right = "192.0.2.128/25";
        var handler = new ServiceApplyHandler(Baseline + $"\nip route {right} Wireguard0 !KM:Other");
        using var client = new RouterClient(Address, handler);
        var profile = ServiceProfile.FromNetworks("Work", left);
        var draft = new RouteDraft(Address, handler.Saved);
        Assert.Null(draft.StageServiceDestination(profile, "Wireguard0", await client.ReadActiveRoutesAsync()).Conflict);
        Assert.Contains("!KM2:", draft.Changes.Single(c => c.IsAddition).AddCommand);
        Assert.Empty(handler.Commands);
        var combined = await client.ApplyRoutesAsync(draft, null, default);
        draft = new RouteDraft(Address, combined);
        var active = await client.ReadActiveRoutesAsync();
        Assert.Equal(new ServicePlanResult(0, null), draft.StageServiceDestination(profile, "Wireguard0", active));
        Assert.Equal(3, draft.StageServiceDestination(profile, "ISP", active).Added);
        Assert.Equal(1, draft.PlanCount);
        draft.Undo(0);
        Assert.Empty(draft.Changes);
        draft.StageServiceDestination(profile, "ISP", active);
        var split = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Contains($"ip route {left} ISP !KM:Work", split);
        Assert.Contains($"ip route {right} Wireguard0 !KM:Other", split);
        Assert.DoesNotContain("!KM2:", split);
        Assert.Contains("ip route default ISP", split);
        var reopened = new RouteDraft(Address, split);
        Assert.Equal(new ServicePlanResult(0, null),
            reopened.StageServiceDestination(profile, "ISP", await client.ReadActiveRoutesAsync()));
    }

    [Fact]
    public void Only_exact_legacy_catalog_matches_can_move_and_manual_conflicts_are_atomic()
    {
        var google = ServiceProfile.Parse("Google", List);
        const string existing = "192.0.2.0/24";
        var config = Baseline + $"\nip route {existing} Wireguard0 auto !Google\nip route 198.51.100.0/24 Wireguard0 !Google";
        ActiveRoute path = new(existing, "Wireguard0", "0.0.0.0", 10);
        var draft = new RouteDraft(Address, config);
        Assert.Equal(2, draft.StageServiceDestination(google, "ISP", [path]).Added);
        Assert.Contains(draft.Changes, c => c.RemoveCommand == $"no ip route {existing} Wireguard0" &&
            c.AddCommand == $"ip route {existing} ISP auto !KM:Google");
        Assert.DoesNotContain(draft.Changes, c => c.Route.Network == "198.51.100.0/24");
        foreach (var comment in new[] { "Manual", "KM:Google+Work", "KM2:invalid" })
        {
            draft = new RouteDraft(Address, config.Replace("!Google", "!" + comment));
            Assert.Equal(existing, draft.StageServiceDestination(google, "ISP", [path]).Conflict);
            Assert.Empty(draft.Changes);
        }
        draft = new RouteDraft(Address, config);
        Assert.Equal(existing, draft.StageServiceDestination(google, "ISP", [path, path]).Conflict);
        Assert.Empty(draft.Changes);
    }

    [AvaloniaFact]
    public async Task Direct_uses_the_provider_even_with_a_vpn_default_and_multiple_tunnels_require_a_choice()
    {
        var config = "interface Wireguard0\ninterface Wireguard1\ninterface PPPoE0\nip route default Wireguard1" +
            "\nip route 192.0.2.0/24 Wireguard0 !KM:Work";
        var path = Path.Combine(Path.GetTempPath(), $"router-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var device = new ServiceApplyHandler(config);
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Show();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("ServicesPageButton");
            Find<ListBox>("CatalogService").SelectedItem = "Work";
            while (!Find<ComboBox>("CoverageFilter").IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Equal("Только сети с роутера (1)", Find<TextBlock>("ServiceScope").Text);
            var picker = Find<ComboBox>("ServiceTunnel");
            Assert.True(picker.IsVisible);
            Assert.Equal(["Wireguard0", "Wireguard1"], picker.Items.Cast<string>());
            Assert.False(Find<Button>("RouteViaTunnel").IsEnabled);
            picker.SelectedItem = "Wireguard1";
            Assert.True(Find<Button>("RouteViaTunnel").IsEnabled);
            Assert.Equal("Через туннель", Find<Button>("RouteViaTunnel").Content);
            Assert.Equal("Напрямую", Find<Button>("RouteDirect").Content);
            Assert.Equal("PPPoE0", Find<TextBlock>("ProviderCaption").Text);
            Assert.True(Find<Border>("ServiceNetworks").IsEffectivelyVisible);
            Click("RouteDirect");
            var plans = Find<ListBox>("PlanList");
            while (plans.ItemCount == 0) await Task.Delay(10, timeout.Token);
            var row = Assert.Single(plans.Items.Cast<PlanRow>());
            Assert.Contains("Work → PPPoE0", row.Description);
            window.UpdateLayout();
            Assert.Contains(plans.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == row.Commands);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            while (plans.ItemCount > 0) await Task.Delay(10, timeout.Token);
            Assert.Contains("ip route default Wireguard1", device.Saved);
            Assert.Contains("ip route 192.0.2.0/24 PPPoE0 !KM:Work", device.Saved);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    [Fact]
    public void Configured_groups_require_a_complete_unambiguous_move_from_the_same_snapshot()
    {
        const string config = Baseline + "\nip route 192.0.2.0/25 Wireguard0 auto !Video" +
            "\nip route 192.0.2.128/25 Wireguard0 auto !Video\nip route 203.0.113.0/24 Wireguard0 !KM:Work+Calls";
        var draft = new RouteDraft(Address, config);
        var active = draft.Report.Routes.Select(r => new ActiveRoute(r.Network, r.Fields.Exit, "0.0.0.0", 10)).ToArray();
        var video = draft.ConfiguredGroups.Single(g => g.Name == "Video");
        var work = draft.ConfiguredGroups.Single(g => g.Name == "Work");
        Assert.Equal(2, video.Routes.Count);
        Assert.Equal(new ServicePlanResult(0, null), draft.StageGroupDestination(video, "Wireguard0", active));
        Assert.NotNull(draft.StageGroupDestination(video, "ISP", active[..2]).Conflict);
        Assert.NotNull(draft.StageGroupDestination(video, "ISP", [.. active, active[2]]).Conflict);
        Assert.NotNull(draft.StageGroupDestination(work, "ISP", active).Conflict);
        Assert.NotNull(new RouteDraft(Address, config).StageGroupDestination(video, "ISP", active).Conflict);
        Assert.Equal(0, draft.PlanCount);
        Assert.Equal(2, draft.StageGroupDestination(video, "ISP", active).Added);
        Assert.NotNull(draft.StageGroupDestination(work, "ISP", active).Conflict);
        draft.Undo(0);
        Assert.Equal(0, draft.PlanCount);

        var independent = new RouteDraft(Address, config.Replace("!KM:Work+Calls", "!KM:Work"));
        work = independent.ConfiguredGroups.Single(g => g.Name == "Work");
        Assert.Equal(1, independent.StageGroupDestination(work, "ISP", active).Added);
        Assert.Equal("Work", independent.Rebuild!.GroupName);
        Assert.Equal("ip route 203.0.113.0/24 ISP !KM:Work", Assert.Single(independent.Changes).AddCommand);
    }

    [AvaloniaFact]
    public async Task Saved_networks_can_be_found_and_moved_through_one_interface_menu()
    {
        const string config = """
            interface Wireguard1
                description UnitedKingdomLondonS3
            interface Wireguard2
                description Amsterdam
            interface Wireguard3
            interface PPPoE0
            ip route default Wireguard1
            ip route 192.0.2.0/25 Wireguard1 auto !YouTube
            ip route 192.0.2.128/25 Wireguard1 auto !YouTube
            ip route 198.51.100.0/24 Wireguard1 auto !Facebook+YouTube
            ip route 203.0.113.0/24 Wireguard1 auto !KM:Work
            ip route 198.18.1.0/24 Wireguard1 auto
            ip route 198.18.2.0/24 PPPoE0 auto !Microsoft
            ip route 198.18.3.0/24 Wireguard2 auto !GitHub
            """;
        var path = Path.Combine(Path.GetTempPath(), $"router-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var device = new ServiceApplyHandler(config);
        var window = new MainWindow(path, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var groups = Find<ItemsControl>("RouteGroupList");
        Button ActionFor(string title, string action)
        {
            window.UpdateLayout();
            return groups.GetVisualDescendants().OfType<Button>().Single(b =>
                b.Name == action && b.DataContext is RouteGroupRow row && row.Title == title);
        }
        MenuFlyout OpenExits()
        {
            var button = ActionFor("YouTube", "GroupExit");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return Assert.IsType<MenuFlyout>(FlyoutBase.GetAttachedFlyout(button));
        }
        window.Show();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("GroupView").IsVisible || groups.Classes.Contains("readOnly")) await Task.Delay(10, timeout.Token);
            Assert.False(Find<Grid>("RouteTableView").IsVisible);
            Assert.Equal(["GitHub", "Microsoft", "Work", "YouTube", "Facebook+YouTube"],
                groups.Items.Cast<RouteGroupRow>().Select(r => r.Title));
            Assert.Equal("Правила IPv4", Find<TabItem>("ConfiguredTab").Header);
            var search = Find<TextBox>("GroupSearch");
            search.Text = "192.0.2.128";
            while (groups.ItemCount != 1) await Task.Delay(10, timeout.Token);
            var found = Assert.Single(groups.Items.Cast<RouteGroupRow>());
            Assert.Equal("YouTube", found.Title);
            Assert.Equal(2, found.Count);
            Assert.Equal("192.0.2.128/25", found.Preview);
            search.Text = "amsterdam";
            while (groups.Items.OfType<RouteGroupRow>().FirstOrDefault()?.Title != "GitHub") await Task.Delay(10, timeout.Token);
            Assert.Single(groups.Items.Cast<RouteGroupRow>());
            Click("ShowRouteTable");
            Assert.True(Find<Grid>("RouteTableView").IsVisible);
            Click("NavigateBack");
            Find<TextBox>("GroupSearch").Text = "you";
            while (groups.ItemCount != 2) await Task.Delay(10, timeout.Token);
            var exits = OpenExits();
            Assert.Contains("Сохранённых сетей — 2", exits.Items.Cast<MenuItem>().First().Header!.ToString());
            Assert.DoesNotContain(exits.Items.Cast<MenuItem>(), m => m.Header!.ToString()!.Contains("Wireguard1"));
            exits.Items.Cast<MenuItem>().Single(m => m.Header!.ToString()!.Contains("PPPoE0"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            exits.Hide();
            var plans = Find<ListBox>("PlanList");
            while (plans.ItemCount == 0) await Task.Delay(10, timeout.Token);
            var row = Assert.Single(plans.Items.Cast<PlanRow>());
            Assert.Contains("YouTube → Напрямую · PPPoE0", row.Description);
            Assert.DoesNotContain("Facebook", row.Commands);
            Assert.Empty(device.Commands);
            Click("RoutesPageButton");
            Assert.False(ActionFor("YouTube", "GroupExit").IsEffectivelyEnabled);
            Assert.False(ActionFor("YouTube", "GroupToDns").IsEffectivelyEnabled);
            var networks = ActionFor("YouTube", "GroupNetworks");
            Assert.True(networks.IsEffectivelyEnabled);
            networks.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var details = Assert.IsType<Flyout>(FlyoutBase.GetAttachedFlyout(networks));
            var content = Assert.IsType<StackPanel>(details.Content);
            var scroll = Assert.Single(content.Children.OfType<ScrollViewer>());
            var text = Assert.IsType<SelectableTextBlock>(scroll.Content).Text!;
            Assert.Contains("192.0.2.0/25", text);
            Assert.Contains("192.0.2.128/25", text);
            Assert.DoesNotContain("198.51.100.0/24", text);
            details.Hide();
            Click("PlanPageButton");
            Click("ApplyPlanButton");
            while (plans.ItemCount > 0) await Task.Delay(10, timeout.Token);
            Assert.Contains("ip route default Wireguard1", device.Saved);
            Assert.Contains("ip route 192.0.2.0/25 PPPoE0 auto !YouTube", device.Saved);
            Assert.Contains("ip route 192.0.2.128/25 PPPoE0 auto !YouTube", device.Saved);
            Assert.Contains("ip route 198.51.100.0/24 Wireguard1 auto !Facebook+YouTube", device.Saved);
            Click("RoutesPageButton");
            var menu = OpenExits();
            Assert.DoesNotContain(menu.Items.Cast<MenuItem>(), m => m.Header!.ToString()!.Contains("PPPoE0"));
            var item = menu.Items.Cast<MenuItem>().Single(m => m.Header!.ToString()!.Contains("Amsterdam"));
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            while (plans.ItemCount == 0) await Task.Delay(10, timeout.Token);
            row = Assert.Single(plans.Items.Cast<PlanRow>());
            Assert.Contains("YouTube → Amsterdam (Wireguard2)", row.Description);
            Assert.Contains("ip route 192.0.2.0/25 Wireguard2 auto !YouTube", row.Commands);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    [Fact]
    public void Switching_back_to_automatic_keeps_manual_routes_and_existing_same_exit_comments()
    {
        const string config = Baseline + "\nip route 192.0.2.0/24 Wireguard0 auto !Google" +
            "\nip route 203.0.113.1/32 Wireguard0 !KM:Google";
        var draft = new RouteDraft(Address, config);
        var active = draft.Report.Routes.Select(r => new ActiveRoute(r.Network, r.Fields.Exit, "0.0.0.0", 10)).ToArray();
        var profile = ServiceProfile.Parse("Google", List);
        Assert.Equal(new ServicePlanResult(0, null), draft.StageServiceDestination(profile, "Wireguard0", active));
        Assert.Equal(1, draft.StageServiceSelections([new("Google", null)], active).Added);
        Assert.Equal("no ip route 203.0.113.1/32 Wireguard0", Assert.Single(draft.Changes).RemoveCommand);
        Assert.Equal("203.0.113.1/32", Assert.Single(draft.Rebuild!.ChangedNetworks).ToString());
    }

    [Fact]
    public async Task Joint_plan_keeps_shared_ranges_and_automatic_only_drops_the_selected_owner()
    {
        const string left = "192.0.2.0/25", right = "192.0.2.128/25", parent = "192.0.2.0/24";
        const string manual = "ip route 203.0.113.1/32 Wireguard0 !Notes";
        var device = new ServiceApplyHandler(Baseline + "\n" + manual);
        using var client = new RouterClient(Address, device);
        var draft = new RouteDraft(Address, device.Saved);
        var paths = await client.ReadActiveRoutesAsync();
        ServiceSelection Choice(string name, string cidr, string target = "Wireguard0") =>
            new(name, new(ServiceProfile.FromNetworks(name, cidr), target));
        var a = Choice("A", left);
        var b = Choice("B", right);
        var c = Choice("C", "192.0.2.64/26");
        var d = Choice("D", "198.51.100.0/24", "ISP");
        Assert.Equal(2, draft.StageServiceSelections([a, b, c, d], paths).Added);
        var pending = draft.Rebuild!;
        Assert.Equal(1, draft.PlanCount);
        Assert.Equal(256, pending.ChangedNetworks.Sum(n => 1L << (32 - n.PrefixLength)));
        var combined = draft.Changes.Single(step => step.Route.Network == parent).Result!;
        Assert.Equal(["A", "C"], ServiceOwnership.OwnersAt(combined, IPAddress.Parse("192.0.2.65")));
        Assert.Equal(["B"], ServiceOwnership.OwnersAt(combined, IPAddress.Parse("192.0.2.129")));
        var bad = draft.StageServiceSelections([a, b, Choice("C", "192.0.2.64/26", "ISP")], paths);
        Assert.Equal("192.0.2.64/26", bad.Conflict);
        Assert.Equal([("A", "Wireguard0"), ("C", "ISP")], bad.ConflictingServices);
        Assert.Same(pending, draft.Rebuild);
        Assert.Empty(device.Commands);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Contains("ip route 198.51.100.0/24 ISP !KM:D", saved);
        draft = new RouteDraft(Address, saved);
        Assert.Equal(left, Assert.Single(draft.ConfiguredGroups.Single(g => g.Key == "A").Members).Network);
        Assert.Equal(right, Assert.Single(draft.ConfiguredGroups.Single(g => g.Key == "B").Members).Network);
        paths = await client.ReadActiveRoutesAsync();
        Assert.Equal(new ServicePlanResult(0, null), draft.StageServiceSelections([a, b, c, d], paths));
        var blocked = draft.StageServiceSelections([Choice("A", left, "ISP")], paths);
        Assert.Equal("192.0.2.64/26", blocked.Conflict);
        Assert.Contains(("C", "Wireguard0"), blocked.ConflictingServices!);
        Assert.Null(draft.Rebuild);
        Assert.Null(draft.StageServiceSelections([new("A", null)], paths).Conflict);
        Assert.Equal(64, draft.Rebuild!.ChangedNetworks.Sum(n => 1L << (32 - n.PrefixLength)));
        var automatic = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Contains(manual, automatic);
        Assert.Contains("ip route default ISP", automatic);
        var remaining = new RouteDraft(Address, automatic);
        Assert.Null(remaining.AssignedProfileFor("A"));
        Assert.Equal(right, remaining.AssignedProfileFor("B")!.Networks.Single().ToString());
        Assert.Equal("192.0.2.64/26", remaining.AssignedProfileFor("C")!.Networks.Single().ToString());
        Assert.Equal(1, remaining.CountServiceRoutes("D", "ISP", false));
    }

    [AvaloniaFact]
    public async Task Service_network_lists_share_available_height_and_give_unused_space_to_the_longer_list()
    {
        var path = Path.Combine(Path.GetTempPath(), $"service-size-{Guid.NewGuid():N}");
        var ranges = string.Join('\n', Enumerable.Range(0, 160)
            .Select(i => $"route add 10.0.{i}.0 mask 255.255.255.0 0.0.0.0"));
        var catalog = TestCatalog.Create(name => name switch
        {
            "Google" => ranges,
            "Telegram" => ranges.Replace("10.0.", "10.1."),
            _ => ranges.Replace("10.0.", "10.2.")
        });
        var device = new ServiceApplyHandler(Baseline)
        {
            ActiveOverride = () => ActiveResponse("ip route default ISP\nip route 10.0.0.0/18 Wireguard0\nip route 10.1.0.0/24 Wireguard0")
        };
        var window = new MainWindow(path, address => new RouterClient(address, device),
            downloadCatalog: _ => Task.FromResult(catalog));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var networks = Find<StackPanel>("ServiceNetworkLists");
        var vpn = Find<ListBox>("TunnelNetworks");
        var direct = Find<ListBox>("DirectNetworks");
        var pane = Find<Border>("ServicePane");
        var page = Find<ScrollViewer>("ServicesPage");
        void SelectService(string service)
        {
            Find<ListBox>("CatalogService").SelectedItem = service;
            Assert.True(networks.IsEffectivelyVisible);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        void CheckFit()
        {
            var bottom = direct.TranslatePoint(new Point(0, direct.Bounds.Height), page)!.Value.Y;
            Assert.InRange(page.Bounds.Height - pane.Bounds.Bottom, 0, 1);
            Assert.InRange(page.Bounds.Height - bottom, 0, 55);
            Assert.Equal(0, Find<ScrollViewer>("ServiceDetailsScroll").ScrollBarMaximum.Y);
        }
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            var filter = Find<ComboBox>("CoverageFilter");
            while (!filter.IsVisible || !filter.IsEnabled) await Task.Delay(10, timeout.Token);
            window.Width = 2100;
            window.Height = 1311;
            SelectService("Google");
            Assert.Equal(64, vpn.ItemCount);
            Assert.Equal(96, direct.ItemCount);
            CheckFit();
            Assert.InRange(vpn.Bounds.Height, 350, page.Bounds.Height / 2);
            Assert.InRange(Math.Abs(vpn.Bounds.Height - direct.Bounds.Height), 0, 1);
            window.Height = 860;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            CheckFit();
            Assert.InRange(vpn.Bounds.Height, 110, 250);
            window.Height = 1311;
            SelectService("Telegram");
            Assert.Single(vpn.Items);
            CheckFit();
            Assert.True(direct.Bounds.Height > 700);
            SelectService("YouTube");
            Assert.Empty(vpn.Items);
            CheckFit();
            Assert.True(direct.Bounds.Height > 700);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".updates.json"); }
    }

    [Fact]
    public void Dns_matches_respect_label_boundaries_exclusions_and_ambiguous_routes()
    {
        var index = new ServiceDnsIndex(new DnsRouteTable("""
            interface Wireguard0
                rename Work
            !
            object-group fqdn media
                description Google
                include example.org
                include www.example.org
                exclude local.example.org
            !
            object-group fqdn unused include example.org
            object-group fqdn complex include example.org
            object-group fqdn addresses include 192.0.2.1
            dns-proxy
                route object-group media Work auto
                route object-group complex Wireguard0
                route object-group complex ISP
                route object-group addresses ISP
            !
            """));
        var match = Assert.Single(index.Match("Google",
            ["EXAMPLE.org", "www.example.org", "notexample.org", "www.local.example.org"]));
        Assert.Equal("Wireguard0", match.List.Route!.Interface);
        Assert.Equal(2, match.Matched);
        Assert.Equal(4, match.Total);
        Assert.Empty(index.Match("Google", ["local.example.org"]));
        Assert.Empty(index.Match("Google", ["other.org"]));
        Assert.Empty(index.Match("addresses", []));
        Assert.Equal(0, Assert.Single(index.Match("Google", [])).Total);
    }

    [AvaloniaFact]
    public async Task Service_with_only_dns_rules_shows_configured_exits_separately_from_ipv4_paths()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "service-dns.txt");
        File.WriteAllText(path + ".language", "ru");
        var device = new ServiceApplyHandler(Baseline + "\n" + """
            object-group fqdn video
                description Media
                include example.org
                exclude static.example.org
            !
            dns-proxy route object-group video Wireguard0 auto
            """);
        var catalog = new RockBlackCatalog(new string('a', 40), DateTimeOffset.UnixEpoch,
            [ServiceProfile.Parse("Google", List, ["www.example.org", "static.example.org"]),
             ServiceProfile.Parse("Telegram", List, ["static.example.org"])]);
        var window = new MainWindow(path, address => new RouterClient(address, device),
            downloadCatalog: _ => Task.FromResult(catalog));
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
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            var filter = Find<ComboBox>("CoverageFilter");
            var tiles = Find<ListBox>("CatalogService");
            while (!filter.IsVisible || !filter.IsEnabled || tiles.ItemCount != 2) await Task.Delay(10, timeout.Token);
            tiles.SelectedItem = "Google";
            window.UpdateLayout();
            var dns = Find<TextBlock>("ServiceDns");
            Assert.True(dns.IsEffectivelyVisible);
            Assert.Contains("Media → Wireguard0", dns.Text);
            Assert.Contains("1 из 2", dns.Text);
            Assert.Equal("IPv4 · Напрямую · 100% адресов", Find<TextBlock>("ServiceCurrent").Text);
            Assert.StartsWith("IPv4", Find<TextBlock>("ServiceSetting").Text);
            var tile = tiles.ContainerFromIndex(0)!;
            Assert.Equal(80, tile.Bounds.Height);
            Assert.Contains(tile.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "DNS · Через VPN");
            Assert.Contains(tile.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "IPv4 · Напрямую");
            var other = tiles.ContainerFromItem("Telegram")!;
            var states = other.GetVisualDescendants().OfType<TextBlock>().Where(text => text.Classes.Contains("serviceState"));
            Assert.Equal("IPv4 · Напрямую", Assert.Single(states).Text);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "services-dns-ru");
            filter.SelectedItem = Find<ComboBoxItem>("FilterAutomatic");
            Assert.Equal("Telegram", Assert.Single(tiles.Items));
            Assert.False(dns.IsVisible);
            filter.SelectedItem = Find<ComboBoxItem>("FilterDns");
            Assert.Equal("Google", Assert.Single(tiles.Items));
            device.ActiveOverride = () => new HttpResponseMessage(HttpStatusCode.Forbidden);
            Click("RouterPageButton");
            Click("ServicesPageButton");
            while (!filter.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.True(dns.IsEffectivelyVisible);
            Assert.Contains("Wireguard0", dns.Text);
            Assert.Contains("IPv4 · Путь не определён", Find<TextBlock>("ServiceCurrent").Text);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Services_show_live_paths_even_without_an_assignment_and_drop_stale_paths_on_error()
    {
        var path = Path.Combine(Path.GetTempPath(), $"service-paths-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var device = new ServiceApplyHandler(Baseline)
        {
            ActiveOverride = () => ActiveResponse("ip route default Wireguard0\nip route 192.0.2.0/25 ISP")
        };
        var catalog = TestCatalog.Create(name => name switch
        {
            "Google" => "route add 198.51.100.0 mask 255.255.255.0 0.0.0.0",
            "Telegram" => "route add 192.0.2.0 mask 255.255.255.0 0.0.0.0",
            _ => "route add 192.0.2.0 mask 255.255.255.128 0.0.0.0"
        });
        var window = new MainWindow(path, address => new RouterClient(address, device),
            downloadCatalog: _ => Task.FromResult(catalog));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var filter = Find<ComboBox>("CoverageFilter");
        var current = Find<TextBlock>("ServiceCurrent");
        var tiles = Find<ListBox>("CatalogService");
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            while (!filter.IsVisible || !filter.IsEnabled) await Task.Delay(10, timeout.Token);
            tiles.SelectedItem = "Google";
            Assert.Equal("IPv4 · Через VPN · 100% адресов", current.Text);
            var networks = Find<StackPanel>("ServiceNetworkLists");
            var tunnel = Find<ListBox>("TunnelNetworks");
            var direct = Find<ListBox>("DirectNetworks");
            Assert.DoesNotContain(networks.GetVisualAncestors(), control => control is Expander);
            Assert.True(tunnel.IsEffectivelyVisible);
            Assert.Equal("198.51.100.0/24", Assert.Single(tunnel.Items.Cast<ServiceNetworkRow>()).Network);
            Assert.Empty(direct.Items);
            Assert.True(Find<TextBlock>("DirectNetworksEmpty").IsVisible);
            tiles.SelectedItem = "YouTube";
            Assert.Equal("IPv4 · Напрямую · 100% адресов", current.Text);
            Assert.True(direct.IsEffectivelyVisible);
            Assert.Empty(tunnel.Items);
            Assert.Equal("192.0.2.0/25", Assert.Single(direct.Items.Cast<ServiceNetworkRow>()).Network);
            tiles.SelectedItem = "Telegram";
            Assert.Equal("IPv4 · Через VPN · 50% адресов\nIPv4 · Напрямую · 50% адресов", current.Text);
            Assert.Equal("IPv4 · Без отдельного правила", Find<TextBlock>("ServiceSetting").Text);
            Assert.True(Find<Grid>("ServicePathBar").IsVisible);
            Assert.True(tunnel.IsEffectivelyVisible);
            Assert.True(direct.IsEffectivelyVisible);
            window.UpdateLayout();
            Assert.Equal("192.0.2.128/25", Assert.Single(tunnel.Items.Cast<ServiceNetworkRow>()).Network);
            Assert.Equal("192.0.2.0/25", Assert.Single(direct.Items.Cast<ServiceNetworkRow>()).Network);
            Assert.False(Find<TextBlock>("ServiceNetworksStatus").IsVisible);
            Assert.DoesNotContain(Find<Expander>("ComparisonEditor"), networks.GetVisualDescendants());

            tiles.SelectedItem = "YouTube";
            Assert.True(direct.IsEffectivelyVisible);
            Assert.False(tunnel.IsEffectivelyVisible);
            Assert.Empty(tunnel.Items);
            Assert.Equal("192.0.2.0/25", Assert.Single(direct.Items.Cast<ServiceNetworkRow>()).Network);

            device.ActiveOverride = () => new HttpResponseMessage(HttpStatusCode.Forbidden);
            Click("RouterPageButton");
            Click("ServicesPageButton");
            while (!filter.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Equal("IPv4 · Путь не определён", current.Text);
            Assert.False(Find<Grid>("ServicePathBar").IsVisible);
            Assert.Empty(tunnel.Items);
            Assert.Empty(direct.Items);
            Assert.False(Find<StackPanel>("ServiceNetworkLists").IsVisible);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); File.Delete(path + ".updates.json"); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_tiles_show_intent_and_a_shared_plan_can_be_extended_or_reset(bool batched)
    {
        var path = Path.Combine(Path.GetTempPath(), $"services-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var device = new ServiceApplyHandler(Baseline);
        var window = new MainWindow(path, address => new RouterClient(address, device),
            downloadCatalog: _ => Task.FromResult(TestCatalog.Create(List)));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task WaitFor(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, timeout.Token);
        }
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            await WaitFor(() => Find<Grid>("RoutesPage").IsVisible);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            var tiles = Find<ListBox>("CatalogService");
            var plans = Find<ListBox>("PlanList");
            var current = Find<TextBlock>("ServiceCurrent");
            await WaitFor(() => Find<ComboBox>("CoverageFilter").IsEnabled);
            var setting = Find<TextBlock>("ServiceSetting");
            Assert.Equal("IPv4 · Напрямую · 100% адресов", current.Text);
            Assert.Equal("IPv4 · Без отдельного правила", setting.Text);
            Click("RouteViaTunnel");
            await WaitFor(() => plans.ItemCount == 1);
            var first = Assert.Single(plans.Items.Cast<PlanRow>());
            Assert.Contains("257", first.Description);
            Assert.Contains("Telegram", first.Description);
            Assert.True(Find<Button>("AddServiceToPlan").IsVisible);
            Assert.True(Find<CheckBox>("RouteBatch").IsChecked);
            Find<CheckBox>("RouteBatch").IsChecked = false;
            Click("AddServiceToPlan");
            await WaitFor(() => Find<ComboBox>("CoverageFilter").IsEnabled);
            Assert.Equal("IPv4 · Напрямую · 100% адресов", current.Text);
            Assert.Contains("В плане", setting.Text);
            tiles.SelectedItem = "Telegram";
            Click("RouteDirect");
            await WaitFor(() => Find<TextBlock>("ServiceStatus").Text?.Contains("192.0.2.0/24") == true);
            Assert.Contains("Google → Wireguard0", Find<TextBlock>("ServiceStatus").Text);
            Assert.Contains("Telegram → ISP", Find<TextBlock>("ServiceStatus").Text);
            Assert.Equal(first, Assert.Single(plans.Items.Cast<PlanRow>()));
            Click("RouteViaTunnel");
            await WaitFor(() => Find<Grid>("PlanPage").IsVisible);
            var joint = Assert.Single(plans.Items.Cast<PlanRow>());
            Assert.Contains("Google → Wireguard0", joint.Description);
            Assert.Contains("Telegram → Wireguard0", joint.Description);
            Assert.Contains("!KM:Google+Telegram", joint.Commands);
            Assert.Empty(device.Commands);
            var batch = Find<CheckBox>("RouteBatch");
            Assert.True(batch.IsEffectivelyVisible);
            Assert.True(batch.IsChecked);
            batch.IsChecked = batched;
            Click("ServicesPageButton");
            Click("PlanPageButton");
            Assert.Equal(batched, batch.IsChecked);
            Click("ApplyPlanButton");
            await WaitFor(() => plans.ItemCount == 0);
            Assert.Equal(batched ? 1 : 0, device.Batches);
            Click("ServicesPageButton");
            await WaitFor(() => Find<ComboBox>("CoverageFilter").IsEnabled);
            tiles.SelectedItem = "YouTube";
            Assert.Equal("IPv4 · Через VPN · 100% адресов", current.Text);
            Assert.Equal("IPv4 · Без отдельного правила", setting.Text);
            Assert.Contains("100%", Find<TextBlock>("CoverageDetails").Text);
            tiles.SelectedItem = "Google";
            Assert.Contains("Wireguard0", setting.Text);
            Assert.True(Find<Button>("RouteAutomatic").IsVisible);
            Click("RouteAutomatic");
            await WaitFor(() => plans.ItemCount == 1);
            var reset = Assert.Single(plans.Items.Cast<PlanRow>());
            Assert.False(batch.IsVisible);
            Assert.Contains("Google → Без отдельного правила", reset.Description);
            Assert.Contains("!KM:Telegram", reset.Commands);
            Click("ApplyPlanButton");
            await WaitFor(() => plans.ItemCount == 0);
            Click("ServicesPageButton");
            await WaitFor(() => Find<ComboBox>("CoverageFilter").IsEnabled);
            tiles.SelectedItem = "Google";
            Assert.Equal("IPv4 · Через VPN · 100% адресов", current.Text);
            Assert.Equal("IPv4 · Без отдельного правила", setting.Text);
            Assert.False(Find<Button>("RouteAutomatic").IsVisible);
            Assert.DoesNotContain("!KM:Google", device.Saved);
            Assert.Contains("!KM:Telegram", device.Saved);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); File.Delete(path + ".updates.json"); }
    }

    [AvaloniaTheory]
    [InlineData(true, "ru")]
    [InlineData(false, "en")]
    public async Task Service_card_can_apply_dns_alone_or_together_with_addresses(bool combined, string language)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "service-route.txt");
        File.WriteAllText(path + ".language", language);
        var device = new ServiceApplyHandler(Baseline);
        var catalog = new RockBlackCatalog(new string('b', 40), DateTimeOffset.UnixEpoch,
            [ServiceProfile.Parse("RB.Bizagi", List), ServiceProfile.Parse("Google", List, ["media.example.org"])]);
        var window = new MainWindow(path, address => new RouterClient(address, device),
            downloadCatalog: _ => Task.FromResult(catalog));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task WaitFor(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, timeout.Token);
        }
        window.Show();
        try
        {
            Find<ComboBox>("ThemePicker").SelectedIndex = combined ? 2 : 1;
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            await WaitFor(() => Find<Grid>("RoutesPage").IsVisible);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            var tiles = Find<ListBox>("CatalogService");
            var plans = Find<ListBox>("PlanList");
            await WaitFor(() => tiles.ItemCount == 2 && Find<ComboBox>("CoverageFilter").IsEnabled);
            tiles.SelectedItem = "RB.Bizagi";
            var addresses = Find<CheckBox>("ServiceByAddress");
            var dns = Find<CheckBox>("ServiceByDns");
            var input = Find<TextBox>("ServiceDomainInput");
            Assert.True(addresses.IsChecked);
            Assert.False(dns.IsChecked == true);
            Assert.False(dns.IsVisible);
            Assert.False(input.IsVisible);
            Assert.True(Find<Button>("RouteViaTunnel").IsEnabled);
            Click("EnterServiceDomains");
            Assert.False(input.IsReadOnly);
            Assert.True(input.IsEffectivelyVisible);
            Assert.True(Find<Button>("RouteViaTunnel").IsEnabled);
            input.Text = "work.example.org";
            await WaitFor(() => dns.IsVisible && dns.IsChecked == true);
            if (!combined)
            {
                tiles.SelectedItem = "Google";
                addresses.IsChecked = false;
                Assert.True(input.IsReadOnly);
                Assert.Equal("media.example.org", input.Text);
                Assert.False(Find<TextBlock>("ServiceScope").IsVisible);
            }
            await DocumentationTests.CaptureAfterLayoutAsync(window, "service-routing-" + language);
            Click(combined ? "RouteViaTunnel" : "RouteDirect");
            await WaitFor(() => plans.ItemCount == 1);
            var row = Assert.Single(plans.Items.Cast<PlanRow>());
            Assert.Contains("DNS", row.Description);
            Assert.Equal(combined, row.Commands.Contains("ip route "));
            Assert.Contains("include " + input.Text, row.Commands);
            Assert.Contains("dns-proxy route object-group domain-name-list-0 " + (combined ? "Wireguard0" : "ISP"), row.Commands);
            Assert.False(Find<Button>("AddServiceToPlan").IsVisible);
            Assert.Empty(device.Commands);
            if (combined)
            {
                await DocumentationTests.CaptureAfterLayoutAsync(window, "service-plan-" + language);
                window.UpdateLayout();
                var undo = Assert.Single(plans.GetVisualDescendants().OfType<Button>(), b => ReferenceEquals(b.DataContext, row));
                undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(0, plans.ItemCount);
                Assert.True(Find<ScrollViewer>("ServicesPage").IsVisible);
                Assert.Equal("work.example.org", input.Text);
                Assert.Empty(device.Commands);
                Click("RouteViaTunnel");
                await WaitFor(() => plans.ItemCount == 1);
                Assert.True(Find<CheckBox>("RouteBatch").IsChecked);
            }
            Click("ApplyPlanButton");
            await WaitFor(() => plans.ItemCount == 0 && Find<ScrollViewer>("ServicesPage").IsVisible);
            await WaitFor(() => Find<TextBlock>("ServiceDns").IsEffectivelyVisible);
            Assert.Equal(combined ? "RB.Bizagi" : "Google", tiles.SelectedItem);
            Assert.Equal(combined ? 1 : 0, device.Batches);
            Assert.Equal(combined, device.Saved.Contains("!KM:RB.Bizagi"));
            Assert.Equal(combined ? "work.example.org" : "media.example.org", input.Text);
            Assert.True(input.IsReadOnly);
            Assert.Single(device.Commands, command => command == "system configuration save");
            Assert.Equal("system configuration save", device.Commands.Last());
            Click("RouteAutomatic");
            await WaitFor(() => plans.ItemCount == 1);
            var reset = Assert.Single(plans.Items.Cast<PlanRow>());
            Assert.Equal(combined, reset.Commands.Contains("no ip route "));
            Assert.Contains("no dns-proxy route object-group domain-name-list-0", reset.Commands);
            Assert.DoesNotContain("no object-group fqdn", reset.Commands);
            Click("ApplyPlanButton");
            await WaitFor(() => plans.ItemCount == 0 && Find<ScrollViewer>("ServicesPage").IsVisible);
            Assert.DoesNotContain("dns-proxy route", device.Saved);
            Assert.DoesNotContain("!KM:", device.Saved);
            Assert.Contains("include " + input.Text, device.Saved);
            Assert.Equal(2, device.Commands.Count(command => command == "system configuration save"));
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task Six_service_routes_can_be_saved_when_mobile_dns_and_lan_address_use_alternate_notation()
    {
        const string saved = "interface UsbQmi0\n    mobile no name-servers\nexit\n" +
            "interface Bridge0\n    ip address 192.168.0.1 255.255.255.0\nexit\ninterface Wireguard1\nip route default UsbQmi0";
        var running = saved.Replace("mobile no name-servers", "no mobile name-servers")
            .Replace("192.168.0.1 255.255.255.0", "192.168.0.1/24");
        var device = new ServiceApplyHandler(saved, running);
        using var client = new RouterClient(Address, device);
        var stored = await client.ReadStartupConfigurationAsync("admin", "example");
        var draft = await client.ReadLiveDraftAsync(stored, default);
        Assert.Equal(running, draft.Baseline);
        Assert.Equal(saved, draft.SavedBaseline);
        Assert.Null(draft.InitialDifference);
        var service = TelegramProfile();
        Assert.Equal(6, draft.StageServiceDestination(service, "Wireguard1", await client.ReadActiveRoutesAsync()).Added);
        await client.CheckPlanSnapshotAsync(draft, default);
        Assert.Empty(device.Commands);
        var result = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(0, device.Batches);
        Assert.Equal(7, device.Commands.Count);
        Assert.Equal("system configuration save", device.Commands.Last());
        foreach (var network in service.Networks)
            Assert.Contains($"ip route {network} Wireguard1 !KM:Telegram", result);
    }

    private sealed class ServiceApplyHandler(string baseline, string? initialRunning = null) : HttpMessageHandler
    {
        public int Batches { get; private set; }
        public int ExpectedBatchSize { get; init; } = 2;
        public Func<HttpResponseMessage>? ActiveOverride { get; set; }
        public string Saved { get; private set; } = baseline;
        public List<string> Commands { get; } = [];
        private readonly List<string> running = (initialRunning ?? baseline).Split('\n').ToList();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/auth") return new(HttpStatusCode.OK);
            if (request.RequestUri.AbsolutePath == "/ci/startup-config.txt")
                return new(HttpStatusCode.OK) { Content = new StringContent(Saved) };
            if (request.RequestUri.AbsolutePath == "/rci/show/running-config")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = running.ToArray() }) };
            if (request.RequestUri.AbsolutePath == "/rci/show/ip/route")
                return ActiveOverride?.Invoke() ?? ActiveResponse(string.Join('\n', running));
            Assert.Equal("/rci/", request.RequestUri.AbsolutePath);
            using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
            if (body!.RootElement.ValueKind == JsonValueKind.Array)
            {
                var batch = body.RootElement.EnumerateArray().Select(item => item.GetProperty("parse").GetString()!).ToArray();
                Assert.Equal(ExpectedBatchSize, batch.Length);
                foreach (var item in batch)
                {
                    Assert.StartsWith(batch[0].StartsWith("no ") ? "no ip route " : "ip route ", item);
                    Apply(item);
                }
                Batches++;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(batch.Select(_ =>
                    new { parse = new { status = new[] { new { status = "message" } } } })) };
            }
            Apply(body.RootElement.GetProperty("parse").GetString()!);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } }) };
        }

        private void Apply(string command)
        {
            Commands.Add(command);
            if (command == "system configuration save") Saved = string.Join('\n', running);
            else if (command.StartsWith("no ip route ") || command.StartsWith("no dns-proxy route "))
            {
                var flat = command[3..];
                var nested = flat.StartsWith("dns-proxy ") ? "    " + flat["dns-proxy ".Length..] : null;
                Assert.Equal(1, running.RemoveAll(r => r == flat || r.StartsWith(flat + " ") ||
                    nested != null && (r == nested || r.StartsWith(nested + " "))));
            }
            else running.Add(command);
        }
    }

    private static HttpResponseMessage ActiveResponse(string config) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(RouteReport.Read(new StringReader(config)).Routes.Select(row => new
        {
            destination = row.Network, @interface = row.Fields.Exit, gateway = "0.0.0.0", metric = 10
        }))
    };

    internal sealed class SnapshotHandler(string configuration = Baseline) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            if (request.RequestUri!.AbsolutePath == "/rci/show/interface") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (request.RequestUri!.AbsolutePath == "/rci/show/ip/route") return Task.FromResult(ActiveResponse(configuration));
            if (request.RequestUri.AbsolutePath == "/rci/show/running-config")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { message = configuration.Split('\n') })
                });
            Assert.Contains(request.RequestUri.AbsolutePath, new[] { "/auth", "/ci/startup-config.txt" });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(configuration) });
        }
    }
}
