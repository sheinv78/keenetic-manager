using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class CommentReportTests
{
    [Fact]
    public void Preserves_every_match_and_counts_overlapping_addresses_once()
    {
        var report = CommentReport.Read(new StringReader("""
            ip route 192.0.2.0/24 ISP !manual
            ip policy Work
                ip route 192.0.2.0/24 VPN metric 20
            ip route 198.51.100.0/24 ISP
            ipv6 route default ISP
            """), [
            ServiceProfile.FromNetworks("Left", "192.0.2.0/25\n192.0.2.0/26"),
            ServiceProfile.FromNetworks("Right", "192.0.2.128/25"),
            ServiceProfile.FromNetworks("Both", "192.0.2.0/25\n192.0.2.128/25"),
            ServiceProfile.FromNetworks("Exact", "192.0.2.0/24"),
            ServiceProfile.FromNetworks("Wider", "192.0.0.0/16")
        ]);
        Assert.Equal(1, report.Skipped);
        Assert.Equal(2, report.Rows.Count);
        var row = report.Rows[0];
        Assert.Equal(3, row.Route.Line);
        Assert.Equal("Work", row.Policy);
        Assert.Equal(20, row.Metric);
        Assert.Equal(new[] { "Left", "Right", "Both", "Exact", "Wider" }, row.Matches.Select(m => m.Name));
        Assert.All(row.Matches.Take(2), match =>
        {
            Assert.Equal(CoverageKind.PartialCoverage, match.Kind);
            Assert.Equal(128UL, match.Covered);
            Assert.Equal(256UL, match.Total);
        });
        Assert.Equal("192.0.2.128/25", row.Matches[1].Networks.Single().ToString());
        Assert.Equal(CoverageKind.CombinedPrefixes, row.Matches[2].Kind);
        Assert.Equal(CoverageKind.ExactPrefix, row.Matches[3].Kind);
        Assert.Equal(CoverageKind.WiderPrefix, row.Matches[4].Kind);
        Assert.All(row.Matches.Skip(2), match => Assert.Equal(256UL, match.Covered));
        Assert.Empty(report.Rows[1].Matches);
    }

    [Fact]
    public void Default_and_last_host_use_the_full_ipv4_address_space()
    {
        var report = CommentReport.Read(new StringReader("""
            ip route default ISP
            ip route 255.255.255.254/32 ISP
            ip route 255.255.255.255/32 ISP
            """), [ServiceProfile.FromNetworks("Last", "255.255.255.255/32")]);
        var match = Assert.Single(report.Rows[0].Matches);
        Assert.Equal(4294967296UL, match.Total);
        Assert.Equal(1UL, match.Covered);
        Assert.Empty(report.Rows[1].Matches);
        Assert.Equal(CoverageKind.ExactPrefix, Assert.Single(report.Rows[2].Matches).Kind);
    }

    [AvaloniaFact]
    public async Task Preview_requires_a_complete_catalog_and_can_retry_without_changing_routes()
    {
        var requests = new List<string>();
        var fail = true;
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            downloadService: (name, _) =>
            {
                requests.Add(name);
                if (fail && name == "Telegram") return Task.FromException<ServiceProfile>(new HttpRequestException());
                return Task.FromResult(ServiceProfile.Parse(name, "route add 192.0.2.0 mask 255.255.255.128 0.0.0.0"));
            });
        window.Show();
        try
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes("ip route 192.0.2.0/24 ISP\nip route default ISP !keep"));
            await window.ReadConfigurationAsync("routes.txt", input);
            window.FindControl<TabControl>("RouteTabs")!.SelectedIndex = 2;
            var button = window.FindControl<Button>("SuggestComments")!;
            var rows = window.FindControl<ItemsControl>("AnalysisRows")!;
            void Click() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(requests);
            Click();
            Assert.Contains("GitHub", window.FindControl<TextBlock>("CatalogStatus")!.Text);
            Assert.Equal(0, rows.ItemCount);
            fail = false;
            requests.Clear();
            Click();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!button.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Equal(ServiceProfile.Catalog, requests);
            Assert.Equal(1, rows.ItemCount);
            var preview = Assert.IsType<MainWindow.AnalysisRow>(rows.Items[0]);
            foreach (var name in ServiceProfile.Catalog) Assert.Contains(name, preview.Explanation);
            Assert.Contains("50%", preview.Evidence);
            Assert.Contains("128/256", preview.Evidence);
            Click();
            Assert.Equal(0, rows.ItemCount);
            Assert.Equal(2, window.FindControl<ItemsControl>("Routes")!.ItemCount);
        }
        finally { window.Close(); }
    }
}
