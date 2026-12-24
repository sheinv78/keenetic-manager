using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ServiceCoverageTests
{
    private const string Config = """
        ip route 192.0.2.0/25 VPN auto !KM:Work
        ip route 192.0.2.128/25 VPN auto !KM:Calls
        ip route 192.0.2.192/26 VPN auto !KM:Work+Calls
        ip route 192.0.2.208/28 ISP !Manual
        """;

    [Fact]
    public void Adjacent_and_nested_ranges_keep_owners_and_rebuild_from_source_after_each_exclusion()
    {
        var report = RouteReport.Read(new StringReader(Config));
        var all = Core.ServiceCoverage.Calculate(report);
        Assert.Equal(new[] { "192.0.2.0/24", "192.0.2.208/28" }, all.Select(r => r.Network));
        Assert.Equal(new[] { "Work", "Calls", "Work+Calls" }, all[0].Sources.Select(s => s.Owners));
        Assert.Equal(report.Routes.Take(3).Select(r => r.Network), all[0].Sources.Select(s => s.Network));
        var withoutWork = Core.ServiceCoverage.Calculate(report, "Work");
        Assert.Equal(new[] { "192.0.2.128/25", "192.0.2.208/28" }, withoutWork.Select(r => r.Network));
        Assert.All(withoutWork[0].Sources, s => Assert.Equal("Calls", s.Owners));
        var withoutCalls = Core.ServiceCoverage.Calculate(report, "Calls");
        Assert.Equal(new[] { "192.0.2.0/25", "192.0.2.192/26", "192.0.2.208/28" }, withoutCalls.Select(r => r.Network));
        foreach (var result in new[] { all, withoutWork, withoutCalls })
            Assert.Equal("ISP !Manual", result[^1].Parameters);
    }

    [Fact]
    public void Manual_ancestors_competing_exits_metrics_and_different_options_are_barriers()
    {
        const string input = """
            ip route 10.0.0.0/8 VPN !KM:A
            ip route 10.1.0.0/16 ISP
            ip route 10.1.2.0/24 VPN !KM:A
            ip route 192.0.2.0/25 VPN auto !KM:A
            ip route 192.0.2.128/25 VPN !KM:B
            ip route 203.0.113.0/24 ISP metric 10 !KM:A
            ip route 203.0.113.0/24 VPN metric 20 !KM:B
            ip route 198.51.100.0/24 VPN metric 30 !KM:A
            """;
        var report = RouteReport.Read(new StringReader(input));
        Assert.Equal(8, Core.ServiceCoverage.Calculate(report).Count);
        var remaining = Core.ServiceCoverage.Calculate(report, "A");
        Assert.Equal(5, remaining.Count);
        Assert.Contains(remaining, r => r.Parameters == "ISP metric 10 !KM:A");
        Assert.Contains(remaining, r => r.Parameters == "VPN metric 20 !KM:B");
        Assert.Contains(remaining, r => r.Parameters == "VPN metric 30 !KM:A");
    }

    [AvaloniaFact]
    public async Task File_snapshot_supports_comparison_and_replaces_results_with_the_next_snapshot()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            using var file = new MemoryStream(Encoding.UTF8.GetBytes(Config));
            await window.ReadConfigurationAsync("example.txt", file);
            window.FindControl<Button>("ServicesPageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<ListBox>("CatalogService")!.SelectedItem = "Calls";
            await window.CompareCoverageAsync();
            Assert.Equal(2, window.FindControl<ListBox>("CoverageBefore")!.ItemCount);
            Assert.Equal(3, window.FindControl<ListBox>("CoverageAfter")!.ItemCount);
            Assert.False(window.FindControl<Button>("ApplyPlanButton")!.IsEnabled);
            using var replacement = new MemoryStream("ip route default ISP"u8.ToArray());
            await window.ReadConfigurationAsync("next.txt", replacement);
            Assert.Equal(0, window.FindControl<ListBox>("CoverageAfter")!.ItemCount);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void Overlaps_count_addresses_once_and_keep_all_exits_separate_from_owners()
    {
        var index = new ServiceRoutingIndex(RouteReport.Read(new StringReader("""
            ip route default ISP
            ip route 192.0.2.128/25 VPN !KM:Work+Shared
            ip route 192.0.2.0/25 ISP
            ip route 192.0.2.0/25 ISP
            ip route 192.0.2.64/26 Backup
            ip route 198.51.100.0/24 reject
            ip route 203.0.112.0/20 ISP
            ip route 255.255.255.255 VPN
            """)));
        var profile = ServiceProfile.FromNetworks("Work",
            "192.0.2.0/24\n198.51.100.0/24\n203.0.113.1\n203.0.113.6\n255.255.255.255");
        var match = index.Measure(profile);
        Assert.Equal(515UL, match.Total);
        Assert.Equal(259UL, match.Covered);
        Assert.Equal(["Backup", "ISP", "VPN"], match.Exits);
        Assert.Equal(["VPN"], index.BoundExits("Work"));
        Assert.Equal(["VPN"], index.BoundExits("Shared"));
        Assert.Empty(index.BoundExits("Other"));
    }

    [Fact]
    public void Pending_changes_do_not_count_as_configured_routes()
    {
        var draft = new RouteDraft(new Uri("http://192.0.2.1"), "interface VPN\nip route default VPN");
        var profile = ServiceProfile.FromNetworks("Work", "192.0.2.0/24");
        Assert.Equal(1, draft.StageService(profile, "VPN").Added);
        var index = new ServiceRoutingIndex(draft.Report);
        Assert.Empty(index.Owners);
        Assert.Equal(0UL, index.Measure(profile).Covered);
    }

    [Fact]
    public void Snapshot_counts_comments_separately_from_service_bindings_and_skips_numeric_labels()
    {
        var snapshot = RouteReport.Read(new StringReader("""
            ip route 192.0.2.0/24 VPN !Microsoft+LinkedIn
            ip route 198.51.100.0/24 VPN !KM:Microsoft
            ip route 203.0.113.0/24 VPN !12
            """));
        var services = snapshot.ReadServices();
        Assert.Equal(2, services.Count);
        Assert.Contains(new SnapshotService("Microsoft", "VPN", 2, 1), services);
        Assert.Contains(new SnapshotService("LinkedIn", "VPN", 1, 1), services);
    }

    [AvaloniaFact]
    public async Task Plain_route_labels_do_not_create_profiles_or_duplicate_catalog_tiles()
    {
        var path = Path.Combine(Path.GetTempPath(), $"labels-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var catalog = new RockBlackCatalog(new string('a', 40), DateTimeOffset.UnixEpoch, [
            ServiceProfile.Parse("RB.ChatGPT", "route add 192.0.2.0 mask 255.255.255.0 0.0.0.0")
        ]);
        var window = new MainWindow(path, downloadCatalog: _ => Task.FromResult(catalog));
        window.Show();
        try
        {
            var tiles = window.FindControl<ListBox>("CatalogService")!;
            var filter = window.FindControl<ComboBox>("CoverageFilter")!;
            var details = window.FindControl<TextBlock>("CoverageDetails")!;
            async Task Load(string config)
            {
                using var file = new MemoryStream(Encoding.UTF8.GetBytes(config));
                await window.ReadConfigurationAsync("routes.txt", file);
                window.FindControl<Button>("ServicesPageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!filter.IsEnabled) await Task.Delay(10, timeout.Token);
                window.UpdateLayout();
            }
            await Load("""
                ip route 192.0.2.0/24 Wireguard1 !ChatGPT
                ip route 198.51.100.1 Wireguard1 !4
                ip route 198.51.100.2 Wireguard1 !12
                ip route 198.51.100.3 Wireguard1 !Google
                """);
            Assert.Equal(ServiceProfile.LegacyCatalogNames, tiles.Items.Cast<string>());
            Assert.False(filter.IsVisible);
            Assert.False(window.FindControl<StackPanel>("ExitPicker")!.IsVisible);
            Assert.False(window.FindControl<Expander>("ComparisonEditor")!.IsVisible);
            Assert.Contains("Wireguard1", details.Text);
            Assert.Contains("RockBlack", details.Text);
            Assert.DoesNotContain("Нет данных", details.Text);
            Assert.DoesNotContain(window.FindControl<Border>("CatalogPane")!.GetVisualDescendants(),
                control => control is Expander);
            await window.CheckUpdatesAsync(catalogOnly: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!filter.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Equal("RB.ChatGPT", Assert.Single(tiles.Items.Cast<string>()));
            Assert.Contains("«ChatGPT»", details.Text);
            Assert.Contains("без привязки", details.Text);
            await Load("ip route 192.0.2.0/24 VPN !KM:Work");
            Assert.Contains("Work", tiles.Items.Cast<string>());
            var tile = Assert.IsAssignableFrom<Control>(tiles.ItemTemplate!.Build("Work"));
            Assert.Contains("Привязка в файле", Assert.IsType<string>(ToolTip.GetTip(tile)));
            Assert.DoesNotContain("Локальный профиль", Assert.IsType<string>(ToolTip.GetTip(tile)));
            tiles.SelectedItem = "Work";
            Assert.Contains("VPN", details.Text);
            Assert.True(window.FindControl<StackPanel>("ExitPicker")!.IsVisible);
        }
        finally
        {
            window.Close();
            File.Delete(path + ".language");
            File.Delete(path + ".updates.json");
        }
    }

    [Fact]
    public void Active_paths_count_unique_addresses_by_longest_prefix_and_metric()
    {
        var profile = ServiceProfile.FromNetworks("Work", "192.0.2.0/24\n192.0.2.1\n255.255.255.255");
        var paths = new ServicePathIndex([
            new("0.0.0.0/0", "PPPoE0", "", 1),
            new("192.0.2.0/25", "Wireguard1", "", 20),
            new("192.0.2.0/26", "PPPoE0", "", 30),
            new("192.0.2.128/26", "Wireguard2", "", 10),
            new("192.0.2.128/26", "PPPoE0", "", 15),
            new("255.255.255.255/32", "Wireguard2", "", null)
        ]).Measure(profile);
        Assert.Equal(257UL, paths.Total);
        Assert.Equal(128UL, paths.ByExit["PPPoE0"]);
        Assert.Equal(64UL, paths.ByExit["Wireguard1"]);
        Assert.Equal(65UL, paths.ByExit["Wireguard2"]);
        Assert.Equal(0UL, paths.Unknown);
        Assert.Equal(["192.0.2.0/26 PPPoE0", "192.0.2.64/26 Wireguard1", "192.0.2.128/26 Wireguard2",
            "192.0.2.192/26 PPPoE0", "255.255.255.255/32 Wireguard2"],
            paths.Networks().Select(n => $"{n.Network} {n.Exit}"));
    }

    [Fact]
    public void Service_networks_split_around_one_host_and_merge_redundant_routes_only_within_the_service()
    {
        var profile = ServiceProfile.FromNetworks("Work", "192.0.2.0/29\n192.0.2.16/30");
        var paths = new ServicePathIndex([
            new("0.0.0.0/0", "ISP", "", 1),
            new("192.0.2.3/32", "Wireguard1", "", 20),
            new("192.0.2.5/32", "ISP", "", 1)
        ]).Measure(profile);
        Assert.Equal(["192.0.2.0/31 ISP", "192.0.2.2/32 ISP", "192.0.2.3/32 Wireguard1",
            "192.0.2.4/30 ISP", "192.0.2.16/30 ISP"], paths.Networks().Select(n => $"{n.Network} {n.Exit}"));
    }

    [Fact]
    public void Unresolved_specific_routes_never_inherit_the_default_path()
    {
        var profile = ServiceProfile.FromNetworks("Work", "192.0.2.0/24");
        var paths = new ServicePathIndex([
            new("0.0.0.0/0", "Wireguard1", "", 1),
            new("192.0.2.0/26", "Wireguard1", "", 10),
            new("192.0.2.0/26", "ISP", "", 10),
            new("192.0.2.64/26", "reject", "", null),
            new("192.0.2.128/26", "Wireguard1", "", null),
            new("192.0.2.128/26", "ISP", "", 10)
        ]).Measure(profile);
        Assert.Equal(64UL, paths.ByExit["Wireguard1"]);
        Assert.Equal(192UL, paths.Unknown);
        Assert.Equal("192.0.2.192/26", Assert.Single(paths.Networks()).Network.ToString());
        Assert.Equal(256UL, new ServicePathIndex([]).Measure(profile).Unknown);
    }

    [AvaloniaFact]
    public async Task Tiles_filter_by_address_paths_independently_of_explicit_rules()
    {
        var path = Path.Combine(Path.GetTempPath(), $"coverage-{Guid.NewGuid():N}");
        var directory = Directory.CreateDirectory(path + ".profiles");
        var custom = Path.Combine(directory.FullName, "profile-Work.txt");
        var broken = Path.Combine(directory.FullName, "profile-Broken.txt");
        File.WriteAllText(custom, "192.0.2.17");
        File.WriteAllBytes(broken, [0xff]);
        File.WriteAllText(path + ".language", "ru");
        var catalog = new RockBlackCatalog(new string('a', 40), DateTimeOffset.UnixEpoch, [
            ServiceProfile.Parse("Google", "route add 192.0.2.0 mask 255.255.255.0 0.0.0.0"),
            ServiceProfile.Parse("Telegram", "route add 198.51.100.0 mask 255.255.255.0 0.0.0.0"),
            ServiceProfile.Parse("YouTube", "route add 203.0.113.0 mask 255.255.255.0 0.0.0.0")
        ]);
        var window = new MainWindow(path, downloadCatalog: _ => Task.FromResult(catalog));
        window.Show();
        try
        {
            var tiles = window.FindControl<ListBox>("CatalogService")!;
            var filter = window.FindControl<ComboBox>("CoverageFilter")!;
            var details = window.FindControl<TextBlock>("CoverageDetails")!;
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            async Task Load(string text)
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
                await window.ReadConfigurationAsync("snapshot.txt", stream);
                Click("ServicesPageButton");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!filter.IsVisible || !filter.IsEnabled) await Task.Delay(10, timeout.Token);
                window.UpdateLayout();
            }

            Click("ServicesPageButton");
            Click("RefreshCatalog");
            Assert.False(filter.IsVisible);
            Assert.Contains("подключитесь", details.Text);
            await Load("""
                ip route default ISP
                ip route 192.0.2.0/25 Wireguard1 !KM:Google
                ip route 198.51.100.0/25 VPN
                ip route 198.51.100.128/25 ISP
                ip route 203.0.113.0/24 ISP !KM:YouTube
                """);
            var captions = tiles.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.Contains("IPv4 · Через VPN", captions);
            Assert.Contains("IPv4 · Напрямую", captions);
            Assert.Contains("IPv4 · VPN и напрямую", captions);
            Assert.Contains("IPv4 · Путь не определён", captions);
            Assert.DoesNotContain(captions, caption => caption?.Contains("Частично") == true);
            Assert.Contains("Work · Локальный профиль", captions);
            Border Frame(string name) => tiles.ContainerFromItem(name)!.GetVisualDescendants()
                .OfType<Border>().Single(border => border.Classes.Contains("serviceTile"));
            static Color Fill(Border frame) => Assert.IsAssignableFrom<ISolidColorBrush>(frame.Background).Color;
            Assert.Equal(Color.Parse("#CBECE4"), Fill(Frame("Work")));
            Assert.Equal(Color.Parse("#DFEDFC"), Fill(Frame("YouTube")));
            Assert.Equal(Color.Parse("#FFE9CE"), Fill(Frame("Google")));
            var theme = window.FindControl<ComboBox>("ThemePicker")!;
            theme.SelectedIndex = 2;
            Assert.Equal(Color.Parse("#15453E"), Fill(Frame("Work")));
            Assert.Equal(Color.Parse("#213F5C"), Fill(Frame("YouTube")));
            Assert.Equal(Color.Parse("#4D3927"), Fill(Frame("Google")));
            theme.SelectedIndex = 1;
            Assert.NotNull(Frame("Google").BorderBrush);
            tiles.SelectedItem = "Work";
            window.UpdateLayout();
            Assert.Equal(Color.Parse("#CBECE4"), Fill(Frame("Work")));
            Assert.Equal(Color.Parse("#FFE9CE"), Fill(Frame("Google")));
            Assert.NotNull(Frame("Work").BorderBrush);
            Assert.Null(Frame("Google").BorderBrush);
            tiles.SelectedItem = "Google";
            Assert.Contains("128 из 256", details.Text);
            Assert.Contains("50%", details.Text);
            Assert.Contains("Привязка к сервису на Wireguard1", details.Text);
            var networks = window.FindControl<StackPanel>("ServiceNetworkLists")!;
            Assert.True(networks.IsEffectivelyVisible);
            var tunnels = window.FindControl<ListBox>("TunnelNetworks")!;
            var direct = window.FindControl<ListBox>("DirectNetworks")!;
            Assert.Equal("192.0.2.0/25", Assert.Single(tunnels.Items.Cast<ServiceNetworkRow>()).Network);
            Assert.Equal("192.0.2.128/25", Assert.Single(direct.Items.Cast<ServiceNetworkRow>()).Network);
            filter.SelectedIndex = 1;
            Assert.Equal("Work", Assert.Single(tiles.Items.Cast<string>()));
            Assert.True(networks.IsEffectivelyVisible);
            Assert.Equal("192.0.2.17/32", Assert.Single(tunnels.Items.Cast<ServiceNetworkRow>()).Network);
            Assert.True(window.FindControl<Expander>("CustomServiceDetails")!.IsVisible);
            filter.SelectedIndex = 2;
            Assert.Equal("YouTube", Assert.Single(tiles.Items.Cast<string>()));
            filter.SelectedIndex = 3;
            Assert.Equal(["Telegram", "Broken", "Work"], tiles.Items.Cast<string>());
            Assert.Contains("ISP, VPN", details.Text);
            Assert.Contains("без привязки", details.Text);
            Assert.Contains("100%", details.Text);
            filter.SelectedIndex = 4;
            Assert.Equal(["Google", "Telegram"], tiles.Items.Cast<string>());
            filter.SelectedIndex = 5;
            Assert.Equal("Broken", Assert.Single(tiles.Items.Cast<string>()));
            await Load("ip route default ISP\nip route 192.0.2.0/25 Wireguard1 !KM:Office");
            tiles.SelectedItem = "Office";
            var current = window.FindControl<TextBlock>("ServiceCurrent")!;
            Assert.Contains("Через VPN · 100% адресов", current.Text);
            Assert.Contains("Только для сетей из правила сервиса", current.Text);
            Assert.Contains("Оценка по файлу", current.Text);
            await Load("ip route default ISP\nip route 192.0.2.0/25 Bridge0");
            tiles.SelectedItem = "Google";
            Assert.True(networks.IsEffectivelyVisible);
            Assert.Empty(tunnels.Items);
            Assert.Equal("192.0.2.128/25", Assert.Single(direct.Items.Cast<ServiceNetworkRow>()).Network);
            Assert.True(window.FindControl<TextBlock>("ServiceNetworksStatus")!.IsVisible);
            await Load("ip route default ISP");
            Assert.Equal(0, filter.SelectedIndex);
            filter.SelectedIndex = 3;
            Assert.Equal(5, tiles.ItemCount);
            filter.SelectedIndex = 2;
            Assert.Equal(4, tiles.ItemCount);
            window.FindControl<TextBox>("CatalogSearch")!.Text = "tube";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal("YouTube", Assert.Single(tiles.Items.Cast<string>()));
        }
        finally
        {
            window.Close();
            File.Delete(path + ".language");
            File.Delete(path + ".updates.json");
            File.Delete(custom);
            File.Delete(broken);
            directory.Delete();
        }
    }
}
