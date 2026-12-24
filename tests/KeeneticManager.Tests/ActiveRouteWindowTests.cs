using System.Net;
using System.Net.Http.Json;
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

public class ActiveRouteWindowTests
{
    [Fact]
    public void Labels_require_the_same_path_and_do_not_guess_between_competing_rules()
    {
        var report = RouteReport.Read(new StringReader("""
            ip route 192.0.2.0/24 ISP !Other
            ip route 192.0.2.0/24 192.0.2.1 VPN !KM:Google+RB.ChatGPT
            ip route 198.51.100.0/24 VPN !First
            ip route 198.51.100.0/24 VPN !Second
            ip route 203.0.113.0/24 192.0.2.1 !Office
            """));
        var rows = ActiveRouteRow.Build([
            new("192.0.2.0/24", "VPN", "192.0.2.1", 10),
            new("192.0.2.0/24", "VPN", "192.0.2.2", 10),
            new("198.51.100.0/24", "VPN", "", null),
            new("203.0.113.0/24", "ISP", "192.0.2.1", 5)
        ], report, null, key => key, default);
        Assert.Equal("Google, ChatGPT", rows[0].Purpose);
        Assert.Contains("ActiveBinding · Google · 192.0.2.0/24", rows[0].Details);
        Assert.Contains("ActiveBinding · ChatGPT · 192.0.2.0/24", rows[0].Details);
        Assert.Equal("ActiveUnknown", rows[1].Purpose);
        Assert.Equal("ActiveUnknown", rows[2].Purpose);
        Assert.Contains("ActiveAmbiguous", rows[2].Details);
        Assert.Equal("Office", rows[3].Purpose);
    }

