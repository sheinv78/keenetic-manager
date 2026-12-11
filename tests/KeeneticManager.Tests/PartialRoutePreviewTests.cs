using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeeneticManager.Core.Router;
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

    [Fact]
    public void Split_reserves_source_range_until_undone_and_releases_unowned_addresses()
    {
        var config = "interface VPN\nexit\nip route 192.0.2.0/24 VPN auto !KM:Work\nip route 192.0.2.16/28 VPN";
        var draft = new RouteDraft(new Uri("http://192.0.2.1"), config);
        var source = draft.Report.Routes[0];
        var nested = draft.Report.Routes[1];
        AssignedProfile[] selected = [Updated("192.0.2.0/25")];
        Assert.True(draft.StageAddition("203.0.113.1", "VPN"));
        Assert.True(draft.Stage([nested], null));
        Assert.Equal(0, draft.StagePartialRoute(source.Line, selected).Added);
        draft.Undo(nested.Line);
        Assert.Equal(1, draft.StagePartialRoute(source.Line, selected).Added);
        Assert.Equal(2, draft.PlanCount);
        var split = Assert.Single(draft.Changes, c => c.Route == source);
        Assert.Equal("ip route 192.0.2.0/25 VPN auto !KM:Work", Assert.Single(split.SplitAdditions).AddCommand);
        Assert.Equal(selected[0].Profile.Fingerprint, split.Sources!["Work"]);
        Assert.False(draft.Stage([source], null));
        Assert.False(draft.Stage([nested], null));
        Assert.False(draft.StageAddition("192.0.2.200", "VPN"));
        Assert.Equal(0, draft.StagePartialRoute(source.Line, selected).Added);
        Assert.NotNull(draft.StageServiceRemoval("Work", "VPN").Conflict);
        Assert.NotNull(draft.StageService(selected[0].Profile, "VPN").Conflict);
        Assert.Equal(1, draft.CountServiceRoutes("Work", "VPN", includeDraft: true));
        draft.Undo(source.Line);
        Assert.Equal("203.0.113.1/32", Assert.Single(draft.Changes).Route.Network);
        Assert.True(draft.StageAddition("192.0.2.200", "VPN"));
    }

    [AvaloniaFact]
    public async Task File_split_is_one_undoable_preview_and_clears_on_new_snapshot()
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
            var stage = window.FindControl<Button>("StageSplit")!;
            Assert.True(stage.IsEnabled);
            Click("StageSplit");
            var plan = window.FindControl<ListBox>("PlanList")!;
            var row = Assert.IsType<PlanRow>(Assert.Single(plan.Items));
            Assert.Contains("ip route 192.0.2.0/25 VPN auto !KM:Calls+Google", row.Commands);
            Assert.Contains("ip route 192.0.2.128/25 VPN auto !KM:Calls", row.Commands);
            Assert.EndsWith("no ip route 192.0.2.0/24 VPN", row.Commands);
            Assert.False(window.FindControl<Button>("ApplyPlanButton")!.IsEnabled);
            window.UpdateLayout();
            plan.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.DataContext, row))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(plan.Items);
            using var next = new MemoryStream("ip route default ISP"u8.ToArray());
            await window.ReadConfigurationAsync("next.txt", next);
            Assert.False(results.IsVisible);
            Assert.Empty(results.Items);
        }
        finally { window.Close(); }
    }
}
