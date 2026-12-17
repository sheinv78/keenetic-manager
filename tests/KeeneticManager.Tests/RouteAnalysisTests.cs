using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class RouteAnalysisTests
{
    [Fact]
    public void Offline_analysis_distinguishes_duplicates_backup_candidates_and_policy()
    {
        const string config = """
            ip route 192.0.2.0 255.255.255.0 Wireguard0 metric 10 !primary
            ip route 192.0.2.0/24 Wireguard0 metric 10 !primary
            ip route 192.0.2.0/24 Wireguard1 metric 20 !backup
            ip policy Guest
              ip route 192.0.2.0/24 Wireguard0 metric 10 !primary
            """;
        var result = RouteAnalysis.Read(new StringReader(config));
        Assert.Equal(0, result.Skipped);
        Assert.Equal(4, result.Entries.Count);
        Assert.Equal(RouteFindingKind.None, result.Entries[0].Kind);
        Assert.Equal(RouteFindingKind.ExactDuplicate, result.Entries[1].Kind);
        Assert.Equal(RouteFindingKind.PossibleBackup, result.Entries[2].Kind);
        Assert.Equal(RouteFindingKind.DifferentPolicy, result.Entries[3].Kind);
        Assert.All(result.Entries.Skip(1), row => Assert.Equal(1, row.RelatedLine));
        Assert.Equal("Guest", result.Entries[3].Policy);
        Assert.Equal("Wireguard1", result.Entries[2].Exit);
        Assert.Equal(20, result.Entries[2].Metric);
        Assert.Equal("  ip route 192.0.2.0/24 Wireguard0 metric 10 !primary", result.Entries[3].Command);
    }

    [Fact]
    public void Unknown_contexts_and_unrecognized_routes_are_skipped()
    {
        const string config = """
            interface Foo
              ip route 192.0.2.0/24 ISP
            ip policy Guest
              nested something
                ip route 192.0.2.0/24 ISP
              ip route broken ISP
            ipv6 route 2001:db8::/32 ISP
            ip route 192.0.2.0/24 ISP
            """;
        var result = RouteAnalysis.Read(new StringReader(config));
        Assert.Equal(4, result.Skipped);
        Assert.Equal(8, Assert.Single(result.Entries).Line);
    }

    [Fact]
    public void Ambiguous_metric_and_changed_comment_are_not_treated_as_exact_duplicates_or_backups()
    {
        const string config = """
            ip route 192.0.2.0/24 ISP metric 10 !one
            ip route 192.0.2.0/24 ISP metric 10 !two
            ip route 192.0.2.0/24 VPN metric 20 metric 30
            """;
        var rows = RouteAnalysis.Read(new StringReader(config)).Entries;
        Assert.Equal(RouteFindingKind.Conflict, rows[1].Kind);
        Assert.Equal(RouteFindingKind.Conflict, rows[2].Kind);
        Assert.Null(rows[2].Metric);
    }

    [Fact]
    public void Policy_terminator_prevents_attributing_following_nested_routes_to_the_policy()
    {
        const string config = """
            ip policy Guest
              ip route 192.0.2.0/24 ISP
            !
              ip route 192.0.2.0/24 VPN
            """;
        var result = RouteAnalysis.Read(new StringReader(config));
        Assert.Equal("Guest", Assert.Single(result.Entries).Policy);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public void Unknown_options_prevent_classification_as_possible_backup()
    {
        const string config = """
            ip route 192.0.2.0/24 ISP metric 10 unsupported
            ip route 192.0.2.0/24 VPN metric 20
            """;
        var rows = RouteAnalysis.Read(new StringReader(config)).Entries;
        Assert.Equal(RouteFindingKind.Conflict, rows[1].Kind);
    }

    private const string Config = """
        ip route 192.0.2.0/24 Backup 20 auto
        ip route 192.0.2.0 255.255.255.0 ISP metric 10 !primary
        ip route 192.0.2.0/24 ISP metric 10 !primary
        ip route 192.0.2.0/24 ISP metric 10 !manual
        ip policy Work
            ip route 192.0.2.0/24 ISP metric 10 !primary
            ip route 192.0.2.0/24 ISP metric 10 !primary
        interface Other
            ip route 192.0.2.0/24 ISP metric 10 !primary
        ip route 198.51.100.0/24 ISP
        """;

    [Fact]
    public void Compares_metrics_and_duplicates_only_within_one_table()
    {
        var result = RouteAnalysis.Read(new StringReader(Config));
        Assert.Equal(1, result.Skipped);
        Assert.Equal(6, result.Findings.Count);
        var rows = result.Findings.ToDictionary(f => f.Route.Line);
        Assert.Equal(RouteReason.PossibleBackup, rows[1].Reason);
        Assert.Equal(20, rows[1].Metric);
        Assert.Equal(2, rows[1].ReferenceLine);
        Assert.Equal(RouteReason.Original, rows[2].Reason);
        Assert.Equal("ip route 192.0.2.0 255.255.255.0 ISP metric 10 !primary", rows[2].Source);
        Assert.Equal(RouteReason.ExactDuplicate, rows[3].Reason);
        Assert.Equal(2, rows[3].ReferenceLine);
        Assert.Equal(RouteReason.DifferentComment, rows[4].Reason);
        Assert.Equal("Work", rows[6].Policy);
        Assert.Equal(RouteReason.DifferentPolicy, rows[6].Reason);
        Assert.Equal(RouteReason.ExactDuplicate, rows[7].Reason);
        Assert.Equal(6, rows[7].ReferenceLine);
    }

    [Fact]
    public void Unknown_and_equal_metrics_do_not_imply_failover()
    {
        var result = RouteAnalysis.Read(new StringReader("""
            ip route default ISP metric 5
            ip route default Other metric 5
            ip route default VPN auto
            ip route default 192.0.2.1 ISP unknown 20
            ipv6 route default ISP
            """));
        Assert.Equal(1, result.Skipped);
        Assert.Equal(4, result.Findings.Count);
        Assert.All(result.Findings.Skip(1), row => Assert.Equal(RouteReason.CompareOptions, row.Reason));
    }

    [AvaloniaFact]
    public async Task Back_from_plan_and_analysis_keeps_the_preview_and_returns_through_diagnostics()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "router.txt");
        File.WriteAllText(path + ".language", "ru");
        var window = new MainWindow(path);
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Esc() => window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        window.Show();
        try
        {
            const string command = "ip route 192.0.2.0/24 ISP";
            using var file = new MemoryStream(Encoding.UTF8.GetBytes(command + "\n" + command));
            await window.ReadConfigurationAsync("example.txt", file);
            var back = Find<Button>("NavigateBack");
            var tabs = Find<TabControl>("RouteTabs");
            Assert.False(back.IsVisible);
            window.OpenRouteDiagnostics();
            Assert.Contains("оптимизации", back.Content?.ToString());
            await window.AnalyzeRoutesAsync();
            window.UpdateLayout();
            Assert.Same(Find<TabItem>("DetailedAnalysisTab"), tabs.SelectedItem);
            Assert.Contains("подробной проверке", back.Content?.ToString());
            await DocumentationTests.CaptureAfterLayoutAsync(window, "analysis-back-ru");
            var rows = Find<ItemsControl>("DetailedAnalysisRows");
            rows.GetVisualDescendants().OfType<Button>().Single(button => button.DataContext is
                RouteAnalysisRow { CanPreviewDuplicate: true } row && Equals(button.Content, row.DuplicateCaption)).Press();
            Assert.True(Find<Grid>("PlanPage").IsVisible);
            Assert.Contains("Анализ", back.Content?.ToString());
            await DocumentationTests.CaptureAfterLayoutAsync(window, "analysis-plan-ru");
            back.Press();
            Assert.True(Find<Grid>("RoutesPage").IsVisible);
            Assert.Same(Find<TabItem>("DetailedAnalysisTab"), tabs.SelectedItem);
            Assert.Single(Find<ListBox>("PlanList").Items);
            Assert.Equal(2, rows.ItemCount);
            Find<ComboBox>("Language").SelectedIndex = 1;
            Assert.Contains("detailed checks", back.Content?.ToString());
            back.Focus();
            Esc();
            Assert.Same(Find<TabItem>("AnalysisTab"), tabs.SelectedItem);
            Assert.True(Find<Grid>("RouteDiagnostics").IsEffectivelyVisible);
            Assert.Contains("optimization", back.Content?.ToString());
            await DocumentationTests.CaptureAfterLayoutAsync(window, "diagnostics-back-en");
            back.Press();
            Assert.True(Find<ScrollViewer>("OptimizationView").IsEffectivelyVisible);
            Assert.False(back.IsVisible);
            Assert.Single(Find<ListBox>("PlanList").Items);
        }
        finally { window.Close(); directory.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Leaving_diagnostics_while_analysis_runs_does_not_force_navigation()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            using var file = new MemoryStream(Encoding.UTF8.GetBytes(Config));
            await window.ReadConfigurationAsync("example.txt", file);
            window.OpenRouteDiagnostics();
            var pending = window.AnalyzeRoutesAsync();
            window.FindControl<Button>("NavigateBack")!.Press();
            await pending;
            Assert.True(window.FindControl<ScrollViewer>("OptimizationView")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Button>("NavigateBack")!.IsVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task File_analysis_is_read_only_and_reloads_with_the_snapshot()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            var tabs = window.FindControl<TabControl>("RouteTabs")!;
            var rows = window.FindControl<ItemsControl>("AnalysisRows")!;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Config), false);
            await window.ReadConfigurationAsync("example.txt", stream);
            tabs.SelectedIndex = 2;
            Assert.True(window.FindControl<ScrollViewer>("OptimizationView")!.IsVisible);
            Assert.False(window.FindControl<Button>("StageOptimization")!.IsVisible);
            Assert.Empty(rows.Items);
            window.OpenRouteDiagnostics();
            Assert.Equal(6, rows.ItemCount);
            Assert.Contains("example.txt", window.FindControl<TextBlock>("AnalysisStatus")!.Text);
            Assert.False(window.FindControl<WrapPanel>("EditActions")!.IsVisible);
            using var next = new MemoryStream(Encoding.UTF8.GetBytes("ip route default ISP"), false);
            await window.ReadConfigurationAsync("next.txt", next);
            window.OpenRouteDiagnostics();
            Assert.Equal(0, rows.ItemCount);
            Assert.Contains("next.txt", window.FindControl<TextBlock>("AnalysisStatus")!.Text);
        }
        finally { window.Close(); }
    }
}
