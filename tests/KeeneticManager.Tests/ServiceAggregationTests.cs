using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ServiceAggregationTests
{
    private static readonly Uri Address = new("http://192.0.2.1/");
    private const string Left = "192.0.2.0/25";
    private const string Right = "192.0.2.128/25";
    private const string Parent = "192.0.2.0/24";
    private const string Header = "interface VPN\nexit";
    private const string Pair = Header + "\nip route " + Left + " VPN auto !KM:First\nip route " + Right + " VPN auto !KM:Second";
    private const string Save = "system configuration save";
    private static ActiveRoute Active(string network) => new(network, "VPN", "0.0.0.0", 10);

    [Theory]
    [InlineData("First", "Second", Right)]
    [InlineData("Second", "First", Left)]
    public void Draft_can_be_undone_and_either_half_survives_reconnection(string removed, string kept, string network)
    {
        var draft = new RouteDraft(Address, Header);
        Assert.Equal(1, draft.StageService(ServiceProfile.FromNetworks("First", Left), "VPN").Added);
        Assert.Equal(1, draft.StageService(ServiceProfile.FromNetworks("Second", Right), "VPN").Added);
        Assert.Equal(1, draft.StageServiceOptimization("VPN", []).Added);
        var step = Assert.Single(draft.Changes);
        Assert.Equal(Parent, step.Route.Network);
        Assert.Equal(["First"], ServiceOwnership.OwnersAt(step.Result!, IPAddress.Parse("192.0.2.127")));
        Assert.Equal(["Second"], ServiceOwnership.OwnersAt(step.Result!, IPAddress.Parse("192.0.2.128")));
        draft.Undo(0);
        Assert.Equal(2, draft.PlanCount);
        var loaded = new RouteDraft(Address, Header + "\n" + step.AddCommand);
        Assert.Equal(0, loaded.StageService(ServiceProfile.FromNetworks(kept, network), "VPN").Added);
        Assert.NotNull(loaded.StageServiceRemoval(removed, "VPN").Conflict);
        Assert.Equal(2, loaded.StageServiceRemoval(removed, "VPN", [Active(Parent)]).Added);
        Assert.Equal($"ip route {network} VPN !KM:{kept}", loaded.Changes.First().AddCommand);
        Assert.Equal($"no ip route {Parent} VPN", loaded.Changes.Last().RemoveCommand);
        Assert.Equal(1, loaded.CountServiceRoutes(kept, "VPN", true));
        Assert.Equal(0, loaded.CountServiceRoutes(removed, "VPN", true));
    }

    [Fact]
    public void Nested_shared_range_keeps_both_owners_without_expanding_coverage()
    {
        var draft = new RouteDraft(Address, Pair.Replace(Right, Parent).Replace("KM:First", "KM:First+Third"));
        Assert.Equal(2, draft.StageServiceOptimization("VPN", [Active(Left), Active(Parent)]).Added);
        var parent = draft.Changes.First();
        Assert.Equal(["Second"], ServiceOwnership.OwnersAt(parent.Result!, IPAddress.Parse("192.0.2.255")));
        var loaded = new RouteDraft(Address, Header + "\n" + parent.AddCommand);
        Assert.Equal(2, loaded.StageServiceRemoval("Second", "VPN", [Active(Parent)]).Added);
        Assert.Equal($"ip route {Left} VPN auto !KM:First+Third", loaded.Changes.First().AddCommand);
    }

    [Fact]
    public void More_services_can_share_an_existing_half_and_the_entire_network()
    {
        var draft = new RouteDraft(Address, Pair);
        draft.StageServiceOptimization("VPN", [Active(Left), Active(Right)]);
        var loaded = new RouteDraft(Address, Header + "\n" + draft.Changes.First().AddCommand);
        Assert.Equal(1, loaded.StageService(ServiceProfile.FromNetworks("Third", Left), "VPN").Added);
        Assert.Equal(1, loaded.StageService(ServiceProfile.FromNetworks("Fourth", Parent), "VPN").Added);
        var result = Assert.Single(loaded.Changes).Result!;
        Assert.Equal(["First", "Fourth", "Third"], ServiceOwnership.OwnersAt(result, IPAddress.Parse("192.0.2.1")));
        Assert.Equal(["Fourth", "Second"], ServiceOwnership.OwnersAt(result, IPAddress.Parse("192.0.2.129")));
    }

    [Fact]
    public void Oversized_mapping_keeps_the_original_routes()
    {
        var draft = new RouteDraft(Address, Pair.Replace("First", new string('A', 48)).Replace("Second", new string('B', 48)));
        Assert.Equal(0, draft.StageServiceOptimization("VPN", [Active(Left), Active(Right)]).Added);
        Assert.Empty(draft.Changes);
    }

    [Fact]
    public void Damaged_or_moved_label_does_not_grant_ownership()
    {
        var draft = new RouteDraft(Address, Pair);
        draft.StageServiceOptimization("VPN", [Active(Left), Active(Right)]);
        var command = draft.Changes.First().AddCommand!;
        foreach (var invalid in new[] { command[..^1], command.Replace(Parent, "192.0.3.0/24") })
        {
            var loaded = new RouteDraft(Address, Header + "\n" + invalid);
            Assert.Empty(loaded.ConfiguredServiceNames);
            Assert.NotNull(loaded.StageServiceOptimization("VPN", []).Conflict);
            Assert.Empty(loaded.Changes);
        }
    }

    [Fact]
    public void Incompatible_or_unmanaged_paths_cannot_be_merged()
    {
        void Check(string config, params ActiveRoute[] paths)
        {
            var draft = new RouteDraft(Address, config);
            draft.StageServiceOptimization("VPN", paths);
            Assert.Empty(draft.Changes);
        }
        Check(Pair, Active(Left), Active(Right) with { Metric = 20 });
        Check(Pair, Active(Left), Active(Right) with { Gateway = "192.0.2.1" });
        Check(Pair, Active(Left), Active(Right), Active(Parent));
        Check(Pair, Active(Left), Active(Right), Active(Left));
        Check(Pair.Replace("auto !KM:First", "!KM:First"), Active(Left), Active(Right));
        Check(Pair.Replace("KM:First", "First"), Active(Left), Active(Right));
        Check(Pair.Replace(Left, "192.0.2.0/26").Replace(Right, Parent),
            Active("192.0.2.0/26"), Active(Parent), Active(Left) with { Exit = "ISP" });
        Check(Pair.Replace(Left, "0.0.0.0/1").Replace(Right, "128.0.0.0/1"), Active("0.0.0.0/1"), Active("128.0.0.0/1"));
    }

    [Theory]
    [InlineData("stale", 0)]
    [InlineData("truncated", 1)]
    [InlineData("metric", 1)]
    public async Task Unexpected_device_state_stops_before_removals_and_save(string fault, int count)
    {
        var device = new Device(fault);
        using var client = new RouterClient(Address, device);
        var draft = new RouteDraft(Address, Pair);
        draft.StageServiceOptimization("VPN", [Active(Left), Active(Right)]);
        await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(count, device.Commands.Count);
        Assert.Equal(Pair, device.Saved);
    }

    [Fact]
    public async Task Delayed_startup_snapshot_is_retried_without_repeating_the_save()
    {
        var device = new Device("delayed");
        using var client = new RouterClient(Address, device);
        var draft = new RouteDraft(Address, Pair);
        draft.StageServiceOptimization("VPN", [Active(Left), Active(Right)]);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Contains("!KM2:", saved);
        Assert.Equal(9, device.ReadsAfterSave);
        Assert.Single(device.Commands, command => command == Save);
    }

    [Fact]
    public async Task Concurrent_edit_after_save_stops_verification_immediately()
    {
        var device = new Device("concurrent");
        using var client = new RouterClient(Address, device);
        var draft = new RouteDraft(Address, Pair);
        draft.StageServiceOptimization("VPN", [Active(Left), Active(Right)]);
        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(1, device.ReadsAfterSave);
        Assert.Single(device.Commands, command => command == Save);
    }

    [AvaloniaFact]
    public async Task Desktop_previews_before_writing_and_split_restores_the_other_route()
    {
        var device = new Device();
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            address => new RouterClient(address, device));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (window.FindControl<ItemsControl>("Routes")!.ItemCount != 2) await Task.Delay(10, timeout.Token);
            Click("ServicesPageButton");
            window.FindControl<ComboBox>("ServiceExit")!.SelectedItem = "VPN";
            Click("OptimizeServices");
            var plan = window.FindControl<ItemsControl>("PlanList")!;
            while (plan.ItemCount == 0) await Task.Delay(10, timeout.Token);
            Assert.Contains("!KM2:", Assert.IsType<PlanRow>(plan.Items[0]).Commands);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            while (window.FindControl<ItemsControl>("Routes")!.ItemCount != 1) await Task.Delay(10, timeout.Token);
            Assert.StartsWith($"ip route {Parent} VPN auto !KM2:", device.Commands[0]);
            Assert.Equal(Save, device.Commands[3]);
            var loaded = new RouteDraft(Address, device.Saved);
            loaded.StageServiceRemoval("First", "VPN", [Active(Parent)]);
            using var client = new RouterClient(Address, device);
            await client.ApplyRoutesAsync(loaded, null, default);
            Assert.Equal(Header + $"\nip route {Right} VPN auto !KM:Second", device.Saved);
        }
        finally { window.Close(); }
    }

    private sealed class Device(string? fault = null) : HttpMessageHandler
    {
        private string running = Pair;
        public int ReadsAfterSave { get; private set; }
        public string Saved { get; private set; } = Pair;
        public List<string> Commands { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt":
                    var snapshot = Saved;
                    if (Commands.Contains(Save))
                    {
                        ReadsAfterSave++;
                        if (fault == "delayed" && ReadsAfterSave <= 8) snapshot = Pair;
                        if (fault == "concurrent") snapshot = Pair + "\nip route 203.0.113.0/24 VPN";
                    }
                    response.Content = new StringContent(snapshot);
                    break;
                case "/rci/show/running-config": response.Content = JsonContent.Create(new { message = running.Split('\n') }); break;
                case "/rci/show/ip/route":
                    var routes = RouteReport.Read(new StringReader(running)).Routes;
                    response.Content = JsonContent.Create(routes.Select(row => new
                    {
                        destination = row.Network, @interface = "VPN", gateway = "0.0.0.0",
                        metric = fault == "stale" || fault == "metric" && row.Network == Parent ? 20 : 10
                    }));
                    break;
                case "/rci/":
                    using (var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = json!.RootElement.GetProperty("parse").GetString()!;
                        Commands.Add(command);
                        if (command.StartsWith("ip route ")) running += "\n" + (fault == "truncated" ? command[..^1] : command);
                        else if (command == Save) Saved = running;
                        else running = string.Join('\n', running.Split('\n').Where(line =>
                            !line.StartsWith("ip route " + command.Split(' ')[3] + " ")));
                    }
                    response.Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } });
                    break;
                default: Assert.Fail("Unexpected endpoint."); break;
            }
            return response;
        }
    }
}