    [AvaloniaFact]
    public async Task Active_services_use_snapshot_labels_and_refresh_locally_when_the_catalog_arrives()
    {
        var path = Path.Combine(Path.GetTempPath(), $"active-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var router = new TableRouter("""
            [{"destination":"default","interface":"PPPoE0","gateway":"0.0.0.0","metric":1000},
             {"destination":"192.0.2.0/24","interface":"Wireguard1","gateway":"0.0.0.0","metric":1000},
             {"destination":"198.51.100.0/24","interface":"Wireguard1","gateway":"0.0.0.0","metric":1000},
             {"destination":"203.0.113.0/24","interface":"Wireguard1","gateway":"0.0.0.0","metric":1000}]
            """, """
            ip route 192.0.2.0/24 Wireguard1 auto !Telegram
            ip route 198.51.100.0/24 Wireguard1 !4
            ip route 203.0.113.0/24 ISP !Other
            """);
        var catalog = new RockBlackCatalog(new string('b', 40), DateTimeOffset.UnixEpoch, [
            ServiceProfile.Parse("RB.ChatGPT", "route add 198.51.100.0 mask 255.255.255.0 0.0.0.0"),
            ServiceProfile.Parse("Google", "route add 203.0.113.0 mask 255.255.255.128 0.0.0.0")
        ]);
        var window = new MainWindow(path, address => new RouterClient(address, router),
            downloadCatalog: _ => Task.FromResult(catalog));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        window.Show();
        try
        {
            T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Find<TextBox>("Address").Text = "http://192.0.2.1";
            Find<TextBox>("Password").Text = "test-only";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Assert.Equal(0, Find<TabControl>("RouteTabs").SelectedIndex);
            Click("ShowRouteTable");
            var configuredGroup = Find<ComboBox>("RouteGroup");
            Assert.Equal("По сервисам", configuredGroup.SelectedItem);
            Assert.Equal("Строка", Find<ComboBox>("RouteOrder").SelectedItem);
            var configured = Find<ItemsControl>("Routes");
            Assert.Equal(new[] { "Other · 1", "Telegram · 1", "Не определено · 1" },
                configured.Items.OfType<RouteGroupHeading>().Select(item => item.Title));
            configuredGroup.SelectedIndex = 0;
            Find<TabControl>("RouteTabs").SelectedIndex = 1;
            var table = Find<ItemsControl>("ActiveRoutes");
            ActiveRouteRow[] Rows() => table.Items.OfType<ActiveRouteRow>().ToArray();
            string[] Headings() => table.Items.OfType<RouteGroupHeading>().Select(group => group.Title).ToArray();
            while (Rows().Length != 4) await Task.Delay(10, timeout.Token);
            var group = Find<ComboBox>("ActiveGroup");
            Assert.Equal("По сервисам", group.SelectedItem);
            Assert.Equal("Порядок ответа роутера", Find<ComboBox>("ActiveOrder").SelectedItem);
            Assert.Equal(new[] { "Telegram · 1", "Не определено · 2", "По умолчанию · 1" }, Headings());
            Assert.Equal("Название «Telegram» взято из комментария к сохранённому маршруту.",
                Rows().Single(row => row.Purpose == "Telegram").Hint);
            window.UpdateLayout();
            var activeTable = Find<ScrollViewer>("ActiveTable");
            Assert.DoesNotContain(activeTable.GetVisualDescendants().OfType<TextBlock>(),
                cell => cell.IsEffectivelyVisible && cell.Text is "Источник" or "Комментарий");
            Click("LoadActiveCatalog");
            while (!Rows().Any(row => row.Purpose == "ChatGPT")) await Task.Delay(10, timeout.Token);
            Assert.Equal(new[] { "ChatGPT · 1", "Google · 1", "Telegram · 1", "По умолчанию · 1" }, Headings());
            group.SelectedIndex = 0;
            Assert.Equal("Без группировки", group.SelectedItem);
            Assert.Empty(Headings());
            Assert.Equal("По умолчанию", Rows()[0].Purpose);
            Assert.Equal("Telegram", Rows()[1].Purpose);
            Assert.Equal("ChatGPT", Rows()[2].Purpose);
            Assert.Contains("RockBlack · ChatGPT", Rows()[2].Hint);
            Assert.Contains("Комментарий · 4", Rows()[2].Hint);
            Assert.Equal("Google", Rows()[3].Purpose);
            Assert.Contains("RockBlack · часть · Google", Rows()[3].Hint);
            Assert.DoesNotContain("Google", Rows()[0].Details);
            Find<ComboBox>("ActiveOrder").SelectedIndex = 4;
            Assert.Equal("ChatGPT", Rows()[0].Purpose);
            group.SelectedIndex = 2;
            Find<TextBox>("ActiveSearch").Text = "chatgpt";
            while (table.ItemCount != 2) await Task.Delay(10, timeout.Token);
            Assert.Equal("ChatGPT · 1", Assert.IsType<RouteGroupHeading>(table.Items[0]).Title);
            Assert.Equal("198.51.100.0/24", Assert.Single(Rows()).Route.Network);
            Find<TabControl>("RouteTabs").SelectedIndex = 0;
            Assert.Equal("Без группировки", configuredGroup.SelectedItem);
            Assert.Equal(3, configured.ItemCount);
            Assert.Equal(1, router.TableRequests);
        }
        finally
        {
            window.Close();
            File.Delete(path);
            File.Delete(path + ".language");
            File.Delete(path + ".updates.json");
        }
    }

    [AvaloniaFact]
    public async Task Shared_prefixes_have_one_group_and_bounded_columns_while_all_names_remain_searchable()
    {
        var path = Path.Combine(Path.GetTempPath(), $"active-{Guid.NewGuid():N}");
        File.WriteAllText(path + ".language", "ru");
        var router = new TableRouter("""
            [{"destination":"default","interface":"PPPoE0","gateway":"192.0.2.254","metric":1000},
             {"destination":"192.0.2.0/24","interface":"Wireguard1","metric":1000},
             {"destination":"198.51.100.0/24","interface":"Wireguard1","metric":1000},
             {"destination":"203.0.113.0/24","interface":"Wireguard1","metric":1000},
             {"destination":"203.0.114.0/24","interface":"Wireguard1","metric":1000}]
            """, """
            ip route 192.0.2.0/24 Wireguard1 auto !Telegram
            ip route 203.0.114.0/24 Wireguard1 !KM:Google+RB.ChatGPT
            """);
        var profiles = Enumerable.Range(1, 20).Select(i => ServiceProfile.Parse($"RB.Service{i:D2}",
            "route add 198.51.100.0 mask 255.255.255.0 0.0.0.0" +
            (i <= 17 ? "\nroute add 203.0.113.0 mask 255.255.255.128 0.0.0.0" : ""))).ToArray();
        var catalog = new RockBlackCatalog(new string('b', 40), DateTimeOffset.UnixEpoch, profiles);
        var window = new MainWindow(path, address => new RouterClient(address, router),
            downloadCatalog: _ => Task.FromResult(catalog));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        window.Show();
        try
        {
            T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
            void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Find<TextBox>("Address").Text = "http://192.0.2.1";
            Find<TextBox>("Password").Text = "test-only";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<TabControl>("RouteTabs").SelectedIndex = 1;
            var table = Find<ItemsControl>("ActiveRoutes");
            ActiveRouteRow[] Rows() => table.Items.OfType<ActiveRouteRow>().ToArray();
            while (Rows().Length != 5) await Task.Delay(10, timeout.Token);
            Click("LoadActiveCatalog");
            while (!Rows().Any(row => row.ServiceSummary == "Сервисы · 20")) await Task.Delay(10, timeout.Token);
            Assert.Equal(new[] { "Telegram · 1", "По умолчанию · 1", "Общие сети · 3" },
                table.Items.OfType<RouteGroupHeading>().Select(h => h.Title));
            Assert.Equal(new[] { "Сервисы · 20", "Сервисы · 17", "Сервисы · 2" }, Rows().Where(row => row.Shared).Select(row => row.ServiceSummary));
            window.UpdateLayout();
            Assert.Equal(0, Find<ScrollViewer>("ActiveTable").ScrollBarMaximum.X);
            Assert.DoesNotContain(table.GetVisualDescendants().OfType<TextBlock>(),
                cell => cell.IsEffectivelyVisible && cell.Text == "Telegram");
            var buttons = table.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
            Assert.Equal(3, buttons.Length);
            Assert.Contains(buttons[0].GetVisualDescendants().OfType<TextBlock>(), cell => cell.Text == "Сервисы · 20");
            Find<ComboBox>("ActiveGroup").SelectedIndex = 0;
            window.UpdateLayout();
            Assert.Equal(5, Rows().Length);
            Assert.Contains(table.GetVisualDescendants().OfType<TextBlock>(),
                cell => cell.IsEffectivelyVisible && cell.Text == "Telegram");
            Assert.Equal(0, Find<ScrollViewer>("ActiveTable").ScrollBarMaximum.X);
            Assert.DoesNotContain(table.GetVisualDescendants().OfType<TextBlock>(),
                cell => cell.IsEffectivelyVisible && cell.Text?.Contains("Service01,") == true);
            Find<TextBox>("ActiveSearch").Text = "service20";
            while (Rows().Length != 1) await Task.Delay(10, timeout.Token);
            Assert.Equal("198.51.100.0/24", Rows()[0].Route.Network);
            Assert.Contains("Service20", Rows()[0].Details);
            Assert.Equal(1, router.TableRequests);
        }
        finally
        {
            window.Close();
            File.Delete(path);
            File.Delete(path + ".language");
            File.Delete(path + ".updates.json");
        }
    }

    [AvaloniaFact]
    public async Task Active_tab_reads_on_demand_filters_locally_and_keeps_last_read_on_refresh_failure()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var firstResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new TableRouter { ResponseGate = firstResponse.Task };
        var window = new MainWindow(path, address => new RouterClient(address, router));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            window.FindControl<TextBox>("Address")!.Text = "http://192.0.2.1";
            window.FindControl<TextBox>("Password")!.Text = "test-only";
            window.FindControl<Button>("ConnectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible)
                await Task.Delay(10, timeout.Token);

            var tabs = window.FindControl<TabControl>("RouteTabs")!;
            var rows = window.FindControl<ItemsControl>("ActiveRoutes")!;
            var refresh = window.FindControl<Button>("RefreshActive")!;
            var search = window.FindControl<TextBox>("ActiveSearch")!;
            var status = window.FindControl<TextBlock>("ActiveStatus")!;
            Assert.Equal(0, tabs.SelectedIndex);
            Assert.Equal(0, router.TableRequests);
            tabs.SelectedIndex = 1;
            var progress = window.FindControl<ProgressBar>("ActiveReadProgress")!;
            Assert.True(progress.IsVisible);
            Assert.False(refresh.IsEnabled);
            var grouping = window.FindControl<ComboBox>("ActiveGroup")!;
            grouping.SelectedIndex = 0;
            firstResponse.SetResult();
            while (rows.ItemCount != 2)
                await Task.Delay(10, timeout.Token);
            Assert.False(progress.IsVisible);
            search.Text = "192.0.2.254";
            while (rows.ItemCount != 1)
                await Task.Delay(10, timeout.Token);
            Assert.Equal("ISP", Assert.IsType<ActiveRouteRow>(rows.Items[0]).Route.Exit);
            tabs.SelectedIndex = 0;
            tabs.SelectedIndex = 1;
            Assert.Equal(0, grouping.SelectedIndex);
            Assert.Equal("192.0.2.254", search.Text);
            Assert.Equal(1, rows.ItemCount);
            var priorStatus = status.Text;
            Assert.Equal(1, router.TableRequests);

            router.DenyRead = true;
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!refresh.IsEnabled)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(2, router.TableRequests);
            Assert.NotEqual(priorStatus, status.Text);
            Assert.Equal(1, rows.ItemCount);
            router.DenyRead = false;
            router.ResponseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(progress.IsVisible);
            tabs.SelectedIndex = 0;
            Assert.True(router.LastTableToken.IsCancellationRequested);
            Assert.Equal(1, window.ConfiguredRouteCount());
            using var file = new MemoryStream("ip route default ISP"u8.ToArray());
            await window.ReadConfigurationAsync("offline.txt", file);
            tabs.SelectedIndex = 1;
            Assert.False(refresh.IsEnabled);
            Assert.Equal(0, rows.ItemCount);
            Assert.Equal(3, router.TableRequests);
        }
        finally
        {
            window.Close();
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task Active_table_sorts_numerically_and_groups_locally_by_interface()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var router = new TableRouter("""
            [{"destination":"100.0.0.0/8","interface":"ISP"},
             {"destination":"9.0.1.0/24","interface":"\\x42ackup"},
             {"destination":"9.0.0.0/16","interface":"ISP"}]
            """);
        var window = new MainWindow(path, address => new RouterClient(address, router));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            window.FindControl<TextBox>("Address")!.Text = "http://192.0.2.1";
            window.FindControl<TextBox>("Password")!.Text = "test-only";
            window.FindControl<Button>("ConnectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible)
                await Task.Delay(10, timeout.Token);
            window.FindControl<TabControl>("RouteTabs")!.SelectedIndex = 1;
            var table = window.FindControl<ItemsControl>("ActiveRoutes")!;
            var order = window.FindControl<ComboBox>("ActiveOrder")!;
            var group = window.FindControl<ComboBox>("ActiveGroup")!;
            var descending = window.FindControl<CheckBox>("ActiveDescending")!;
            string[] Networks() => table.Items.OfType<ActiveRouteRow>().Select(row => row.Route.Network).ToArray();
            group.SelectedIndex = 0;
            while (table.ItemCount != 3)
                await Task.Delay(10, timeout.Token);

            Assert.Equal(new[] { "100.0.0.0/8", "9.0.1.0/24", "9.0.0.0/16" }, Networks());
            order.SelectedIndex = 1;
            Assert.Equal(new[] { "9.0.0.0/16", "9.0.1.0/24", "100.0.0.0/8" }, Networks());
            order.SelectedIndex = 2;
            descending.IsChecked = true;
            Assert.Equal(new[] { "9.0.1.0/24", "9.0.0.0/16", "100.0.0.0/8" }, Networks());
            order.SelectedIndex = 3;
            descending.IsChecked = false;
            Assert.Equal(new[] { "9.0.1.0/24", "100.0.0.0/8", "9.0.0.0/16" }, Networks());
            group.SelectedIndex = 1;
            Assert.Equal(5, table.ItemCount);
            Assert.Equal("Backup · 1", Assert.IsType<RouteGroupHeading>(table.Items[0]).Title);
            Assert.Equal("ISP · 2", Assert.IsType<RouteGroupHeading>(table.Items[2]).Title);
            window.FindControl<TextBox>("ActiveSearch")!.Text = "Backup";
            while (table.ItemCount != 2) await Task.Delay(10, timeout.Token);
            var backup = Assert.Single(table.Items.OfType<ActiveRouteRow>()).Route;
            Assert.Equal("Backup", backup.DisplayExit);
            Assert.Equal(@"\x42ackup", backup.Exit);
            window.FindControl<TextBox>("ActiveSearch")!.Text = "ISP";
            while (table.ItemCount != 3)
                await Task.Delay(10, timeout.Token);
            Assert.Equal("ISP · 2", Assert.IsType<RouteGroupHeading>(table.Items[0]).Title);
            Assert.Equal(1, router.TableRequests);
        }
        finally
        {
            window.Close();
            File.Delete(path);
        }
    }

    private sealed class TableRouter(string? activeTable = null, string configuration = "ip route default ISP") : HttpMessageHandler
    {
        internal int TableRequests { get; private set; }
        internal bool DenyRead { get; set; }
        internal Task ResponseGate { get; set; } = Task.CompletedTask;
        internal CancellationToken LastTableToken { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/auth") return new HttpResponseMessage(HttpStatusCode.OK);
            if (path == "/ci/startup-config.txt")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(configuration) };
            if (path == "/rci/show/running-config")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = configuration.Split('\n') }) };
            Assert.Equal("/rci/show/ip/route", path);
            TableRequests++;
            LastTableToken = token;
            await ResponseGate.WaitAsync(token);
            const string routes = """
                [{"destination":"0.0.0.0/0","gateway":"192.0.2.254","interface":"ISP"},
                 {"destination":"203.0.113.4/32","interface":"Backup"}]
                """;
            return new HttpResponseMessage(DenyRead ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
            {
                Content = new StringContent(activeTable ?? routes, Encoding.UTF8, "application/json")
            };
        }
    }
}
