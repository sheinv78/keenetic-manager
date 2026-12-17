using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(KeeneticManager.Tests.TestApp))]

namespace KeeneticManager.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>();
        return DocumentationTests.CaptureEnabled
            ? builder.UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            : builder.UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}

internal static class RouteWindowAssertions
{
    internal static void OpenRouteDiagnostics(this MainWindow window)
    {
        window.FindControl<TabControl>("RouteTabs")!.SelectedIndex = 2;
        window.FindControl<Button>("ToggleDiagnostics")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    // Group headings and a shared route's extra appearances are not configuration lines.
    internal static int ConfiguredRouteCount(this MainWindow window) =>
        window.FindControl<ItemsControl>("Routes")!.Items.OfType<StaticRoute>().DistinctBy(row => row.Line).Count();
}

public class RouteTests
{
    private const string Config = """
        ip route 192.0.2.0 255.255.255.0 Wireguard0 auto
        ip route 192.0.2.0/24 Wireguard0 auto
        ip route 192.0.2.0/24 Wireguard1 auto
        ip route 192.0.2.0/24 Wireguard0
        ip policy Test
            ip route 192.0.2.0/24 Wireguard0 auto
        ipv6 route 2001:db8::/32 Wireguard0
        """;

    [Fact]
    public void Repeated_route_preserves_line_numbers_and_scope()
    {
        var report = RouteReport.Read(new StringReader(Config));
        Assert.Equal(4, report.Routes.Count);
        Assert.Equal(2, report.Skipped);
        var repeated = Assert.Single(report.Routes, r => r.FirstOccurrence.HasValue);
        Assert.Equal(1, repeated.FirstOccurrence);
        Assert.Equal(2, repeated.Line);
    }

    [Theory]
    [InlineData("default ISP", "0.0.0.0/0", "ISP")]
    [InlineData("192.0.2.1 198.51.100.1", "192.0.2.1/32", "198.51.100.1")]
    [InlineData("192.0.2.0/24 198.51.100.1 ISP", "192.0.2.0/24", "198.51.100.1 ISP")]
    public void Recognized_destinations_keep_exit_parameters(string command, string network, string parameters)
    {
        var row = Assert.Single(RouteReport.Read(new StringReader("ip route " + command)).Routes);
        Assert.Equal(network, row.Network);
        Assert.Equal(parameters, row.Parameters);
    }

    [Fact]
    public void Readable_text_cannot_change_service_ownership_or_construct_a_command()
    {
        const string config = """
            interface ISP
            interface VPN
            ip route 192.0.2.0/24 ISP !\x4b\x4d:Demo
            ip route 198.51.100.0/24 ISP !\x0aother
            """;
        var draft = new RouteDraft(new Uri("http://192.0.2.1"), config);
        var route = draft.Report.Routes[0];
        Assert.Equal("KM:Demo", route.Fields.DisplayComment);
        Assert.Empty(ServiceOwnership.Read(route));
        Assert.False(draft.Stage([route], "VPN"));
        Assert.Equal(@"\x0aother", draft.Report.Routes[1].Fields.DisplayComment);
        Assert.Equal(0, draft.PlanCount);
        Assert.Equal(config, draft.Baseline);
    }

    [Fact]
    public void Invalid_destinations_are_reported()
    {
        var report = RouteReport.Read(new StringReader("ip route broken ISP\nip route 192.0.2.0/33 ISP"));
        Assert.Empty(report.Routes);
        Assert.Equal(2, report.Skipped);
    }

    [Fact]
    public void Large_table_keeps_independent_routes()
    {
        var config = new StringBuilder();
        for (int i = 0; i < 25000; i++)
            config.AppendLine($"ip route 10.{i / 256}.{i % 256}.0/24 Wireguard0");
        config.AppendLine("ip route 10.0.0.0/24 Wireguard0");
        var report = RouteReport.Read(new StringReader(config.ToString()));
        Assert.Equal(25001, report.Routes.Count);
        Assert.Equal(1, Assert.Single(report.Routes, r => r.FirstOccurrence.HasValue).FirstOccurrence);
    }

