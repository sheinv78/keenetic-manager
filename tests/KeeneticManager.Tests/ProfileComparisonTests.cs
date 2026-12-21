using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ProfileComparisonTests
{
    private static AssignedProfile Assign(string name, string exit, string networks) =>
        new(ServiceProfile.FromNetworks(name, networks), exit);

    [Fact]
    public void Uses_longest_saved_prefix_and_retains_all_requested_exits_for_overlapping_ranges()
    {
        const string config = """
            ip route default ISP
            ip route 192.0.2.0/25 VPN
            ip route 192.0.2.32/27 ISP !Manual
            ip route 192.0.2.192/26 VPN metric 20
            ip route 192.0.2.192/26 ISP metric 10
            ip policy Guest
                ip route 192.0.2.0/24 GuestVPN
            """;
        var snapshot = RouteReport.Read(new StringReader(config));
        var work = Assign("Work", "VPN", "192.0.2.0/24");
        var calls = Assign("Calls", "ISP", "192.0.2.64/26");
        var rows = ProfileRouteComparison.Compare(snapshot, [work, calls]).ToDictionary(r => r.Network);
        Assert.Equal(5, rows.Count);
        Assert.Equal(CoverageDifference.Covered, rows["192.0.2.0/27"].Difference);
        var manual = rows["192.0.2.32/27"];
        Assert.Equal(CoverageDifference.OtherExit, manual.Difference);
        Assert.Equal("Manual", Assert.Single(manual.Saved).Fields.Comment);
        var overlap = rows["192.0.2.64/26"];
        Assert.Equal(CoverageDifference.ProfileConflict, overlap.Difference);
        Assert.Equal(new[] { "Calls", "Work" }, overlap.Desired.Select(p => p.Name));
        Assert.Equal(CoverageDifference.DefaultOnly, rows["192.0.2.128/26"].Difference);
        Assert.Equal(CoverageDifference.Review, rows["192.0.2.192/26"].Difference);
        Assert.Equal(2, rows["192.0.2.192/26"].Saved.Count);
    }

    [Fact]
    public void Absent_routes_and_same_exit_shared_hosts_are_recognized_at_the_upper_ipv4_boundary()
    {
        var a = Assign("A", "ISP", "255.255.255.254/31");
        var b = Assign("B", "ISP", "255.255.255.255");
        var snapshot = RouteReport.Read(new StringReader("ip route 255.255.255.255 ISP"));
        var result = ProfileRouteComparison.Compare(snapshot, [a, b]);
        Assert.Equal(new[] { "255.255.255.254/32", "255.255.255.255/32" }, result.Select(r => r.Network));
        Assert.Equal(CoverageDifference.Missing, result[0].Difference);
        Assert.Equal(CoverageDifference.Covered, result[1].Difference);
        Assert.Equal(2, result[1].Desired.Count);
    }

    [Fact]
    public void Dropped_ranges_separate_remaining_coverage_from_old_bindings_and_new_demand()
    {
        const string config = """
            ip route 192.0.2.0/24 VPN !KM:Work+Unselected
            ip route 192.0.2.128/26 VPN !KM:Calls
            ip route 192.0.2.192/26 ISP !Manual
            ip route 198.51.100.0/24 VPN !Work
            ip route 203.0.113.0/24 VPN !KM:Work
            """;
        var snapshot = RouteReport.Read(new StringReader(config));
        var selected = new[] { Assign("Work", "VPN", "192.0.2.0/25"), Assign("Calls", "VPN", "192.0.2.128/26"),
            Assign("New", "ISP", "192.0.2.192/26") };
        var rows = ProfileRouteComparison.FindDroppedRanges(snapshot, selected).ToDictionary(r => r.Network);
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "Calls", "Unselected" }, rows["192.0.2.128/26"].RetainedOwners);
        Assert.Equal(new[] { "Work" }, rows["192.0.2.128/26"].DroppedOwners);
        Assert.Equal(new[] { 1, 2 }, rows["192.0.2.128/26"].Sources.Select(s => s.Line));
        Assert.Equal(new[] { "Unselected" }, rows["192.0.2.192/26"].RetainedOwners);
        Assert.Equal(selected[2], Assert.Single(rows["192.0.2.192/26"].Requested));
        Assert.Empty(rows["203.0.113.0/24"].RetainedOwners);
    }

    [AvaloniaFact]
    public async Task File_comparison_filters_interfaces_and_resets_explicit_choices_when_switching_files()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        window.Show();
        try
        {
            using var file = new MemoryStream("""
                interface Bridge0
                    description Home
                interface WifiMaster0
                interface PPPoE0
                    description ISP
                interface Wireguard1
                ip route 192.0.2.0/24 Bridge0
                """u8.ToArray());
            await window.ReadConfigurationAsync("full.txt", file);
            var picker = window.FindControl<ComboBox>("ServiceExit")!;
            var showAll = window.FindControl<CheckBox>("ShowAllServiceExits")!;
            Assert.Equal(["PPPoE0", "Wireguard1"], picker.Items.Cast<string>());
            Assert.Equal("ISP (PPPoE0)", Assert.IsType<TextBlock>(picker.ItemTemplate!.Build("PPPoE0")).Text);
            showAll.IsChecked = true;
            Assert.Equal(["Bridge0", "PPPoE0", "WifiMaster0", "Wireguard1"], picker.Items.Cast<string>());
            picker.SelectedItem = "Bridge0";
            using var routes = new MemoryStream("ip route default ISP\nip route 192.0.2.0/24 Bridge0\nip route 203.0.113.0/24 VPN"u8.ToArray());
            await window.ReadConfigurationAsync("routes.txt", routes);
            Assert.False(showAll.IsChecked);
            Assert.Null(picker.SelectedItem);
            Assert.Equal(["ISP", "VPN"], picker.Items.Cast<string>());
            showAll.IsChecked = true;
            Assert.Contains("Bridge0", picker.Items.Cast<string>());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task File_snapshot_compares_multiple_loaded_profiles_and_invalidates_changed_selection()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(path, downloadCatalog: _ => Task.FromResult(TestCatalog.Create("route add 192.0.2.0 mask 255.255.255.0 0.0.0.0")));
        window.Show();
        try
        {
            using var file = new MemoryStream(Encoding.UTF8.GetBytes("ip route default ISP\nip route 192.0.2.0/24 VPN\nip route 203.0.113.0/24 ISP !KM:Telegram+Local"));
            await window.ReadConfigurationAsync("example.txt", file);
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click("ServicesPageButton");
            await window.CheckUpdatesAsync(catalogOnly: true);
            Click("UpdatesPageButton");
            var comparison = window.FindControl<Expander>("ComparisonEditor")!;
            comparison.IsExpanded = true;
            window.UpdateLayout();
            Assert.True(comparison.IsEffectivelyVisible);
            void Add(string name, string exit)
            {
                window.FindControl<ComboBox>("ComparisonService")!.SelectedItem = name;
                window.FindControl<ComboBox>("ServiceExit")!.SelectedItem = exit;
                Assert.True(window.FindControl<Button>("AddComparisonProfile")!.IsEnabled);
                Click("AddComparisonProfile");
            }
            Add("Google", "VPN");
            Add("Telegram", "ISP");
            await window.CompareProfilesAsync();
            var results = window.FindControl<ListBox>("ComparisonResults")!;
            string row = Assert.IsType<ComparisonRangeRow>(Assert.Single(results.Items)).Description;
            Assert.Contains("Google → VPN", row);
            Assert.Contains("Telegram → ISP", row);
            Assert.Contains("#2", row);
            var dropped = window.FindControl<ListBox>("DroppedRangesList")!;
            string observed = Assert.IsType<DroppedBindingRow>(Assert.Single(dropped.Items)).Description;
            Assert.Contains("203.0.113.0/24", observed);
            Assert.Contains("Local", observed);
            Assert.Contains("#3", observed);
            dropped.SelectedIndex = 0;
            Assert.True(window.FindControl<Button>("StageDroppedBindings")!.IsEnabled);
            Click("StageDroppedBindings");
            var list = window.FindControl<ListBox>("PlanList")!;
            var preview = Assert.IsType<PlanRow>(Assert.Single(list.Items));
            Assert.Contains("ip route 203.0.113.0/24 ISP !KM:Local", preview.Commands);
            Assert.False(window.FindControl<Button>("ApplyPlanButton")!.IsEnabled);
            window.UpdateLayout();
            list.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.DataContext, preview))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(list.Items);
            Click("UpdatesPageButton");
            Add("Telegram", "VPN");
            Assert.Empty(results.Items);
            var assignments = window.FindControl<ListBox>("ComparisonProfiles")!;
            Assert.Equal(2, assignments.ItemCount);
            assignments.SelectedIndex = 0;
            Click("RemoveComparisonProfile");
            Assert.Single(assignments.Items);
            await window.CompareProfilesAsync();
            Assert.Contains("Telegram → VPN", Assert.IsType<ComparisonRangeRow>(Assert.Single(results.Items)).Description);
            Assert.False(window.FindControl<Button>("ApplyPlanButton")!.IsEnabled);
            using var second = new MemoryStream("ip route default ISP"u8.ToArray());
            await window.ReadConfigurationAsync("replacement.txt", second);
            Assert.Empty(assignments.Items);
            Assert.Empty(dropped.Items);
            Assert.Empty(results.Items);
        }
        finally { window.Close(); }
    }
}
