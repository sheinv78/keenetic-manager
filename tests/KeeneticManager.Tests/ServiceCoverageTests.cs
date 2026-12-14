using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ServiceCoverageTests
{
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

    [AvaloniaFact]
    public async Task Tiles_filter_by_snapshot_coverage_before_exit_selection_and_refresh_with_the_file()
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
                """);
            var captions = tiles.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.Contains("● Частично · Wireguard1", captions);
            Assert.Contains("● Полностью · выходов 2", captions);
            Assert.Contains("● Нет маршрутов", captions);
            Assert.Contains("● Нет данных", captions);
            Assert.Contains("128 из 256", details.Text);
            Assert.Contains("Привязка к сервису на Wireguard1", details.Text);
            filter.SelectedIndex = 1;
            Assert.Equal(["Telegram", "Work"], tiles.Items.Cast<string>());
            Assert.Contains("ISP, VPN", details.Text);
            Assert.Contains("без привязки", details.Text);
            filter.SelectedIndex = 2;
            Assert.Equal("Google", Assert.Single(tiles.Items.Cast<string>()));
            filter.SelectedIndex = 3;
            Assert.Equal("YouTube", Assert.Single(tiles.Items.Cast<string>()));
            filter.SelectedIndex = 4;
            Assert.Equal("Broken", Assert.Single(tiles.Items.Cast<string>()));
            await Load("ip route default ISP");
            Assert.Equal(0, filter.SelectedIndex);
            filter.SelectedIndex = 3;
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
