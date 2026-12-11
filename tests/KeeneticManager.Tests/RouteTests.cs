using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using KeeneticManager.Core;
using KeeneticManager.Desktop;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(KeeneticManager.Tests.TestApp))]

namespace KeeneticManager.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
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
            var list = window.FindControl<ItemsControl>("Routes")!;
            Assert.Equal(4, list.ItemCount);
            window.FindControl<CheckBox>("Duplicates")!.IsChecked = true;
            Assert.Equal(1, list.ItemCount);
            window.FindControl<TextBox>("Search")!.Text = "Wireguard1";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, list.ItemCount);
            window.FindControl<CheckBox>("Duplicates")!.IsChecked = false;
            Assert.Equal(1, list.ItemCount);
            Assert.Contains("startup-config", window.FindControl<TextBlock>("Status")!.Text);
        }
        finally
        {
            window.Close();
        }
    }
}
