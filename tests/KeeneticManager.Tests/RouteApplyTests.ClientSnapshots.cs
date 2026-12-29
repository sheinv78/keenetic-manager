using System.Net;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public partial class RouteApplyTests
{
    private const string SavedClients = "known host \"SavedDevice\" 02:00:00:00:00:01\nip hotspot\nexit\n" + Baseline;
    private const string LiveClients = "known host \"SavedDevice\" 02:00:00:00:00:01\n" +
        "known host \"PrivateDevice\" 02:00:00:00:00:02\nip hotspot\n" +
        "    host 02:00:00:00:00:02 permit\n    host 02:00:00:00:00:02 priority 3\nexit\n" + Baseline;

    [AvaloniaTheory]
    [InlineData("stable")]
    [InlineData("caught-up")]
    [InlineData("different")]
    [InlineData("missing")]
    public async Task Extra_client_settings_recheck_both_snapshots_once_and_never_save(string mode)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", "ru");
        var router = new ClientSnapshotRouter(mode);
        var window = new MainWindow(path, address => new RouterClient(address, router));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task PressAsync(string name)
        {
            Find<Button>(name).Press();
            while (!Find<Button>("ConnectButton").IsEnabled) await Task.Delay(10, limit.Token);
        }
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            await PressAsync("ConnectButton");
            Assert.True(Find<Grid>("RoutesPage").IsVisible);
            Assert.Equal((2, 2), (router.Startups, router.Running));
            var notice = Find<TextBlock>("SnapshotNotice");
            Assert.Equal(mode != "caught-up", notice.IsVisible);
            if (mode == "caught-up") return;
            if (mode == "different")
            {
                Assert.Contains("hostname", notice.Text);
                Assert.DoesNotContain("Private", notice.Text);
                return;
            }
            Assert.Contains("Список устройств · сохранено 1 · сейчас 2", notice.Text);
            Assert.Contains("настройках клиентов — 2", notice.Text);
            Assert.Contains("Обновить данные", notice.Text);
            Assert.DoesNotContain("known host", notice.Text);
            Find<Button>("SnapshotToggle").Press();
            var detail = Find<TextBlock>("SnapshotGroups");
            Assert.Contains("known host", detail.Text);
            Assert.Contains("ip hotspot", detail.Text);
            Assert.DoesNotContain("Private", notice.Text + detail.Text);
            Assert.DoesNotContain("02:00", notice.Text + detail.Text);
            if (mode == "stable") await DocumentationTests.CaptureAfterLayoutAsync(window, "client-snapshot-details");
            Find<Button>("SnapshotToggle").Press();
            await PressAsync("SnapshotRefresh");
            Assert.True(notice.IsVisible);
            Assert.Equal((3, 3), (router.Startups, router.Running));
            router.Resolved = true;
            await PressAsync("SnapshotRefresh");
            Assert.False(notice.IsVisible);
            Assert.Equal((4, 4), (router.Startups, router.Running));
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task Recheck_does_not_run_on_remote_routers_or_for_unrelated_changes()
    {
        var device = new ClientSnapshotRouter("stable");
        using var client = new RouterClient(Address, device) { RemoteManagement = true };
        var extra = RouteDraft.FromRouter(Address, SavedClients, LiveClients);
        Assert.Same(extra, await client.RecheckClientRowsAsync(extra, default));
        client.RemoteManagement = false;
        var mixed = RouteDraft.FromRouter(Address, SavedClients, LiveClients + "\nhostname Private");
        Assert.Same(mixed, await client.RecheckClientRowsAsync(mixed, default));
        var removed = RouteDraft.FromRouter(Address, LiveClients, SavedClients);
        Assert.Same(removed, await client.RecheckClientRowsAsync(removed, default));
        Assert.Equal((0, 0), (device.Startups, device.Running));
    }

    private sealed class ClientSnapshotRouter(string mode) : HttpMessageHandler
    {
        // Одно из правил относится к другому адресу. Совпадения числа строк
        // недостаточно, чтобы предложить сохранение одного устройства.
        private static readonly string UnrelatedClients = LiveClients.Replace(
            "host 02:00:00:00:00:02 priority", "host 02:00:00:00:00:03 priority");
        internal int Startups, Running;
        internal bool Resolved;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt":
                    Startups++;
                    response.Content = new StringContent(Resolved || Startups > 1 && mode != "stable" ? UnrelatedClients : SavedClients);
                    break;
                case "/rci/show/running-config":
                    Running++;
                    if (!Resolved && Running > 1 && mode == "missing")
                        response.StatusCode = HttpStatusCode.ServiceUnavailable;
                    else
                    {
                        var current = Running > 1 && mode == "different" ? UnrelatedClients + "\nhostname Private" : UnrelatedClients;
                        response.Content = JsonContent.Create(new { message = current.Split('\n') });
                    }
                    break;
                default: throw new InvalidOperationException();
            }
            return Task.FromResult(response);
        }
    }
}
