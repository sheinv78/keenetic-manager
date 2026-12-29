using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public partial class RouteApplyTests
{
    private static Uri ClientSaveOrigin(string connection) => connection is "remote" or "no-fresh-connection"
        ? new Uri("https://office.example.org") : RegistrationOrigin;

    private static MainWindow ClientSaveWindow(string path, ClientSaveDevice router, string connection)
    {
        File.WriteAllText(path + ".language", "ru");
        return new MainWindow(path, address => new RouterClient(address, router, freshConnection: connection == "remote"
            ? () => new RouterClient(address, new ClientSaveDevice.FreshConnection(router)) : null)
        {
            LocalGateways = () => [new(IPAddress.Parse(connection == "gateway" ? RegistrationOrigin.Host : "192.168.77.254"), "Test adapter")]
        });
    }

    private static void StageClientRoute(MainWindow window)
    {
        window.FindControl<ComboBox>("TargetExit")!.SelectedItem = "Wireguard3";
        window.FindControl<TextBox>("NewNetwork")!.Text = "203.0.113.42/32";
        window.FindControl<Button>("StageAddition")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(window.FindControl<Grid>("PlanPage")!.IsVisible);
        Assert.Single(window.FindControl<ListBox>("PlanList")!.Items);
    }

    [AvaloniaTheory]
    [InlineData("save", "gateway")]
    [InlineData("save", "lan")]
    [InlineData("save", "remote")]
    [InlineData("lost-response", "remote")]
    [InlineData("cancel", "gateway")]
    [InlineData("stale", "gateway")]
    [InlineData("mixed", "gateway")]
    [InlineData("blocked", "no-fresh-connection")]
    public async Task Client_save_requires_a_fresh_snapshot_and_explicit_confirmation(string mode, string connection)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        var router = new ClientSaveDevice(path + ".backups", mode);
        if (mode == "mixed") router.Running += "\nhostname PrivateChange";
        var window = ClientSaveWindow(path, router, connection);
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
            var origin = ClientSaveOrigin(connection);
            Find<CheckBox>("RemoteMode").IsChecked = origin.Scheme == Uri.UriSchemeHttps;
            Find<TextBox>("Address").Text = origin.ToString();
            Find<TextBox>("Password").Text = "example-only";
            await PressAsync("ConnectButton");
            var notice = Find<TextBlock>("SnapshotNotice");
            var review = Find<Button>("SnapshotReview");
            var confirmation = Find<StackPanel>("ClientSaveConfirmation");
            Assert.True(Find<Grid>("RoutesPage").IsVisible);
            Assert.False(review.IsEffectivelyVisible);
            Assert.False(confirmation.IsVisible);
            Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.Empty(router.Commands);
            if (mode == "mixed")
            {
                Assert.True(notice.IsEffectivelyVisible);
                StageClientRoute(window);
                Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
                Assert.Empty(router.Commands);
                return;
            }

            Assert.False(notice.IsEffectivelyVisible);
            Assert.True(Find<Button>("CheckFirmware").IsEnabled);
            Find<Button>("ConfigurationPageButton").Press();
            if (mode == "blocked")
            {
                Assert.False(review.IsEffectivelyVisible && review.IsEffectivelyEnabled);
                Assert.False(confirmation.IsVisible);
                Find<Button>("RoutesPageButton").Press();
                StageClientRoute(window);
                var apply = Find<Button>("ApplyPlanButton");
                Assert.False(apply.IsEnabled);
                var explanation = string.Join(" ", new[] { "PlanTarget", "PlanSummary", "SnapshotNotice" }
                    .Select(Find<TextBlock>).Where(text => text.IsEffectivelyVisible).Select(text => text.Text));
                Assert.Matches("(?i)веб|соединен", explanation);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                while (!Find<ListBox>("PlanList").IsEnabled) await Task.Delay(10, limit.Token);
                Assert.Empty(router.Commands);
                Assert.False(Directory.Exists(path + ".backups"));
                return;
            }
            await PressAsync("SnapshotReview");
            Assert.True(confirmation.IsEffectivelyVisible);
            var warning = Find<TextBlock>("ClientSaveWarning").Text;
            Assert.False(string.IsNullOrWhiteSpace(warning));
            Assert.DoesNotContain("PrivateDevice", warning);
            Assert.DoesNotContain("02:00:00:00:00:02", warning);
            Assert.DoesNotContain("example-only", warning);
            Assert.Empty(router.Commands);
            Assert.False(Directory.Exists(path + ".backups"));
            if (mode == "cancel")
            {
                Find<Button>("CancelClientSave").Press();
                Assert.False(confirmation.IsVisible);
                Find<Button>("RoutesPageButton").Press();
                Assert.False(notice.IsEffectivelyVisible);
                Assert.False(review.IsEffectivelyVisible);
                Assert.Empty(router.Commands);
                Assert.False(Directory.Exists(path + ".backups"));
                return;
            }

            if (mode == "save" && connection == "gateway")
                await DocumentationTests.CaptureAfterLayoutAsync(window, "client-save-confirmation");
            if (mode == "stale") router.Running = LiveClients.Replace("priority 3", "priority 4");
            router.Reads.Clear();
            router.FreshReads.Clear();
            await PressAsync("ConfirmClientSave");
            Assert.Contains("/rci/show/running-config", router.Reads);
            if (mode == "stale")
            {
                Assert.Empty(router.Commands);
                Assert.True(notice.IsVisible);
                Assert.Equal(SavedClients, router.Saved);
                return;
            }

            Assert.Equal("system configuration save", Assert.Single(router.Commands));
            Assert.Equal(LiveClients, router.Saved);
            if (mode == "lost-response")
            {
                var journal = ApplyJournal.FileFor(path, origin);
                Assert.True(ApplyJournal.HasPending(journal));
                Assert.False(review.IsEffectivelyVisible);
                await PressAsync("JournalRefresh");
                Assert.False(ApplyJournal.HasPending(journal));
                Assert.Single(router.Commands);
            }
            Assert.Contains("/ci/startup-config.txt", router.Reads);
            Assert.False(confirmation.IsVisible);
            Assert.False(notice.IsVisible);
            Assert.False(review.IsEffectivelyVisible);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("apply", "gateway")]
    [InlineData("apply", "lan")]
    [InlineData("apply", "remote")]
    [InlineData("undo", "gateway")]
    [InlineData("stale", "gateway")]
    [InlineData("lost-response", "gateway")]
    [InlineData("lost-response", "remote")]
    [InlineData("expired", "remote")]
    [InlineData("expired-changed", "remote")]
    [InlineData("changed-after-save", "gateway")]
    [InlineData("changed-before-plan", "remote")]
    public async Task Client_settings_are_disclosed_in_the_plan_and_verified_before_any_route_command(string mode, string connection)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        var router = new ClientSaveDevice(path + ".backups", mode);
        var window = ClientSaveWindow(path, router, connection);
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var list = Find<ListBox>("PlanList");
        async Task PressPlanAsync(string name)
        {
            Find<Button>(name).Press();
            while (!list.IsEnabled) await Task.Delay(10, limit.Token);
        }

        window.Show();
        try
        {
            var origin = ClientSaveOrigin(connection);
            Find<CheckBox>("RemoteMode").IsChecked = origin.Scheme == Uri.UriSchemeHttps;
            Find<TextBox>("Address").Text = origin.ToString();
            Find<TextBox>("Password").Text = "example-only";
            Find<Button>("ConnectButton").Press();
            while (!Find<Button>("ConnectButton").IsEnabled) await Task.Delay(10, limit.Token);
            Assert.False(Find<TextBlock>("SnapshotNotice").IsEffectivelyVisible);
            Assert.False(Find<StackPanel>("ClientSaveConfirmation").IsVisible);
            Assert.True(Find<Button>("CheckFirmware").IsEnabled);
            StageClientRoute(window);
            var target = Find<TextBlock>("PlanTarget");
            Assert.True(target.IsEffectivelyVisible);
            Assert.Contains("устройств", target.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("PrivateDevice", target.Text);
            Assert.DoesNotContain("02:00:00:00:00:02", target.Text);
            Assert.DoesNotContain("00:02", target.Text);
            Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.Empty(router.Commands);
            if (mode == "apply" && connection == "gateway")
                await DocumentationTests.CaptureAfterLayoutAsync(window, "client-plan");
            router.Reads.Clear();
            await PressPlanAsync("CheckPlanButton");
            Assert.Contains("Обе конфигурации совпадают", Find<TextBlock>("PlanSummary").Text);
            Assert.Contains("/ci/startup-config.txt", router.Reads);
            Assert.Contains("/rci/show/running-config", router.Reads);
            Assert.Empty(router.Commands);
            Assert.False(Directory.Exists(path + ".backups"));
            Assert.Single(list.Items);
            Assert.Contains("устройств", target.Text, StringComparison.OrdinalIgnoreCase);
            if (mode == "undo")
            {
                window.UpdateLayout();
                list.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is PlanRow).Press();
                Assert.Empty(list.Items);
                Assert.Empty(router.Commands);
                Assert.False(Directory.Exists(path + ".backups"));
                return;
            }

            if (mode == "stale") router.Running = LiveClients.Replace("priority 3", "priority 4");
            router.Reads.Clear();
            router.FreshReads.Clear();
            await PressPlanAsync("ApplyPlanButton");
            var journal = ApplyJournal.FileFor(path, origin);
            if (mode == "stale")
            {
                Assert.Contains("/rci/show/running-config", router.Reads);
                Assert.Empty(router.Commands);
                Assert.Equal(SavedClients, router.Saved);
                Assert.False(Directory.Exists(path + ".backups"));
                Assert.False(ApplyJournal.HasPending(journal));
                return;
            }

            Assert.Equal(SavedClients, File.ReadAllText(Assert.Single(Directory.GetFiles(path + ".backups"))));
            if (mode == "changed-before-plan")
            {
                Assert.Equal(RouterClient.SaveCommand, Assert.Single(router.Commands));
                Assert.Equal(LiveClients, router.Saved);
                Assert.False(ApplyJournal.HasPending(journal));
                Assert.Single(list.Items);
                Assert.Contains("До запуска плана", Find<TextBlock>("MaintenanceNotice").Text);
                return;
            }
            if (mode is "expired" or "expired-changed")
            {
                Assert.Equal(RouterClient.SaveCommand, Assert.Single(router.Commands));
                Assert.True(ApplyJournal.HasPending(journal));
                Find<Button>("RouterPageButton").Press();
                Assert.True(Find<Button>("ConnectButton").IsEffectivelyVisible);
                Find<TextBox>("Password").Text = "example-only";
                Find<Button>("ConnectButton").Press();
                while (!Find<Grid>("PlanPage").IsVisible && !Find<Button>("ConnectButton").IsEnabled)
                    await Task.Delay(10, limit.Token);
                Assert.Single(router.Commands);
                Assert.Single(list.Items);
                if (mode == "expired-changed")
                {
                    Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
                    Assert.True(ApplyJournal.HasPending(journal));
                    return;
                }
                Assert.False(ApplyJournal.HasPending(journal));
                Assert.True(Find<Button>("ApplyPlanButton").IsEffectivelyEnabled);
                Assert.True(Find<Grid>("PlanPage").IsVisible);
                await PressPlanAsync("ApplyPlanButton");
            }
            if (mode is "lost-response" or "changed-after-save")
            {
                Assert.Equal(RouterClient.SaveCommand, Assert.Single(router.Commands));
                Assert.Equal(LiveClients, router.Saved);
                Assert.True(ApplyJournal.HasPending(journal));
                Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
                router.Reads.Clear();
                await PressPlanAsync("CheckPlanButton");
                Assert.Contains("/ci/startup-config.txt", router.Reads);
                Assert.Contains("/rci/show/running-config", router.Reads);
                Assert.Equal(RouterClient.SaveCommand, Assert.Single(router.Commands));
                Assert.Single(list.Items);
                if (mode == "changed-after-save")
                {
                    Assert.True(ApplyJournal.HasPending(journal));
                    Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
                    return;
                }
                Assert.False(ApplyJournal.HasPending(journal));
                Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
                await PressPlanAsync("ApplyPlanButton");
                Assert.Single(Directory.GetFiles(path + ".backups"));
            }
            Assert.Equal([RouterClient.SaveCommand, NewRoute, RouterClient.SaveCommand], router.Commands);
            Assert.Contains("/ci/startup-config.txt", router.Reads);
            Assert.Contains("/rci/show/running-config", router.Reads);
            Assert.Equal(LiveClients + "\n" + NewRoute, router.Saved);
            Assert.Equal(router.Saved, router.Running);
            Assert.Empty(list.Items);
            Assert.False(ApplyJournal.HasPending(journal));
        }
        finally { window.Close(); folder.Delete(true); }
    }

    private sealed class ClientSaveDevice(string backupFolder, string? mode = null) : HttpMessageHandler
    {
        internal string Running = LiveClients, Saved = SavedClients;
        internal readonly List<string> Reads = [], FreshReads = [], Commands = [];

        internal sealed class FreshConnection(ClientSaveDevice router) : DelegatingHandler(router)
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                ((ClientSaveDevice)InnerHandler!).FreshReads.Add(request.RequestUri!.AbsolutePath);
                return base.SendAsync(request, token);
            }

            // The main connection owns the simulated device.
            protected override void Dispose(bool disposing) { }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                Reads.Add(path);
                if (mode == "changed-before-plan" && Commands.Count == 1 && path == "/rci/show/running-config" &&
                    Reads.Count(p => p == path) == 2) Running += "\nhostname changed";
                return path switch
                {
                    "/auth" => new(HttpStatusCode.OK),
                    "/ci/startup-config.txt" => new(HttpStatusCode.OK) { Content = new StringContent(Saved) },
                    "/rci/show/running-config" => Reply(new { message = Running.Split('\n') }),
                    "/rci/show/last-change" => Reply(new Dictionary<string, object>
                    {
                        ["fail-safe"] = new Dictionary<string, object>
                        {
                            ["action"] = "", ["time-left"] = 0, ["unsaved"] = false,
                            ["blocked"] = false, ["rollback"] = false
                        }
                    }),
                    _ => throw new InvalidOperationException("Unexpected read.")
                };
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/rci/", path);
            using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
            var command = Assert.Single(body!.RootElement.EnumerateObject());
            Assert.Equal("parse", command.Name);
            Commands.Add(command.Value.GetString()!);
            if (Commands.Count == 1)
            {
                Assert.Equal(RouterClient.SaveCommand, Commands[0]);
                if (request.RequestUri.Scheme == Uri.UriSchemeHttps)
                    Assert.Contains("/rci/show/running-config", FreshReads);
                Assert.Contains("/ci/startup-config.txt", Reads);
                Assert.Contains("/rci/show/running-config", Reads);
                Assert.Contains("/rci/show/last-change", Reads);
                Assert.Equal(SavedClients, File.ReadAllText(Assert.Single(Directory.GetFiles(backupFolder))));
                Saved = Running;
                if (mode == "expired-changed") Running += "\nhostname changed";
                if (mode is "expired" or "expired-changed") return new(HttpStatusCode.Unauthorized);
                if (mode == "lost-response") throw new HttpRequestException("Simulated interruption");
                if (mode == "changed-after-save") Running += "\nhostname changed";
            }
            else if (Commands.Count == 2)
            {
                Assert.True(mode is "apply" or "lost-response" or "expired");
                Assert.Equal(NewRoute, Commands[1]);
                Assert.Contains("/ci/startup-config.txt", Reads);
                Assert.Contains("/rci/show/running-config", Reads);
                Assert.Contains("/rci/show/last-change", Reads);
                Assert.Equal(LiveClients, Saved);
                Running += "\n" + NewRoute;
            }
            else
            {
                Assert.Equal(3, Commands.Count);
                Assert.Equal(RouterClient.SaveCommand, Commands[2]);
                Saved = Running;
            }
            Reads.Clear();
            return Reply(new { parse = new { status = new[] { new { status = "message" } } } });
        }

        private static HttpResponseMessage Reply(object value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
