using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KeeneticManager.Tests;

public class RemoteTunnelSwitchTests
{
    private static readonly Uri Address = new("https://office.example.org");
    private const string Original = "interface GigabitEthernet1\n    rename Uplink\n    up\n!\n" +
        "interface Wireguard0\n    ip global 1\n    down\n!\n" +
        "ip policy Guest\n    permit global Uplink\n    no permit global Wireguard0\nexit";
    private const string Enable = "interface Wireguard0 up";
    private const string Disable = "interface Wireguard0 down";
    private const string Save = "system configuration save";

    [AvaloniaTheory]
    [InlineData("lost-reply", true)]
    [InlineData("lost-reply", false)]
    [InlineData("slow-verification", true)]
    [InlineData("malformed", true)]
    [InlineData("delayed", true)]
    [InlineData("changed", true)]
    [InlineData("unauthorized", true)]
    public async Task Switch_verifies_an_uncertain_save_without_replaying_or_claiming_a_timer(string fault, bool enable)
    {
        var folder = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(settings + ".language", "ru");
        var path = ApplyJournal.FileFor(settings, Address);
        var device = new Device(fault, enable);
        var window = new MainWindow(settings, address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Assert.Equal($"Keenetic Manager {AppRelease.DisplayVersion}", window.Title);
            Assert.DoesNotContain("+", window.Title);
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("VpnPageButton").Press();
            window.TunnelCard("Wireguard0").Toggle.Press();
            Assert.Empty(device.Commands);
            Find<Button>("ApplyPlanButton").Press();
            while (!Find<Button>("RouterPageButton").IsEnabled) await Task.Delay(10, limit.Token);
            Assert.Equal([enable ? Enable : Disable, Save], device.Commands);
            var summary = Find<TextBlock>("PlanSummary").Text;
            Assert.DoesNotContain("Fail-safe", summary);
            var notice = Find<TextBlock>("JournalNotice");
            if (fault == "unauthorized")
            {
                Assert.False(Find<Button>("VpnPageButton").IsEnabled);
                Assert.True(Find<Button>("PlanPageButton").IsEnabled);
                Assert.True(Find<Button>("PlanReconnect").IsVisible);
                Assert.True(ApplyJournal.HasPending(path));
                return;
            }
            Assert.False(Find<Button>("PlanReconnect").IsVisible);
            if (fault is "delayed" or "changed")
            {
                Assert.True(ApplyJournal.HasPending(path));
                Assert.Contains("Сохранение не подтверждено", notice.Text);
                Assert.DoesNotContain("Guest", notice.Text);
                Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
                if (fault == "changed")
                {
                    Assert.Contains("hostname", notice.Text);
                    Assert.DoesNotContain("private-value", notice.Text);
                    return;
                }
                Assert.Contains("Роутер не ответил вовремя", summary);
                Assert.Contains("interface Wireguard", notice.Text);
                device.CompleteSave();
                Find<Button>("JournalRefresh").Press();
                while (!Find<Button>("RefreshRouter").IsEnabled) await Task.Delay(10, limit.Token);
                Find<Button>("VpnPageButton").Press();
            }
            Assert.Contains("сохранение подтверждено", notice.Text);
            Assert.True(Find<ScrollViewer>("VpnPage").IsVisible);
            Assert.Equal(enable, window.TunnelCard("Wireguard0").Tunnel.Enabled);
            Assert.False(ApplyJournal.HasPending(path));
            Assert.Equal(1, device.Logins);
            Assert.Equal([enable ? Enable : Disable, Save], device.Commands);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task Switch_from_a_previous_build_only_closes_after_both_snapshots_confirm_the_target()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "switch.db");
            var draft = new RouteDraft(Address, Original);
            Assert.True(draft.StageTunnelState("Wireguard0", true));
            var device = new Device("delayed");
            using var client = new RouterClient(Address, device) { RemoteManagement = true };
            await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(path, client, draft, _ => { }, default));
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var legacy = db.CreateCommand();
                legacy.CommandText = "UPDATE pending SET steps='' WHERE slot=1 AND saving IS NOT NULL";
                Assert.Equal(1, legacy.ExecuteNonQuery());
            }
            using var journal = new ApplyJournal(path);
            var review = await journal.InspectAsync(client, Original, default);
            Assert.Equal("JournalSaveUnconfirmed", review!.Message);
            Assert.True(review.Blocks);
            Assert.Null(review.Tunnel);
            Assert.Null(review.Commands);
            Assert.Equal("interface Wireguard › up", review.Difference?.After?.Command);
            device.CompleteSave();
            var updated = await client.RefreshStartupConfigurationAsync();
            Assert.Equal("JournalSaved", (await journal.InspectAsync(client, updated, default))!.Message);
            Assert.Null(await journal.InspectAsync(client, updated, default));
            Assert.Equal([Enable, Save], device.Commands);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Remote_switch_gives_each_snapshot_its_own_timeout()
    {
        var device = new Device("slow-reads");
        using var client = new RouterClient(Address, device, TimeSpan.FromMilliseconds(850)) { RemoteManagement = true };
        var draft = new RouteDraft(Address, Original);
        Assert.True(draft.StageTunnelState("Wireguard0", true));
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(Original.Replace("    down", "    up"), saved);
        Assert.Equal([Enable, Save], device.Commands);
    }

    private sealed class Device(string fault, bool enable = true) : HttpMessageHandler
    {
        private string saved = enable ? Original : Original.Replace("    down", "    up");
        private string running = enable ? Original : Original.Replace("    down", "    up");
        private bool timedOut;
        internal int Logins { get; private set; }
        internal List<string> Commands { get; } = [];
        internal void CompleteSave() => saved = running;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (fault == "slow-reads" && request.Method == HttpMethod.Get)
                await Task.Delay(500, token);
            switch (path)
            {
                case "/auth":
                    Logins++;
                    return new(HttpStatusCode.OK);
                case "/rci/show/interface":
                    return new(HttpStatusCode.NotFound);
                case "/ci/startup-config.txt":
                    return new(HttpStatusCode.OK) { Content = new StringContent(saved) };
                case "/rci/show/running-config":
                    if (fault == "slow-verification" && Commands.Contains(Save) && !timedOut)
                    {
                        timedOut = true;
                        throw new TaskCanceledException();
                    }
                    var live = running.Replace("permit global Uplink", "permit global GigabitEthernet1");
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = live.Split('\n') }) };
            }
            Assert.Equal("/rci/", path);
            using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
            var command = body!.RootElement.GetProperty("parse").GetString()!;
            Commands.Add(command);
            if (command == Save)
            {
                if (fault == "delayed") throw new TaskCanceledException();
                if (fault == "unauthorized") return new(HttpStatusCode.Unauthorized);
                CompleteSave();
                if (fault == "lost-reply") throw new HttpRequestException();
                if (fault == "malformed") return new(HttpStatusCode.OK) { Content = new StringContent("{") };
                if (fault == "changed") running += "\nhostname private-value";
            }
            else
            {
                Assert.Equal(enable ? Enable : Disable, command);
                running = enable ? Original.Replace("    down", "    up") : Original;
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } }) };
        }
    }
}
