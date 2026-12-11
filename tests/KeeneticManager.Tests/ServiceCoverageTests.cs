using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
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
        var all = ServiceCoverage.Calculate(report);
        Assert.Equal(new[] { "192.0.2.0/24", "192.0.2.208/28" }, all.Select(r => r.Network));
        Assert.Equal(new[] { "Work", "Calls", "Work+Calls" }, all[0].Sources.Select(s => s.Owners));
        Assert.Equal(report.Routes.Take(3).Select(r => r.Network), all[0].Sources.Select(s => s.Network));
        var withoutWork = ServiceCoverage.Calculate(report, "Work");
        Assert.Equal(new[] { "192.0.2.128/25", "192.0.2.208/28" }, withoutWork.Select(r => r.Network));
        Assert.All(withoutWork[0].Sources, s => Assert.Equal("Calls", s.Owners));
        var withoutCalls = ServiceCoverage.Calculate(report, "Calls");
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
        Assert.Equal(8, ServiceCoverage.Calculate(report).Count);
        var remaining = ServiceCoverage.Calculate(report, "A");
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
            window.FindControl<ComboBox>("CatalogService")!.SelectedItem = "Calls";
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
}