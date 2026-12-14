using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ActiveRouteWindowTests
{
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
            firstResponse.SetResult();
            while (rows.ItemCount != 2)
                await Task.Delay(10, timeout.Token);
            Assert.False(progress.IsVisible);
            search.Text = "192.0.2.254";
            while (rows.ItemCount != 1)
                await Task.Delay(10, timeout.Token);
            Assert.Equal("ISP", Assert.IsType<ActiveRoute>(rows.Items[0]).Exit);
            tabs.SelectedIndex = 0;
            tabs.SelectedIndex = 1;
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
            Assert.Equal(1, window.FindControl<ItemsControl>("Routes")!.ItemCount);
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
            string[] Networks() => table.Items.OfType<ActiveRoute>().Select(row => row.Network).ToArray();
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
            var backup = Assert.Single(table.Items.OfType<ActiveRoute>());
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

    private sealed class TableRouter(string? activeTable = null) : HttpMessageHandler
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
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ip route default ISP") };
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
