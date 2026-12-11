using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class PartialRoutePreviewTests
{
    private static AssignedProfile Updated(string cidr, string exit = "VPN") =>
        new(ServiceProfile.FromNetworks("Work", cidr), exit);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Partitions_source_prefix_without_losing_other_owners_or_nested_exceptions(bool shared)
    {
        var config = "ip route 192.0.2.0/24 VPN auto !KM:Work" + (shared ? "+Calls" : "") +
            "\nip route 192.0.2.80/28 ISP !Manual";
        var snapshot = RouteReport.Read(new StringReader(config));
        var preview = PartialRoutePreview.Calculate(snapshot, 1, [Updated("192.0.2.0/25")]);
        Assert.Null(preview.Issue);
        Assert.Equal(new[] { "192.0.2.0/25", "192.0.2.128/25" }, preview.Parts.Select(p => p.Network.ToString()));
        Assert.Equal(shared ? new[] { "Calls", "Work" } : ["Work"], preview.Parts[0].Owners);
        Assert.Equal(shared ? new[] { "Calls" } : [], preview.Parts[1].Owners);
        Assert.Equal(2, Assert.Single(preview.Related).Line);
        Assert.Equal("auto", preview.Source.Fields.Options);
    }

    [Theory]
    [InlineData("ip route 192.0.2.0/24 WAN metric 20", "192.0.2.0/25", SplitIssue.MultipleExits)]
    [InlineData("ip route 192.0.2.0/25 ISP !Manual", "192.0.2.0/25", SplitIssue.Priority)]
    [InlineData("ip route 192.0.2.0/25 ISP !Manual", "192.0.2.64/26", SplitIssue.Priority)]
    public void Stops_when_split_would_change_route_priority(string exception, string kept, SplitIssue reason)
    {
        var snapshot = RouteReport.Read(new StringReader("ip route 192.0.2.0/24 VPN !KM:Work\n" + exception));
        var preview = PartialRoutePreview.Calculate(snapshot, 1, [Updated(kept)]);
        Assert.Equal(reason, preview.Issue);
        Assert.Empty(preview.Parts);
        Assert.Equal(2, Assert.Single(preview.Related).Line);
    }

    [AvaloniaFact]
    public async Task Partial_binding_opens_read_only_file_preview_and_clears_on_new_snapshot()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            downloadService: (name, _) => Task.FromResult(ServiceProfile.Parse(name,
                "route add 192.0.2.0 mask 255.255.255.128 0.0.0.0")));
        void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Show();
        try
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes("ip route 192.0.2.0/24 VPN auto !KM:Google+Calls"));
            await window.ReadConfigurationAsync("example.txt", input);
            Click("ServicesPageButton");
            window.FindControl<ComboBox>("CatalogService")!.SelectedItem = "Google";
            Click("LoadService");
            window.FindControl<ComboBox>("ServiceExit")!.SelectedItem = "VPN";
            Click("AddComparisonProfile");
            await window.CompareProfilesAsync();
            var list = window.FindControl<ListBox>("DroppedRangesList")!;
            list.SelectedIndex = 0;
            Assert.True(window.FindControl<Button>("PreviewSplit")!.IsVisible);
            Assert.False(window.FindControl<Button>("StageDroppedBindings")!.IsEnabled);
            await window.PreviewSplitAsync();
            var results = window.FindControl<ListBox>("SplitResults")!;
            Assert.Contains("192.0.2.0/25 · VPN auto !KM:Calls+Google", results.Items.Cast<string>());
            Assert.Contains("192.0.2.128/25 · VPN auto !KM:Calls", results.Items.Cast<string>());
            Assert.Empty(window.FindControl<ListBox>("PlanList")!.Items);
            using var next = new MemoryStream("ip route default ISP"u8.ToArray());
            await window.ReadConfigurationAsync("next.txt", next);
            Assert.False(results.IsVisible);
            Assert.Empty(results.Items);
        }
        finally { window.Close(); }
    }
}
