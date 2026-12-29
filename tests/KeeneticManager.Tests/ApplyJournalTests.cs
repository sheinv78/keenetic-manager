using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class ApplyJournalTests : IDisposable
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private const string Empty = "interface ISP\nexit\ninterface Wireguard1\n    private-key DummyKeyOnly\nexit";
    private const string Prefix = "192.0.2.128/30";
    private const string Old = "ip route " + Prefix + " ISP auto !Example";
    private const string New = "ip route " + Prefix + " Wireguard1 auto !Example";
    private const string Baseline = Empty + "\n" + Old;
    private const string Target = Empty + "\n" + New;
    private const string Save = "system configuration save";
    private const string RemoveNew = "no ip route " + Prefix + " Wireguard1";
    private const string RemoveOld = "no ip route " + Prefix + " ISP";
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    private string Settings => Path.Combine(folder.FullName, "router.txt");
    private string FileName => ApplyJournal.FileFor(Settings, Address);
    public void Dispose() => folder.Delete(true);

    private static RouteDraft Plan()
    {
        var draft = new RouteDraft(Address, Baseline);
        Assert.True(draft.Stage([draft.Report.Routes.Single()], "Wireguard1"));
        return draft;
    }

    private void Interrupt(bool saving = false)
    {
        using var journal = new ApplyJournal(FileName);
        journal.Begin(Plan());
        if (saving) journal.Saving(Target);
    }

    [Theory]
    [InlineData(Baseline, "JournalOriginal")]
    [InlineData(Target, "JournalSaved")]
    [InlineData(Target + "\nhostname other", "JournalExternal")]
    public async Task Restart_classifies_matching_snapshots_without_writes(string state, string expected)
    {
        Interrupt(true);
        using var journal = new ApplyJournal(FileName);
        var device = new Device(state) { Saved = state };
        using var client = new RouterClient(Address, device);
        var review = await journal.InspectAsync(client, state, default);
        Assert.Equal(expected, review!.Message);
        if (expected == "JournalExternal")
        {
            Assert.True(review.Blocks);
            Assert.Equal("JournalClosed", (await journal.InspectAsync(client, state, default, review))!.Message);
        }
        Assert.Null(await journal.InspectAsync(client, state, default));
        Assert.Empty(device.Commands);
    }

    [Fact]
    public async Task Reconnect_recognizes_an_applied_plan_when_tunnel_address_notation_differs()
    {
        var saved = Target.Replace("    private-key", "    ip address 10.77.0.9 255.255.255.255\n    private-key");
        var running = saved.Replace("10.77.0.9 255.255.255.255", "10.77.0.9/32");
        var draft = new RouteDraft(Address, saved.Replace(New, Old));
        Assert.True(draft.Stage([draft.Report.Routes.Single()], "Wireguard1"));
        using (var pending = new ApplyJournal(FileName))
        {
            pending.Begin(draft);
            pending.Saving(running);
        }
        var device = new Device(running) { Saved = saved };
        using var client = new RouterClient(Address, device);
        using var journal = new ApplyJournal(FileName);
        Assert.Equal("JournalSaved", (await journal.InspectAsync(client, saved, default))!.Message);
        Assert.Empty(device.Commands);
    }

    [Fact]
    public async Task A_lost_save_reply_is_verified_on_reconnect_without_replaying_the_command()
    {
        var device = new Device(Baseline) { LoseSaveReply = true };
        using var client = new RouterClient(Address, device);
        await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(FileName, client, Plan(), _ => { }, default));
        Assert.Equal(Target, device.Saved);
        using var journal = new ApplyJournal(FileName);
        Assert.Equal("JournalSaved", (await journal.InspectAsync(client, device.Saved, default))!.Message);
        Assert.Equal([RemoveOld, New, Save], device.Commands);
    }

    [Theory]
    [InlineData(Empty)]
    [InlineData(Target)]
    public async Task Only_the_verified_prefix_is_reversed_after_explicit_confirmation(string running)
    {
        Interrupt();
        using var journal = new ApplyJournal(FileName);
        var device = new Device(running);
        using var client = new RouterClient(Address, device);
        var preview = await journal.InspectAsync(client, Baseline, default);
        Assert.Equal("JournalRollback", preview!.Message);
        Assert.Equal(running == Empty ? new[] { Old } : [RemoveNew, Old], preview.Commands);
        Assert.Empty(device.Commands);
        var verified = new List<int>();
        var result = await journal.InspectAsync(client, Baseline, default, preview, verified.Add);
        Assert.Equal("JournalOriginal", result!.Message);
        Assert.Equal(Enumerable.Range(1, device.Commands.Count), verified);
        Assert.Equal(preview.Commands, device.Commands);
        Assert.Equal(Baseline, device.Running);
        Assert.Equal(Baseline, device.Saved);
        Assert.Null(await journal.InspectAsync(client, Baseline, default));
    }

    [Theory]
    [InlineData(Target + "\nhostname changed")]
    [InlineData(Target + "\nip route 203.0.113.0/24 ISP")]
    [InlineData(Baseline + "\n" + New)]
    public async Task Unrelated_drift_or_out_of_order_changes_block_rollback(string changed)
    {
        Interrupt();
        using var journal = new ApplyJournal(FileName);
        var device = new Device(Target);
        using var client = new RouterClient(Address, device);
        var preview = await journal.InspectAsync(client, Baseline, default);
        device.Running = changed;
        var result = await journal.InspectAsync(client, Baseline, default, preview);
        Assert.Equal("JournalConflict", result!.Message);
        Assert.Null(result.Commands);
        Assert.Empty(device.Commands);
    }

    [Fact]
    public async Task A_save_in_progress_cannot_be_mistaken_for_an_interrupted_route_change()
    {
        Interrupt(true);
        using var journal = new ApplyJournal(FileName);
        var device = new Device(Target);
        using var client = new RouterClient(Address, device);
        var review = await journal.InspectAsync(client, Baseline, default);
        Assert.Equal("JournalConflict", review!.Message);
        Assert.Null(review.Commands);
        device.Saved = Target;
        Assert.Equal("JournalSaved", (await journal.InspectAsync(client, Target, default))!.Message);
        Assert.Empty(device.Commands);
    }

    [Fact]
    public async Task A_stale_startup_snapshot_cannot_clear_the_journal()
    {
        Interrupt();
        using var journal = new ApplyJournal(FileName);
        var device = new Device(Baseline) { Saved = Target };
        using var client = new RouterClient(Address, device);
        var review = await journal.InspectAsync(client, Baseline, default);
        Assert.Equal("JournalReadFailed", review!.Message);
        Assert.Equal(RouterError.StateMismatch, review.ReadError);
        Assert.True(review.Blocks);
        device.Saved = Baseline;
        Assert.Equal("JournalOriginal", (await journal.InspectAsync(client, Baseline, default))!.Message);
        Assert.Empty(device.Commands);
    }

    [Fact]
    public void Ambiguous_removal_is_never_offered_even_for_a_matching_step_hash()
    {
        var duplicate = "\nip route " + Prefix + " Wireguard1 auto !Other";
        var hashes = RouterClient.RouteStepHashes(Plan()).ToArray();
        Assert.Null(RouterClient.PreviewInterruptedRoutes(Baseline + duplicate, Target + duplicate, hashes));
    }

    [Fact]
    public async Task A_second_writer_cannot_replace_an_unresolved_operation()
    {
        Interrupt();
        var device = new Device(Empty);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(FileName, client, Plan(), _ => { }, default));
        Assert.Equal(RouterError.JournalUnavailable, error.Kind);
        using var journal = new ApplyJournal(FileName);
        Assert.Equal("JournalRollback", (await journal.InspectAsync(client, Baseline, default))!.Message);
        Assert.Empty(device.Commands);
    }

    [Fact]
    public void Journal_is_exclusive_private_and_does_not_store_commands_or_configuration()
    {
        Interrupt(true);
        Assert.NotEqual(FileName, ApplyJournal.FileFor(Settings, new Uri("http://192.0.2.2")));
        using (var locked = new ApplyJournal(FileName))
            Assert.Throws<SqliteException>(() => new ApplyJournal(FileName));
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(FileName)!))
        {
            var bytes = File.ReadAllBytes(file);
            foreach (var value in new[] { "DummyKeyOnly", Prefix, "Wireguard1", "Example", "ip route", Address.Host })
                Assert.False(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)) >= 0);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public void Newer_schemas_are_never_overwritten()
    {
        Interrupt();
        using (var connection = new SqliteConnection($"Data Source={FileName};Pooling=False"))
        {
            connection.Open();
            using var update = connection.CreateCommand();
            update.CommandText = "PRAGMA user_version=2";
            update.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() => new ApplyJournal(FileName));
    }

    [AvaloniaFact]
    public async Task Login_shows_local_pending_notice_only_for_the_saved_address_without_contacting_the_router()
    {
        Interrupt();
        File.WriteAllText(Settings, Address.ToString());
        File.WriteAllText(Settings + ".language", "ru");
        int clients = 0;
        var window = new MainWindow(Settings, uri =>
        {
            clients++;
            return new RouterClient(uri, new Device(Target));
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            var notice = window.FindControl<TextBlock>("JournalPendingNotice")!;
            var address = window.FindControl<TextBox>("Address")!;
            while (!notice.IsVisible) await Task.Delay(10, deadline.Token);
            Assert.Contains("незавершённая операция", notice.Text);
            Assert.Contains("warning", notice.Classes);
            Assert.False(window.FindControl<Button>("JournalConfirm")!.IsVisible);
            address.Text = "http://192.0.2.2";
            while (notice.IsVisible) await Task.Delay(10, deadline.Token);
            Assert.Equal(0, clients);
            Assert.True(ApplyJournal.HasPending(FileName));
            Assert.False(File.Exists(ApplyJournal.FileFor(Settings, new Uri(address.Text))));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reopening_the_app_shows_a_preview_and_waits_for_confirmation(bool keepOpen)
    {
        Interrupt();
        File.WriteAllText(Settings + ".language", "ru");
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new Device(Target) { PauseBeforeRestore = resume.Task };
        var window = new MainWindow(Settings, uri => new RouterClient(uri, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "test-only";
            Click("ConnectButton");
            while (!Find<Button>("JournalOpen").IsVisible) await Task.Delay(10, deadline.Token);
            Click("JournalOpen");
            Assert.True(Find<Grid>("PlanPage").IsVisible);
            Assert.False(Find<Button>("JournalOpen").IsVisible);
            Assert.Contains(RemoveNew, Find<TextBox>("JournalCommands").Text);
            Assert.False(Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.Empty(device.Commands);
            Click("JournalConfirm");
            var bar = Find<ProgressBar>("ReadProgress");
            Assert.True(bar.IsVisible);
            Assert.False(Find<Button>("JournalConfirm").IsEnabled);
            Assert.False(Find<TextBlock>("JournalNotice").IsVisible);
            Assert.Contains("Идёт возврат маршрутов", Find<TextBlock>("PlanSummary").Text);
            while (bar.Value != 50) await Task.Delay(10, deadline.Token);
            Assert.Contains("1 из 2", Find<TextBlock>("Footer").Text);
            window.Close();
            Assert.True(window.IsVisible);
            Assert.True(Find<Grid>("CloseAfterPlan").IsVisible);
            if (keepOpen)
            {
                Click("KeepWindowOpen");
                Assert.False(Find<Grid>("CloseAfterPlan").IsVisible);
            }
            resume.SetResult();
            while (Find<Button>("JournalConfirm").IsVisible) await Task.Delay(10, deadline.Token);
            Assert.Equal(keepOpen, window.IsVisible);
            Assert.False(bar.IsVisible);
            Assert.Contains("Исходные настройки", Find<TextBlock>("JournalNotice").Text);
            Assert.Equal([RemoveNew, Old], device.Commands);
            Assert.Equal(Baseline, device.Running);
        }
        finally { resume.TrySetResult(); if (window.IsVisible) window.Close(); }
    }

    private sealed class Device(string running) : HttpMessageHandler
    {
        public string Saved { get; set; } = Baseline;
        public string Running { get; set; } = running;
        public List<string> Commands { get; } = [];
        public bool LoseSaveReply { get; init; }
        public Task? PauseBeforeRestore { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt": response.Content = new StringContent(Saved); break;
                case "/rci/show/running-config": response.Content = JsonContent.Create(new { message = Running.Split('\n') }); break;
                case "/rci/":
                    using (var doc = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = doc!.RootElement.GetProperty("parse").GetString()!;
                        Commands.Add(command);
                        switch (command)
                        {
                            case RemoveNew when Running == Target:
                            case RemoveOld when Running == Baseline: Running = Empty; break;
                            case Old when Running == Empty:
                                if (PauseBeforeRestore != null) await PauseBeforeRestore.WaitAsync(token);
                                Running = Baseline;
                                break;
                            case New when Running == Empty: Running = Target; break;
                            case Save:
                                Saved = Running;
                                if (LoseSaveReply) throw new HttpRequestException();
                                break;
                            default: Assert.Fail("Unexpected route command."); break;
                        }
                    }
                    response.Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } });
                    break;
                default: Assert.Fail("Unexpected request."); break;
            }
            return response;
        }
    }
}
