using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class StartupUploadTests
{
    private static readonly Uri Endpoint = new("https://router.example.org:8443");
    private const string Header = """
        interface GigabitEthernet1
            rename Uplink
        !
        interface Wireguard0
            description London
            up
        !
        interface Wireguard1
            description Amsterdam
            wireguard peer demo
                endpoint 198.51.100.1:2345
                allow-ips 0.0.0.0/0
            !
            up
        !
        ip route default 192.0.2.1 Uplink
        """;
    private const string Original = Header + "\nip route 203.0.113.0/24 Wireguard0 auto reject !Работа\n";
    private const string Target = Header + "\nip route 203.0.113.0/24 Wireguard1 auto reject !Работа\n";

    private static RouteDraft Plan()
    {
        var draft = new RouteDraft(Endpoint, Original);
        Assert.Equal(1, draft.StageTunnelTransfer("Wireguard0", "Wireguard1", new(true, true),
            protection: TransferProtection.Existing, replaceStartup: true).Count);
        return draft;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_upload_checks_the_new_startup_before_reboot_and_skips_a_second_reboot(bool alreadyApplied)
    {
        var router = new Device(alreadyApplied ? "applied" : null) { RunningUsesInterfaceId = true };
        using var client = router.Connect();
        var reboot = await client.ReplaceStartupAsync(Plan(), router.Prepare, router.Uploading, default);
        Assert.Equal(!alreadyApplied, reboot);
        Assert.Equal(alreadyApplied ? new[] { "backup", "put", "uploading", "file" } :
            ["backup", "put", "uploading", "file", "reboot"], router.Events);
        Assert.True(router.ReadBack);
        Assert.True(router.CheckedFreshConnection);
    }

    [Theory]
    [InlineData("delayed")]
    [InlineData("lost-reboot")]
    public async Task Delayed_flash_or_lost_reboot_response_never_repeats_a_write(string fault)
    {
        var router = new Device(fault);
        using var client = router.Connect();
        var operation = client.ReplaceStartupAsync(Plan(), router.Prepare, router.Uploading, default);
        if (fault == "lost-reboot") await Assert.ThrowsAsync<RouterException>(() => operation);
        else Assert.True(await operation);
        Assert.Equal(fault == "delayed" ? 3 : 2, router.UploadReads);
        Assert.Equal(["backup", "put", "uploading", "file", "reboot"], router.Events);
    }

    [Fact]
    public async Task An_ambiguous_upload_slot_stops_before_sending_the_file()
    {
        var router = new Device("duplicate");
        using var client = router.Connect();
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            client.ReplaceStartupAsync(Plan(), router.Prepare, router.Uploading, default));
        Assert.Equal(RouterError.InvalidResponse, error.Kind);
        Assert.Equal(["backup", "put"], router.Events);
    }

    [Theory]
    [InlineData("drift")]
    [InlineData("timer")]
    [InlineData("backup")]
    public async Task A_changed_snapshot_active_timer_or_failed_backup_prevents_every_post(string fault)
    {
        var router = new Device(fault);
        using var client = router.Connect();
        var error = await Record.ExceptionAsync(() =>
            client.ReplaceStartupAsync(Plan(), router.Prepare, router.Uploading, default));
        if (fault == "backup")
        {
            Assert.True(error is IOException or RouterException);
            Assert.Equal("backup", Assert.Single(router.Events));
        }
        else
        {
            Assert.Equal(fault == "timer" ? RouterError.FailSafePending : RouterError.StateMismatch,
                Assert.IsType<RouterException>(error).Kind);
            Assert.Empty(router.Events);
        }
    }

    [Theory]
    [InlineData("lost-upload")]
    [InlineData("failed-readback")]
    [InlineData("wrong-file")]
    [InlineData("replaced-again")]
    public async Task Unconfirmed_replacement_never_repeats_the_upload_or_reboots(string fault)
    {
        var router = new Device(fault);
        using var client = router.Connect();
        await Assert.ThrowsAsync<RouterException>(() =>
            client.ReplaceStartupAsync(Plan(), router.Prepare, router.Uploading, default));
        Assert.Equal(["backup", "put", "uploading", "file"], router.Events);
    }

    [Fact]
    public async Task Interrupted_upload_stays_blocked_until_the_new_startup_and_running_snapshots_agree()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "transfer.db");
        var router = new Device(null);
        using var client = router.Connect();
        try
        {
            using (var journal = new ApplyJournal(path))
            {
                journal.EnsureNoPending();
                journal.BeginMaintenance(Original, Target, null);
            }

            ApplyReview? original;
            using (var journal = new ApplyJournal(path))
            {
                original = await journal.InspectAsync(client, Original, default);
                Assert.Equal("JournalFileUnconfirmed", original!.Message);
                Assert.True(original.Blocks);
                Assert.NotNull(original.Id);
                Assert.Null(original.Commands);
                Assert.Throws<RouterException>(journal.EnsureNoPending);
            }
            Assert.True(ApplyJournal.HasPending(path));

            router.Uploaded = true;
            using (var journal = new ApplyJournal(path))
            {
                // Согласие закрыть старое состояние не распространяется на загруженный файл.
                var pending = await journal.InspectAsync(client, Target, default, original);
                Assert.Equal("JournalFilePending", pending!.Message);
                Assert.True(pending.Blocks);
                Assert.Null(pending.Id);
                Assert.Null(pending.Commands);
                Assert.Null(pending.Resume);
                Assert.Throws<RouterException>(journal.EnsureNoPending);
            }
            Assert.True(ApplyJournal.HasPending(path));

            router.Restarted = true;
            using (var journal = new ApplyJournal(path))
            {
                RouteDraft? snapshot = null;
                var applied = await journal.InspectAsync(client, Target, default, readback: result => snapshot = result);
                Assert.Equal("JournalFileApplied", applied!.Message);
                Assert.False(applied.Blocks);
                Assert.Null(snapshot!.InitialDifference);
                Assert.Single(snapshot.TunnelRoutes("Wireguard1"));
                Assert.Empty(snapshot.TunnelRoutes("Wireguard0"));
                journal.EnsureNoPending();
            }
            Assert.False(ApplyJournal.HasPending(path));
            Assert.Empty(router.Events);
        }
        finally { folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Remote_wizard_backs_up_before_upload_and_verifies_the_reboot_without_replaying_writes(
        bool denied, bool runningUsesInterfaceId)
    {
        var folder = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(folder.FullName, "router.txt");
        var path = ApplyJournal.FileFor(settings, Endpoint);
        var backups = settings + ".backups";
        string Backup() => Assert.Single(Directory.GetFiles(backups, "startup-config-*.txt"));
        var router = new Device(denied ? "duplicate" : null)
        {
            RunningUsesInterfaceId = runningUsesInterfaceId,
            BeforePut = () => Assert.Equal(Original, File.ReadAllText(Backup()))
        };
        var window = new MainWindow(settings, _ => router.Connect());
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Connect()
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Endpoint.Authority;
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
        }
        try
        {
            window.Show();
            await Connect();
            Find<Button>("VpnPageButton").Press();
            Find<Button>("VpnStartTransfer").Press();
            var choice = Find<CheckBox>("VpnUseStartup");
            Assert.True(choice.IsEffectivelyVisible && choice.IsEnabled);
            Assert.False(choice.IsChecked);
            choice.IsChecked = true;
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, limit.Token);
            Assert.Contains(backups, Find<TextBlock>("PlanSummary").Text);
            Assert.False(Directory.Exists(backups));
            Assert.Empty(router.Events);
            Find<Button>("ApplyPlanButton").Press();
            if (denied)
            {
                while (Find<SelectableTextBlock>("MaintenanceNotice").Text?.Contains(backups) != true)
                    await Task.Delay(10, limit.Token);
                Assert.True(Find<Grid>("PlanPage").IsVisible);
                Assert.False(ApplyJournal.HasPending(path));
                Assert.Equal(["put"], router.Events);
                return;
            }
            while (!Find<ScrollViewer>("RouterPage").IsVisible) await Task.Delay(10, limit.Token);
            Assert.Equal(["put", "file", "reboot"], router.Events);
            var backup = Backup();
            Assert.Equal(Original, File.ReadAllText(backup));
            Assert.Contains(backup, Find<SelectableTextBlock>("MaintenanceNotice").Text);
            Assert.True(ApplyJournal.HasPending(path));

            using (var client = router.Connect())
            using (var journal = new ApplyJournal(path))
            {
                var pending = await journal.InspectAsync(client, Target, default);
                Assert.Equal("JournalFilePending", pending!.Message);
                Assert.True(pending.Blocks);
            }
            router.Restarted = true;
            await Connect();
            Assert.False(ApplyJournal.HasPending(path));
            Assert.Equal(backup, Backup());
            Assert.Equal(["put", "file", "reboot"], router.Events);
            Find<Button>("UpdatesPageButton").Press();
            Assert.True(Find<Button>("CheckFirmware").IsEffectivelyVisible);
            Assert.True(Find<Button>("CheckFirmware").IsEnabled);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    private sealed class Device(string? fault)
    {
        internal readonly List<string> Events = [];
        internal int UploadReads { get; private set; }
        internal bool ReadBack => UploadReads > 0;
        internal bool CheckedFreshConnection { get; private set; }
        internal Action? BeforePut { get; init; }
        internal bool RunningUsesInterfaceId { get; init; }
        internal bool Uploaded { get; set; }
        internal bool Restarted { get; set; }
        private string Running => fault == "drift" ? Original + "hostname changed" :
            Uploaded && (Restarted || fault == "applied") ? Target : Original;

        internal RouterClient Connect() => new(Endpoint, new Connection(this, false),
            freshConnection: () => new RouterClient(Endpoint, new Connection(this, true))) { RemoteManagement = true };

        internal void Prepare(string original)
        {
            Assert.Empty(Events);
            Assert.Equal(Original, original);
            Events.Add("backup");
            if (fault == "backup") throw new IOException("Cannot create backup.");
        }

        internal void Uploading(string originalRunning, string target)
        {
            Assert.Equal(RunningConfig, originalRunning);
            Assert.Equal(Target, target);
            Events.Add("uploading");
        }

        private string RunningConfig => (RunningUsesInterfaceId
            ? Running.Replace("192.0.2.1 Uplink", "192.0.2.1 GigabitEthernet1") : Running).ReplaceLineEndings("\n");

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        private HttpResponseMessage Read(string path, bool fresh)
        {
            switch (path)
            {
                case "/auth": return new(HttpStatusCode.OK);
                case "/ci/startup-config.txt":
                    if (Uploaded && fault == "failed-readback") return new(HttpStatusCode.ServiceUnavailable);
                    if (Uploaded) UploadReads++;
                    if (fault == "replaced-again" && UploadReads > 1)
                        return new(HttpStatusCode.OK) { Content = new StringContent(Target + "hostname changed") };
                    var changed = Uploaded && fault != "wrong-file" && !(fault == "delayed" && UploadReads == 1);
                    return new(HttpStatusCode.OK) { Content = new StringContent(changed ? Target : Original) };
                case "/rci/show/running-config":
                    if (fresh && !Uploaded) CheckedFreshConnection = true;
                    return Json(new { message = RunningConfig.Split('\n') });
                case "/rci/show/last-change":
                    return Json(new Dictionary<string, object>
                    {
                        ["fail-safe"] = new Dictionary<string, object>
                        {
                            ["action"] = "reboot", ["time-left"] = fault == "timer" ? 140 : 0,
                            ["unsaved"] = fault == "timer", ["blocked"] = false, ["rollback"] = false
                        }
                    });
                case "/rci/show/interface":
                    return Json(new Dictionary<string, object> { ["Wireguard1"] = new { id = "Wireguard1", type = "Wireguard", state = "up",
                        connected = "yes", link = "up", wireguard = new { status = "up",
                            peer = new[] { new { online = true, via = "ISP" } } } } });
                case "/rci/show/ip/route":
                    return Json(new[] { new { destination = "203.0.113.0/24", @interface = Running == Target ? "Wireguard1" : "Wireguard0" } });
                default: throw new InvalidOperationException(path);
            }
        }

        private async Task<HttpResponseMessage> Post(string path, HttpContent body, CancellationToken token)
        {
            if (path == "/fui/")
            {
                Events.Add("file");
                var form = Assert.IsType<MultipartFormDataContent>(body);
                Assert.Equal("multipart/form-data", form.Headers.ContentType!.MediaType);
                var fields = form.ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
                Assert.Equal(2, fields.Count);
                Assert.Equal("52633", await fields["port"].ReadAsStringAsync(token));
                var file = fields["Filedata"];
                Assert.Equal("startup-config.txt", file.Headers.ContentDisposition!.FileName!.Trim('"'));
                Assert.Equal(Encoding.UTF8.GetBytes(Target), await file.ReadAsByteArrayAsync(token));
                if (fault == "lost-upload") return new(HttpStatusCode.BadGateway);
                Uploaded = true;
                return new(HttpStatusCode.OK) { Content = new StringContent("") };
            }
            Assert.Equal("/rci/", path);
            Assert.Equal("application/json", body.Headers.ContentType!.MediaType);
            using var data = await body.ReadFromJsonAsync<JsonDocument>(token);
            var command = Assert.Single(data!.RootElement.EnumerateObject());
            if (command.Name == "put")
            {
                BeforePut?.Invoke();
                Events.Add("put");
                Assert.Equal("flash:startup-config", command.Value.GetProperty("filename").GetString());
                Assert.Equal(Encoding.UTF8.GetByteCount(Target), command.Value.GetProperty("size").GetInt32());
                if (fault == "duplicate") return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"put":{"port":{"direction":"in","port":12,"port":52633},"continued":true}}""")
                };
                return Json(new { put = new { port = new { direction = "in", port = "52633" }, continued = true } });
            }
            Events.Add("reboot");
            Assert.True(ReadBack);
            Assert.Equal("system", command.Name);
            var reboot = Assert.Single(command.Value.EnumerateObject());
            Assert.Equal("reboot", reboot.Name);
            Assert.Empty(reboot.Value.EnumerateObject());
            if (fault == "lost-reboot") return new(HttpStatusCode.BadGateway);
            return Json(new { system = new { reboot = new { status = new[] { new { status = "message" } } } } });
        }

        private sealed class Connection(Device router, bool fresh) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Assert.Equal(Endpoint.GetLeftPart(UriPartial.Authority), request.RequestUri!.GetLeftPart(UriPartial.Authority));
                var path = request.RequestUri.PathAndQuery;
                if (request.Method == HttpMethod.Get) return Task.FromResult(router.Read(path, fresh));
                Assert.Equal(HttpMethod.Post, request.Method);
                return router.Post(path, request.Content!, token);
            }
        }
    }
}