    [AvaloniaFact]
    public async Task Escaped_route_text_is_readable_and_searchable_without_rewriting_the_snapshot()
    {
        const string home = @"\xd0\x94\xd0\xbe\xd0\xbc";
        const string office = @"\xD0\x9E\xD1\x84\xD0\xB8\xD1\x81";
        var config = $"ip route 192.0.2.0/24 {home} auto !{office}\nip route default ISP !обычный\n" +
            $"ip policy {office}\n    ip route 192.0.2.0/24 {home} auto !{office}";
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes("\uFEFF" + config));
            await window.ReadConfigurationAsync("маршруты.txt", input);
            var rows = window.FindControl<ItemsControl>("Routes")!;
            var search = window.FindControl<TextBox>("Search")!;
            var groups = window.FindControl<ComboBox>("RouteGroup")!;
            foreach (var query in new[] { "офис", "Дом", office })
            {
                search.Text = query;
                Dispatcher.UIThread.RunJobs();
                var row = Assert.Single(rows.Items.OfType<StaticRoute>());
                Assert.Equal("Дом", row.Fields.DisplayExit);
                Assert.Equal("Офис", row.Fields.DisplayComment);
                Assert.Equal($"{home} auto !{office}", row.Parameters);
            }
            groups.SelectedIndex = 2;
            Assert.Equal("Офис · 1", Assert.Single(rows.Items.OfType<RouteGroupHeading>()).Title);
            groups.SelectedIndex = 1;
            Assert.Equal("Дом · 1", Assert.Single(rows.Items.OfType<RouteGroupHeading>()).Title);
            window.OpenRouteDiagnostics();
            var policy = window.FindControl<ItemsControl>("AnalysisRows")!.Items.OfType<MainWindow.AnalysisRow>().Last();
            Assert.Equal("Офис", policy.DisplayTable);
            Assert.Contains("Дом auto !Офис", policy.DisplaySource);
            Assert.Contains(office, policy.Source);
            window.FindControl<Button>("ConfigurationPageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(config, window.FindControl<AvaloniaEdit.TextEditor>("ConfigurationText")!.Text!.ReplaceLineEndings("\n"));
            using var replacement = new MemoryStream(Encoding.UTF8.GetBytes("ip route default ISP"));
            await window.ReadConfigurationAsync("other.txt", replacement);
            Assert.True(window.FindControl<Grid>("ConfigurationPage")!.IsVisible);
            Assert.Equal("ip route default ISP", window.FindControl<AvaloniaEdit.TextEditor>("ConfigurationText")!.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Corrupt_utf8_after_a_bom_does_not_replace_the_open_snapshot()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            using var input = new MemoryStream("ip route default ISP !Дом"u8.ToArray());
            await window.ReadConfigurationAsync("first.txt", input);
            using var broken = new MemoryStream([.. "\uFEFFip route default ISP !"u8, 0xd0]);
            await Assert.ThrowsAsync<DecoderFallbackException>(() => window.ReadConfigurationAsync("broken.txt", broken));
            var rows = window.FindControl<ItemsControl>("Routes")!;
            Assert.Equal("Дом", Assert.Single(rows.Items.OfType<StaticRoute>()).Fields.Comment);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task File_view_sorts_networks_numerically_and_groups_by_the_actual_comment()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
                "ip route 100.0.0.0/8 ISP\nip route 4.160.0.0/20 Wireguard2 auto !Microsoft+LinkedIn"));
            await window.ReadConfigurationAsync("example.txt", stream);
            Assert.False(window.FindControl<WrapPanel>("EditActions")!.IsVisible);
            window.FindControl<ComboBox>("RouteGroup")!.SelectedIndex = 0;
            window.FindControl<ComboBox>("RouteOrder")!.SelectedIndex = 1;
            var list = window.FindControl<ItemsControl>("Routes")!;
            var first = Assert.IsType<StaticRoute>(list.Items[0]);
            Assert.Equal(2, first.Line);
            Assert.Equal(new RouteFields("Wireguard2", "auto", "Microsoft+LinkedIn"), first.Fields);
            window.FindControl<ComboBox>("RouteGroup")!.SelectedIndex = 2;
            Assert.Contains(list.Items.OfType<RouteGroupHeading>(), heading => heading.Title == "Microsoft+LinkedIn · 1");
            Assert.Equal(2, list.Items.OfType<StaticRoute>().Count());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Window_filters_loaded_routes_without_modifying_input()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Config), false);
            await window.ReadConfigurationAsync("startup-config", stream);
            Assert.Equal(4, window.ConfiguredRouteCount());
            window.FindControl<CheckBox>("Duplicates")!.IsChecked = true;
            Assert.Equal(1, window.ConfiguredRouteCount());
            window.FindControl<TextBox>("Search")!.Text = "Wireguard1";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, window.ConfiguredRouteCount());
            window.FindControl<CheckBox>("Duplicates")!.IsChecked = false;
            Assert.Equal(1, window.ConfiguredRouteCount());
            Assert.Contains("startup-config", window.FindControl<TextBlock>("Status")!.Text);
        }
        finally
        {
            window.Close();
        }
    }
    [AvaloniaFact]
    public async Task RockBlack_check_shows_all_matches_and_preserves_labels_and_last_successful_results()
    {
        bool fail = false;
        int reads = 0;
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            downloadCatalog: _ => Task.FromResult(TestCatalog.Create(name =>
            {
                reads++;
                if (fail && name == "Telegram") throw new HttpRequestException();
                var list = name switch
                {
                    "Google" => "route add 192.0.2.0 mask 255.255.255.128 0.0.0.0\n" +
                        "route add 192.0.2.128 mask 255.255.255.128 0.0.0.0",
                    "Telegram" => "route add 192.0.2.0 mask 255.255.255.192 0.0.0.0",
                    _ => "route add 203.0.113.0 mask 255.255.255.0 0.0.0.0"
                };
                return list;
            })));
        window.Show();
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
                "ip route 192.0.2.0/24 ISP\nip route 192.0.2.0/24 ISP !Manual\nip route 198.51.100.0/24 ISP"));
            await window.ReadConfigurationAsync("example.txt", stream);
            await window.AnalyzeRoutesAsync();
            Assert.Equal(0, reads);
            await window.MatchRoutesAsync();
            Assert.Equal(3, reads);
            var items = window.FindControl<ItemsControl>("DetailedAnalysisRows")!;
            string Matches(int index) => Assert.IsType<RouteAnalysisRow>(items.Items[index]).Matches;
            string matched = Matches(0);
            Assert.Contains("Google", matched);
            Assert.Contains("Telegram", matched);
            Assert.Contains("64", matched);
            Assert.Contains("256", matched);
            Assert.DoesNotContain("YouTube", matched);
            Assert.Equal("", Matches(1));
            Assert.NotEmpty(Matches(2));

            fail = true;
            var status = window.FindControl<TextBlock>("DetailedAnalysisStatus")!;
            var previousStatus = status.Text;
            await window.CheckUpdatesAsync(catalogOnly: true);
            Assert.True(window.FindControl<Grid>("CatalogNotice")!.IsVisible);
            await window.MatchRoutesAsync();
            Assert.Equal(previousStatus, status.Text);
            Assert.Equal(matched, Matches(0));
            Assert.True(window.FindControl<Button>("MatchRoutes")!.IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task File_analysis_shows_routes_and_discards_results_when_snapshot_changes()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            using var first = new MemoryStream(Encoding.UTF8.GetBytes(
                "ip route 192.0.2.0/24 ISP metric 10\nip route 192.0.2.0/24 ISP metric 10\nip policy Guest\n    ip route 192.0.2.0/24 VPN metric 20"));
            await window.ReadConfigurationAsync("first.txt", first);
            Assert.True(window.FindControl<Button>("AnalyzeRoutesButton")!.IsEnabled);
            await window.AnalyzeRoutesAsync();
            var rows = window.FindControl<ItemsControl>("DetailedAnalysisRows")!;
            Assert.Equal(3, rows.ItemCount);
            var duplicate = Assert.IsType<RouteAnalysisRow>(rows.Items[1]);
            Assert.Equal("1", duplicate.RelatedLine);
            Assert.Equal("192.0.2.0/24", duplicate.Network);
            var policy = Assert.IsType<RouteAnalysisRow>(rows.Items[2]);
            Assert.Equal("Guest", policy.Policy);
            Assert.Equal("20", policy.Metric);
            using var second = new MemoryStream(Encoding.UTF8.GetBytes("ip route 198.51.100.0/24 ISP"));
            await window.ReadConfigurationAsync("second.txt", second);
            Assert.Equal(0, rows.ItemCount);
            Assert.False(window.FindControl<TabItem>("DetailedAnalysisTab")!.IsEnabled);
            await window.AnalyzeRoutesAsync();
            Assert.Equal("198.51.100.0/24", Assert.IsType<RouteAnalysisRow>(Assert.Single(rows.Items)).Network);
        }
        finally { window.Close(); }
    }

}
