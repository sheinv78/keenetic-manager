using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class SplitOwnershipComparisonTests
{
    private static string Route(params (string Owner, string Network)[] ranges)
    {
        var network = IPNetwork.Parse("192.0.2.0/24");
        var label = ServiceOwnership.Format(network,
            ranges.Select(range => new ServiceRange(range.Owner, IPNetwork.Parse(range.Network))).ToArray());
        Assert.StartsWith("KM2:", label);
        return $"ip route {network} VPN auto !{label}";
    }

    private static string Both => Route(("Google", "192.0.2.0/25"), ("Calls", "192.0.2.128/25"));

    [Fact]
    public void Dropped_networks_belong_only_to_their_original_owner_and_keep_the_physical_source()
    {
        var report = RouteReport.Read(new StringReader(Both));
        var desired = new AssignedProfile(ServiceProfile.Parse("Google", "route add 192.0.2.0 mask 255.255.255.192 0.0.0.0"), "VPN");
        var dropped = Assert.Single(ProfileRouteComparison.FindDroppedRanges(report, [desired]));
        Assert.Equal("192.0.2.64/26", dropped.Network);
        Assert.Equal(["Google"], dropped.DroppedOwners);
        Assert.Empty(dropped.RetainedOwners);
        Assert.Same(report.Routes[0], Assert.Single(dropped.Sources));
    }

    [Fact]
    public void Exclusion_preserves_the_other_half_and_the_remaining_owners_of_a_shared_subnet()
    {
        var route = Route(("Google", "192.0.2.0/25"), ("Calls", "192.0.2.128/25"), ("Calls", "192.0.2.64/26"));
        var report = RouteReport.Read(new StringReader(route));
        var desired = new AssignedProfile(ServiceProfile.Parse("Google", "route add 203.0.113.0 mask 255.255.255.0 0.0.0.0"), "VPN");
        var dropped = ProfileRouteComparison.FindDroppedRanges(report, [desired]);
        Assert.Equal(["192.0.2.0/26", "192.0.2.64/26"], dropped.Select(item => item.Network));
        Assert.Empty(dropped[0].RetainedOwners);
        Assert.Equal(["Calls"], dropped[1].RetainedOwners);
        Assert.Single(dropped[1].Sources);
        var after = Core.ServiceCoverage.Calculate(report, "Google");
        Assert.Equal(["192.0.2.64/26", "192.0.2.128/25"], after.Select(rule => rule.Network));
        Assert.All(after, rule => Assert.Equal("Calls", Assert.Single(rule.Sources).Owners));
        Assert.Equal("192.0.2.0/25", Assert.Single(Core.ServiceCoverage.Calculate(report, "Calls")).Network);
    }

    [Theory]
    [InlineData("192.0.2.128/25")]
    [InlineData("192.0.2.128/26")]
    public void Restoring_subranges_cannot_override_an_existing_manual_route(string network)
    {
        var route = Route(("Google", "192.0.2.0/24"), ("Calls", "192.0.2.128/26"));
        var report = RouteReport.Read(new StringReader($"{route}\nip route {network} ISP !Manual"));
        var after = Assert.Single(Core.ServiceCoverage.Calculate(report, "Google"));
        Assert.Equal(network, after.Network);
        Assert.Equal("ISP !Manual", after.Parameters);
    }

    [Fact]
    public void Competing_or_unverified_routes_remain_intact()
    {
        var report = RouteReport.Read(new StringReader($"{Both}\nip route 192.0.2.0/24 ISP\nip route 203.0.113.0/24 ISP !KM2:invalid"));
        Assert.Equal(report.Routes.Select(route => route.Parameters),
            Core.ServiceCoverage.Calculate(report, "Google").Select(row => row.Parameters));
    }

    [AvaloniaFact]
    public async Task Comparison_shows_split_ownership_without_enabling_whole_route_removal()
    {
        var path = Path.Combine(Path.GetTempPath(), $"comparison-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(path, downloadCatalog: _ =>
            Task.FromResult(TestCatalog.Create("route add 203.0.113.0 mask 255.255.255.0 0.0.0.0")));
        window.Show();
        try
        {
            using var file = new MemoryStream(Encoding.UTF8.GetBytes(Both));
            await window.ReadConfigurationAsync("snapshot.txt", file);
            T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Click("ServicesPageButton");
            await window.CheckUpdatesAsync(catalogOnly: true);
            Click("UpdatesPageButton");
            Find<ComboBox>("ComparisonService").SelectedItem = "Google";
            Assert.True(Find<Button>("CompareCoverage").IsVisible);
            await window.CompareCoverageAsync();
            var after = Assert.IsType<CoverageRule>(Assert.Single(Find<ListBox>("CoverageAfter").Items));
            Assert.Equal("192.0.2.128/25", after.Network);
            Find<ComboBox>("ServiceExit").SelectedItem = "VPN";
            Click("AddComparisonProfile");
            await window.CompareProfilesAsync();
            var dropped = Assert.IsType<DroppedBindingRow>(Assert.Single(Find<ListBox>("DroppedRangesList").Items));
            Assert.Contains("192.0.2.0/25", dropped.Description);
            Assert.Equal("Google", dropped.Owner);
            Assert.False(dropped.CanSelect);
            Assert.False(Find<Button>("StageDroppedBindings").IsEnabled);
            Assert.Empty(Find<ListBox>("PlanList").Items);
        }
        finally
        {
            window.Close();
            File.Delete(path + ".catalog.zip");
            File.Delete(path + ".updates.json");
        }
    }
}
