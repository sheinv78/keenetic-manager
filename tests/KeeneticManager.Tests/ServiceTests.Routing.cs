using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public partial class ServiceTests
{
    private static ServiceProfile TelegramProfile(string[]? domains = null)
    {
        string[] networks = ["8.6.112.0", "8.47.69.0", "45.196.29.0", "132.243.178.0", "143.198.248.0", "193.17.93.0"];
        return ServiceProfile.Parse("Telegram", string.Join('\n',
            networks.Select(network => $"route add {network} mask 255.255.255.0 0.0.0.0")), domains);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Switching_to_a_service_without_domains_always_enables_its_address_route(bool addressesSelected)
    {
        var device = new ServiceApplyHandler(Baseline);
        var catalog = new RockBlackCatalog(new string('b', 40), DateTimeOffset.UnixEpoch,
            [TelegramProfile(["media.example.org"]), ServiceProfile.Parse("RB.Nvidia", List)]);
        var folder = Directory.CreateTempSubdirectory();
        var window = new MainWindow(Path.Combine(folder.FullName, "service.txt"),
            address => new RouterClient(address, device), downloadCatalog: _ => Task.FromResult(catalog));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task WaitFor(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, limit.Token);
        }
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            await WaitFor(() => Find<Grid>("RoutesPage").IsVisible);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            var tiles = Find<ListBox>("CatalogService");
            await WaitFor(() => tiles.ItemCount == 2 && Find<ComboBox>("CoverageFilter").IsEnabled);
            tiles.SelectedItem = "Telegram";
            var addresses = Find<CheckBox>("ServiceByAddress");
            var dns = Find<CheckBox>("ServiceByDns");
            Assert.True(dns.IsVisible);
            dns.IsChecked = true;
            addresses.IsChecked = addressesSelected;
            Assert.True(Find<TextBox>("ServiceDomainInput").IsVisible);
            tiles.SelectedItem = "RB.Nvidia";
            Assert.False(dns.IsVisible);
            Assert.False(dns.IsChecked);
            Assert.True(addresses.IsChecked);
            Assert.False(Find<TextBox>("ServiceDomainInput").IsVisible);
            Assert.False(Find<TextBlock>("ServiceDomainScope").IsVisible);
            Assert.True(Find<Button>("RouteViaTunnel").IsEnabled);
            Assert.True(Find<Button>("RouteDirect").IsEnabled);
            Click("RouteViaTunnel");
            var plans = Find<ListBox>("PlanList");
            await WaitFor(() => plans.ItemCount == 1);
            var row = Assert.Single(plans.Items.Cast<PlanRow>());
            Assert.Contains("ip route ", row.Commands);
            Assert.DoesNotContain("object-group", row.Commands);
            Assert.True(Find<CheckBox>("RouteBatch").IsChecked);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            await WaitFor(() => plans.ItemCount == 0);
            Assert.Equal(1, device.Batches);
            Assert.DoesNotContain("object-group", device.Saved);
            Assert.Contains("Wireguard0 !KM:RB.Nvidia", device.Saved);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    // Отсутствие списка и сохранённый список без маршрута — разные исходные состояния.
    public static IEnumerable<object?[]> RoutingCases()
    {
        string?[] exits = [null, "ISP", "Wireguard0", "Wireguard1"];
        foreach (var ip in exits)
        foreach (var dns in exits.Append(""))
        foreach (var target in exits)
        foreach (var (byIp, byDns) in new[] { (true, false), (false, true), (true, true) })
            yield return [ip, dns, target, byIp, byDns, false];
    }

    [AvaloniaTheory]
    [MemberData(nameof(RoutingCases))]
    [InlineData(null, "Wireguard1", "Wireguard1", true, false, true)]
    [InlineData(null, "Wireguard1", "Wireguard1", true, true, true)]
    public async Task Service_card_only_changes_selected_routes(string? ip, string? dns, string? target,
        bool byIp, bool byDns, bool batch)
    {
        string[] domains = Enumerable.Range(1, 22).Select(i => $"server{i}.example.org").ToArray();
        // В том числе проверяем подбор списка по имени при отсутствии доменов в каталоге.
        var service = TelegramProfile(batch || dns == null && target == null ? domains : null);
        const string port = "interface GigabitEthernet1\n    rename WAN\n!\ninterface GigabitEthernet1/0\n    role inet for WAN\n!\n";
        var config = port + Baseline + "\ninterface Wireguard1\nobject-group fqdn news include news.example";
        if (dns != null)
            config += "\nobject-group fqdn chat\n    description telegram\n" +
                string.Join('\n', domains.Select(d => "    include " + d)) + "\n!";
        config += "\ndns-proxy\n    route object-group news ISP auto";
        if (!string.IsNullOrEmpty(dns)) config += $"\n    route object-group chat {dns} auto reject";
        config += "\n!";
        if (ip != null)
            foreach (var network in service.Networks) config += $"\nip route {network} {ip} !KM:Telegram";
        var device = new ServiceApplyHandler(config, config.Replace("for WAN", "for GigabitEthernet1"))
            { ExpectedBatchSize = service.Networks.Count };
        var catalog = new RockBlackCatalog(new string('b', 40), DateTimeOffset.UnixEpoch, [service]);
        var folder = Directory.CreateTempSubdirectory();
        var window = new MainWindow(Path.Combine(folder.FullName, "service.txt"),
            address => new RouterClient(address, device), downloadCatalog: _ => Task.FromResult(catalog));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task WaitFor(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, limit.Token);
        }
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            await WaitFor(() => Find<Grid>("RoutesPage").IsVisible);
            Assert.False(Find<TextBlock>("SnapshotNotice").IsVisible);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            var tiles = Find<ListBox>("CatalogService");
            var plans = Find<ListBox>("PlanList");
            await WaitFor(() => tiles.Items.Contains("Telegram") && Find<ComboBox>("CoverageFilter").IsEnabled);
            tiles.SelectedItem = "Telegram";
            if (byDns && dns == null && target != null)
            {
                Assert.False(Find<CheckBox>("ServiceByDns").IsVisible);
                Click("EnterServiceDomains");
                Find<TextBox>("ServiceDomainInput").Text = string.Join('\n', domains);
                await WaitFor(() => Find<CheckBox>("ServiceByDns").IsVisible);
            }
            if (byDns) Assert.True(Find<CheckBox>("ServiceByDns").IsVisible);
            Find<CheckBox>("ServiceByAddress").IsChecked = byIp;
            Find<CheckBox>("ServiceByDns").IsChecked = byDns;
            var button = target switch { null => "RouteAutomatic", "ISP" => "RouteDirect", _ => "RouteViaTunnel" };
            if (button == "RouteViaTunnel") Find<ComboBox>("ServiceTunnel").SelectedItem = target;
            var oldDns = string.IsNullOrEmpty(dns) ? null : dns;
            var newDns = byDns ? target : oldDns;
            var newIp = byIp ? target : ip;
            bool changed = newDns != oldDns || newIp != ip;
            if (target == null && !changed)
            {
                Assert.False(Find<Button>(button).IsVisible);
                Assert.Empty(device.Commands);
                return;
            }
            Assert.True(Find<Button>(button).IsVisible);
            await WaitFor(() => Find<Button>(button).IsEnabled);
            Click(button);
            await WaitFor(() => tiles.IsEnabled || plans.ItemCount > 0);
            Assert.Empty(device.Commands);
            if (!changed)
            {
                Assert.Empty(plans.Items);
                return;
            }
            Assert.NotEmpty(plans.Items);
            var batching = Find<CheckBox>("RouteBatch");
            Assert.Equal(batching.IsVisible, batching.IsChecked == true);
            if (batch) Assert.True(batching.IsVisible);
            else batching.IsChecked = false;
            Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
            Click("ApplyPlanButton");
            await WaitFor(() => plans.ItemCount == 0 || Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.Empty(plans.Items);
            Assert.Equal(batch ? 1 : 0, device.Batches);
            Assert.Equal("system configuration save", device.Commands.Last());
            Assert.Single(device.Commands, c => c == "system configuration save");
            Assert.Equal(newIp != ip, device.Commands.Any(c => c.Contains("ip route ")));
            Assert.Equal(newDns != oldDns, device.Commands.Any(c => c.Contains("object-group")));
            var after = new RouteDraft(Address, device.Saved);
            var routes = after.Report.Routes.Where(r => r.Fields.Comment == "KM:Telegram").ToArray();
            Assert.Equal(newIp == null ? 0 : service.Networks.Count, routes.Length);
            Assert.All(routes, row => Assert.Equal(newIp, row.Fields.Exit));
            Assert.True(new DnsRouteTable(config).Find("news")!.Matches(after.DnsLists.Find("news")));
            var list = after.NamedServiceList("Telegram");
            Assert.Equal(newDns, list?.Route?.Interface);
            if (dns != null) Assert.Equal("chat", list?.Id);
            if (list != null) Assert.True(list.Includes.SetEquals(domains));
            if (newDns != null) Assert.Equal(new DnsRouteBinding(newDns, true, oldDns != null), list!.Route);
        }
        finally { window.Close(); folder.Delete(true); }
    }
}
