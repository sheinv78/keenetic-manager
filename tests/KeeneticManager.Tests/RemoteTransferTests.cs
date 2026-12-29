using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;
using static KeeneticManager.Core.Router.RouterClient;

namespace KeeneticManager.Tests;

public sealed class RemoteTransferTests : IDisposable
{
    private static readonly Uri Endpoint = new("https://router.example.org:8443");
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    private string Journal => Path.Combine(folder.FullName, "transfer.db");
    public void Dispose() => folder.Delete(true);

    private const string Header = """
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
        """;
    private const string Old = "ip route 203.0.113.0/24 Wireguard0 auto !Work";
    private const string Target = "ip route 203.0.113.0/24 Wireguard1 auto !Work";
    private const string RemoveOld = "no ip route 203.0.113.0/24 Wireguard0";
    private const string RemoveTarget = "no ip route 203.0.113.0/24 Wireguard1";
    private const string Save = "system configuration save";
    private const string Initial = Header + "\n" + Old;
    private const string Final = Header + "\n" + Target;

    private static async Task<RouteDraft> Plan(RouterClient client)
    {
        var plan = new RouteDraft(Endpoint, Initial);
        var mode = await client.PlanTransferProtectionAsync(default);
        Assert.Equal(1, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", new(true, true), protection: mode).Count);
        return plan;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_transfer_arms_before_the_first_route_checks_a_new_connection_and_preserves_timer_settings(bool enabled)
    {
        var router = new Device { Enabled = enabled };
        using var client = router.Connect();
        var plan = await Plan(client);
        Assert.Empty(router.Commands);
        Assert.Equal(Final, await ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        Assert.Equal(enabled, router.Enabled);
        Assert.Equal(0, router.Remaining);
        Assert.Equal(new[] { Initial, Final }, router.FreshSnapshots);
        string[] guarded = [Save, Target, RemoveOld, Save, CommitTimer];
        Assert.Equal(enabled ? guarded : [EnableTimer, .. guarded, DisableTimer], router.Commands);
        Assert.Equal(router.Running, router.Saved);
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("pending")]
    [InlineData("rollback")]
    public async Task Unknown_or_busy_timer_cannot_be_taken_over(string fault)
    {
        var router = new Device(fault);
        using var client = router.Connect();
        await Assert.ThrowsAsync<RouterException>(() => Plan(client));
        Assert.Empty(router.Commands);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(299)]
    public async Task Inconsistent_timer_fields_cannot_start_a_plan(int seconds)
    {
        var router = new Device("inconsistent") { Enabled = true, Remaining = seconds };
        using var client = router.Connect();
        var error = await Assert.ThrowsAsync<RouterException>(() => Plan(client));
        Assert.Equal(RouterError.FailSafeUnavailable, error.Kind);
        Assert.Equal("/rci/show/last-change", Assert.Single(router.Reads));
        Assert.Empty(router.Commands);
    }

    [Fact]
    public async Task Stale_preview_and_missing_protection_cannot_silently_run_an_unprotected_remote_plan()
    {
        var router = new Device();
        using var client = router.Connect();
        var plan = await Plan(client);
        router.Enabled = true;
        await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        plan.Undo(0);
        Assert.Equal(1, plan.StageTunnelTransfer("Wireguard0", "Wireguard1", new(true, true)).Count);
        await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        Assert.Empty(router.Commands);
        Assert.True(router.Enabled);
    }

    [Fact]
    public void Remote_running_config_gets_extra_time_only_with_default_limits()
    {
        using var regular = new Device().Connect();
        regular.RemoteManagement = false;
        Assert.Equal(TimeSpan.FromSeconds(30), regular.RunningTimeout);
        regular.RemoteManagement = true;
        Assert.Equal(TimeSpan.FromSeconds(60), regular.RunningTimeout);
        using var custom = new Device { Timeout = TimeSpan.FromSeconds(2) }.Connect();
        Assert.Equal(TimeSpan.FromSeconds(2), custom.RunningTimeout);
    }

    [Fact]
    public async Task Remote_check_reads_the_transfer_inputs_but_never_arms_the_timer_or_changes_routes()
    {
        var router = new Device { Enabled = true };
        using var client = router.Connect();
        var plan = await Plan(client);
        router.Reads.Clear();
        await client.CheckPlanSnapshotAsync(plan, default);
        Assert.Equal(["/ci/startup-config.txt", "/rci/show/running-config", "/rci/show/ip/route",
            "/rci/show/interface", "/rci/show/last-change"], router.Reads);
        Assert.Empty(router.Commands);
        Assert.False(ApplyJournal.HasPending(Journal));
        router.Remaining = 60;
        var error = await Assert.ThrowsAsync<RouterException>(() => client.CheckPlanSnapshotAsync(plan, default));
        Assert.Equal(RouterError.FailSafePending, error.Kind);
        Assert.Equal(PlanRead.FailSafe, error.ReadStep);
        Assert.Empty(router.Commands);
        Assert.Equal(60, router.Remaining);
    }

    [AvaloniaTheory]
    [InlineData("startup-dns", "startup-config", "DNS не нашёл")]
    [InlineData("running-timeout", "running-config", "не ответил вовремя")]
    [InlineData("table-denied", "маршрутов IPv4", "HTTP 403")]
    [InlineData("interface-error", "туннеля назначения", "HTTP 502")]
    [InlineData("fresh-timeout", "Новое соединение HTTPS", "не ответил вовремя")]
    public async Task Remote_preflight_identifies_the_actual_read_and_preserves_a_recheckable_plan(
        string fault, string step, string reason)
    {
        var router = new Device { Enabled = true };
        var settings = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(settings + ".language", "ru");
        var window = new MainWindow(settings, _ => router.Connect());
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Endpoint.Authority;
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("VpnPageButton").Press();
            Find<Button>("VpnStartTransfer").Press();
            Assert.Equal(128, Find<ComboBox>("VpnBatchSize").SelectedItem);
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, limit.Token);
            router.ReadFailure = fault;
            var apply = Find<Button>("ApplyPlanButton");
            apply.Press();
            while (!apply.IsEnabled) await Task.Delay(10, limit.Token);
            var summary = Find<TextBlock>("PlanSummary");
            Assert.Contains(step, summary.Text);
            Assert.Contains(reason, summary.Text);
            Assert.Contains("не отправлялись", summary.Text);
            Assert.DoesNotContain("private-value", summary.Text);
            Assert.DoesNotContain("восстановлены", summary.Text);
            if (fault == "fresh-timeout") Assert.Equal("/rci/show/running-config", router.Reads[^1]);
            Assert.False(ApplyJournal.HasPending(ApplyJournal.FileFor(settings, Endpoint)));
            router.ReadFailure = null;
            Find<Button>("CheckPlanButton").Press();
            while (!apply.IsEnabled) await Task.Delay(10, limit.Token);
            Assert.Contains("Проверены действующие маршруты IPv4", summary.Text);
            Assert.DoesNotContain(reason, summary.Text);
            Assert.Empty(router.Commands);
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task Slow_remote_transfer_gives_each_snapshot_its_own_timeout_through_commit_and_cleanup()
    {
        // Два успешных чтения занимают больше одного лимита, в том числе в новом HTTPS-сеансе.
        var router = new Device { Timeout = TimeSpan.FromMilliseconds(650), SnapshotDelay = 375 };
        using var client = router.Connect();
        var plan = await Plan(client);
        Assert.Equal(Final, await ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        Assert.Equal(new[] { EnableTimer, Save, Target, RemoveOld, Save, CommitTimer, DisableTimer }, router.Commands);
        Assert.Equal(new[] { Initial, Final }, router.FreshSnapshots);
        Assert.Equal(Final, Assert.Single(router.Committed));
        Assert.False(router.Enabled);
        Assert.False(ApplyJournal.HasPending(Journal));
    }

    [Theory]
    [InlineData("original", true, 4)]
    [InlineData("already-saved", true, 4)]
    [InlineData("timer-refreshed", true, 4)]
    [InlineData("short-timer", false, 2)]
    [InlineData("second-timeout", false, 4)]
    [InlineData("other-startup", false, 3)]
    [InlineData("other-running", false, 4)]
    [InlineData("timer-expiring", false, 4)]
    public async Task Timeout_after_final_save_rechecks_both_snapshots_once_without_replaying_writes(
        string scenario, bool success, int reads)
    {
        var router = new Device { Enabled = true, AfterSaveTimeout = scenario };
        using var client = router.Connect();
        var plan = await Plan(client);
        var apply = ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default);
        if (success)
        {
            Assert.Equal(Final, await apply);
            Assert.Equal(Final, Assert.Single(router.Committed));
            Assert.Equal(new[] { Save, Target, RemoveOld, Save, CommitTimer }, router.Commands);
        }
        else
        {
            await Assert.ThrowsAsync<RouterException>(() => apply);
            Assert.Empty(router.Committed);
            Assert.Equal(new[] { Save, Target, RemoveOld, Save }, router.Commands);
        }
        Assert.Equal(!success, ApplyJournal.HasPending(Journal));
        const string startup = "/ci/startup-config.txt", running = "/rci/show/running-config";
        var expected = new[] { (false, startup), (false, running), (true, startup), (true, running) };
        Assert.Equal(expected[..reads], router.AfterSaveReads);
    }

    [Theory]
    [InlineData("timeout-enable", "Enable")]
    [InlineData("timeout-after-enable", "CheckMode")]
    [InlineData("timeout-start", "Start")]
    public async Task Protection_timeout_reports_the_failed_step_and_never_resends_a_command(string fault, string stage)
    {
        var router = new Device(fault) { Timeout = TimeSpan.FromMilliseconds(500) };
        using var client = router.Connect();
        var plan = await Plan(client);
        var events = new List<TransferProgress>();
        await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default, events.Add));
        Assert.Equal(RouterError.Timeout, events.Last().Failure);
        Assert.Equal(stage, events.Last().Preparing.ToString());
        Assert.Equal(Initial, router.Running);
        Assert.Equal(Initial, router.Saved);
        if (fault == "timeout-after-enable")
        {
            Assert.Equal(new[] { EnableTimer, DisableTimer }, router.Commands);
            Assert.False(ApplyJournal.HasPending(Journal));
        }
        else if (fault == "timeout-start")
        {
            Assert.Equal(new[] { EnableTimer, Save, CommitTimer, DisableTimer }, router.Commands);
            Assert.Equal(Initial, Assert.Single(router.Committed));
        }
        else
        {
            Assert.Equal(EnableTimer, Assert.Single(router.Commands));
            Assert.True(ApplyJournal.HasPending(Journal));
            Assert.True(router.Enabled);
        }
    }

    [Fact]
    public async Task Lost_enable_reply_keeps_the_journal_and_never_arms_or_disables_an_unconfirmed_timer()
    {
        var router = new Device("lost-enable");
        using var client = router.Connect();
        var plan = await Plan(client);
        await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        using var journal = new ApplyJournal(Journal);
        var review = await journal.InspectAsync(client, Initial, default);
        Assert.Equal("JournalOriginal", review!.Message);
        Assert.True(review.CheckTimer);
        Assert.Equal(EnableTimer, Assert.Single(router.Commands));
    }

    [Fact]
    public async Task Delayed_timer_activation_is_observed_before_the_first_route()
    {
        var router = new Device("delayed");
        using var client = router.Connect();
        var plan = await Plan(client);
        Assert.Equal(Final, await ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        Assert.Equal(Final, Assert.Single(router.Committed));
        Assert.False(router.Enabled);
    }

    [Theory]
    [InlineData("starting")]
    [InlineData("committing")]
    [InlineData("slow-start")]
    public async Task Existing_timer_waits_for_confirmed_transitions_without_replaying_writes(string fault)
    {
        var router = new Device(fault) { Enabled = true };
        using var client = router.Connect();
        var plan = await Plan(client);
        Assert.Equal(Final, await ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        Assert.Equal(new[] { Save, Target, RemoveOld, Save, CommitTimer }, router.Commands);
        Assert.Equal(Final, Assert.Single(router.Committed));
        Assert.True(router.Enabled);
        Assert.Equal(0, router.Remaining);
        Assert.False(ApplyJournal.HasPending(Journal));
    }

    [Fact]
    public async Task Timer_that_never_confirms_cannot_start_routes_or_repeat_save()
    {
        var router = new Device("stuck") { Enabled = true, Timeout = TimeSpan.FromMilliseconds(700) };
        using var client = router.Connect();
        var plan = await Plan(client);
        var events = new List<TransferProgress>();
        await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default, events.Add));
        Assert.Equal(RouterError.Timeout, events.Last().Failure);
        Assert.Equal(ProtectionStep.CheckTimer, events.Last().Preparing);
        Assert.Equal(Save, Assert.Single(router.Commands));
        Assert.True(ApplyJournal.HasPending(Journal));
        Assert.Equal(Initial, router.Running);
        Assert.Equal(Initial, router.Saved);
    }

    [Theory]
    [InlineData("blocked-after-save", "Blocked")]
    [InlineData("rollback-after-save", "Rollback")]
    public async Task Explicit_timer_conflict_stops_the_plan_without_any_route_or_commit(string fault, string issue)
    {
        var router = new Device(fault) { Enabled = true };
        using var client = router.Connect();
        var plan = await Plan(client);
        var events = new List<TransferProgress>();
        await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default, events.Add));
        Assert.Equal(RouterError.FailSafeUnavailable, events.Last().Failure);
        Assert.Equal(ProtectionStep.CheckTimer, events.Last().Preparing);
        Assert.Equal(issue, events.Last().TimerIssue.ToString());
        Assert.Equal(Save, Assert.Single(router.Commands));
        Assert.True(ApplyJournal.HasPending(Journal));
    }

    [Fact]
    public async Task Losing_timer_after_arming_sends_no_routes_and_never_commits()
    {
        var router = new Device("timer-lost");
        using var client = router.Connect();
        var plan = await Plan(client);
        await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        Assert.Equal(new[] { EnableTimer, Save }, router.Commands);
        Assert.Equal(Initial, router.Saved);
    }

    [Fact]
    public async Task Failed_second_https_connection_only_allows_a_verified_return_to_original_rules()
    {
        var router = new Device("fresh-failed");
        using var client = router.Connect();
        var plan = await Plan(client);
        var events = new List<TransferProgress>();
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default, events.Add));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal(RouterError.RemoteCheckFailed, events.Last().Failure);
        Assert.Equal(new[] { EnableTimer, Save, Target, RemoveOld, Old, RemoveTarget, CommitTimer, DisableTimer },
            router.Commands);
        Assert.Equal(Initial, Assert.Single(router.Committed));
        Assert.Equal(Initial, router.Saved);
        Assert.False(router.Enabled);
    }

    [Fact]
    public async Task Foreign_edit_prevents_commit_and_disarming()
    {
        var router = new Device("drift");
        using var client = router.Connect();
        var plan = await Plan(client);
        await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        Assert.Equal(new[] { EnableTimer, Save, Target, RemoveOld }, router.Commands);
        Assert.Equal(Initial, router.Saved);
        Assert.True(router.Remaining > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reconnect_continues_or_reverts_only_under_the_original_active_timer(bool resume)
    {
        var router = new Device();
        using (var first = router.Connect())
        using (var writing = new ApplyJournal(Journal)) writing.Begin(await Plan(first));
        router.Enabled = true;
        router.Remaining = 42;
        router.Rules.Add(Target);
        using var client = router.Connect();
        using var journal = new ApplyJournal(Journal);
        var review = await journal.InspectAsync(client, Initial, default);
        Assert.Empty(router.Commands);
        Assert.Equal(new[] { RemoveOld, Save, CommitTimer, DisableTimer }, review!.Resume!.Commands);
        var confirmed = await journal.InspectAsync(client, Initial, default, review, resume: resume);
        Assert.Equal(resume ? "JournalSaved" : "JournalOriginal", confirmed!.Message);
        Assert.Equal(resume ? Final : Initial, router.Saved);
        Assert.Equal(KeepTimer, router.Commands.First());
        Assert.False(router.Enabled);
    }

    [Fact]
    public async Task An_unanswered_commit_in_the_original_transfer_cannot_be_submitted_again_on_reconnect()
    {
        var router = new Device("lost-commit-pending") { Enabled = true };
        using (var client = router.Connect())
        {
            var plan = await Plan(client);
            await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        }
        using var reconnect = router.Connect();
        using var journal = new ApplyJournal(Journal);
        var pending = await journal.InspectAsync(reconnect, router.Saved, default);
        Assert.Equal("JournalCommitUnconfirmed", pending!.Message);
        Assert.Null(pending.Id);
        Assert.Null(pending.Confirmation);
        Assert.Throws<RouterException>(journal.EnsureNoPending);
        Assert.Equal(new[] { Save, Target, RemoveOld, Save, CommitTimer }, router.Commands);
    }

    [Fact]
    public async Task Lost_commit_reply_never_replays_commands_or_silently_overwrites_a_persistent_setting()
    {
        var router = new Device("lost-commit");
        using var client = router.Connect();
        var plan = await Plan(client);
        await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default));
        using var journal = new ApplyJournal(Journal);
        var review = await journal.InspectAsync(client, router.Saved, default);
        Assert.Equal("JournalSaved", review!.Message);
        Assert.True(review.CheckTimer);
        Assert.Equal(Final, Assert.Single(router.Committed));
        Assert.Equal(CommitTimer, router.Commands.Last());
    }

    private async Task<(Device Router, ApplyReview Preview)> AwaitingCommit(
        bool plannedStartup = false, string? fault = null, string? path = null, bool temporary = false)
    {
        var router = new Device(fault) { Enabled = !temporary };
        using var client = router.Connect();
        using var journal = new ApplyJournal(path ?? Journal);
        journal.Begin(await Plan(client));
        journal.Saving(Final);
        router.Enabled = true;
        router.Rules[0] = Target;
        router.Remaining = 240;
        if (plannedStartup) router.ShowPlannedStartup();
        var preview = await journal.InspectAsync(client, router.Saved, default);
        Assert.Equal("JournalAwaitingCommit", preview!.Message);
        Assert.True(preview.Blocks);
        Assert.NotNull(preview.Id);
        Assert.Empty(router.Commands);
        return (router, preview);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Approved_pending_transfer_only_commits_the_timer_and_returns_verified_settings(bool plannedStartup)
    {
        var (router, preview) = await AwaitingCommit(plannedStartup);
        using var client = router.Connect();
        using var journal = new ApplyJournal(Journal);
        RouteDraft? snapshot = null;
        var result = await journal.InspectAsync(client, router.Saved, default, preview, readback: draft => snapshot = draft);
        Assert.Equal("JournalSaved", result!.Message);
        Assert.False(result.Blocks);
        Assert.Equal(Final, Assert.Single(router.FreshSnapshots));
        Assert.Equal(CommitTimer, Assert.Single(router.Commands));
        Assert.Equal(Final, Assert.Single(router.Committed));
        Assert.Equal(0, router.Remaining);
        Assert.Null(snapshot!.InitialDifference);
        Assert.True(snapshot.MatchesSnapshot(Final));
        Assert.Equal(Final, snapshot.SavedBaseline);
        journal.EnsureNoPending();
    }

    [Theory]
    [InlineData(false, 280)]
    [InlineData(false, 296)]
    [InlineData(true, 300)]
    public async Task Refreshed_countdown_after_plan_preview_allows_one_verified_commit(bool temporary, int remaining)
    {
        var (router, preview) = await AwaitingCommit(plannedStartup: true, temporary: temporary);
        router.Remaining = remaining;
        using var client = router.Connect();
        using var journal = new ApplyJournal(Journal);
        var result = await journal.InspectAsync(client, router.Saved, default, preview);
        Assert.Equal("JournalSaved", result!.Message);
        Assert.Equal(temporary, result.CheckTimer);
        Assert.Equal(CommitTimer, Assert.Single(router.Commands));
        Assert.Equal(Final, Assert.Single(router.FreshSnapshots));
        journal.EnsureNoPending();
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("short")]
    [InlineData("beyond-temporary-limit")]
    [InlineData("running")]
    [InlineData("startup")]
    [InlineData("fresh-timeout")]
    [InlineData("different-operation")]
    public async Task Pending_commit_requires_the_same_operation_settings_and_timer(string change)
    {
        var (router, preview) = await AwaitingCommit(temporary: change == "beyond-temporary-limit");
        var saved = router.Saved;
        switch (change)
        {
            case "expired": router.Remaining = 0; break;
            case "short": router.Remaining = 12; break;
            case "beyond-temporary-limit": router.Remaining = 301; break;
            case "running": router.Remaining = 296; router.Rules.Add("ip route 10.1.1.1/32 Wireguard0"); break;
            case "startup": router.Remaining = 296; router.ChangeStartup(); break;
            case "fresh-timeout": router.ReadFailure = change; break;
            case "different-operation":
                var previous = await AwaitingCommit(path: Journal + ".previous");
                Assert.NotEqual(preview.Id, previous.Preview.Id);
                preview = previous.Preview;
                break;
        }
        using var client = router.Connect();
        using var journal = new ApplyJournal(Journal);
        try
        {
            var result = await journal.InspectAsync(client, saved, default, preview);
            Assert.True(result!.Blocks);
        }
        catch (RouterException) { }
        Assert.Empty(router.Commands);
        Assert.Throws<RouterException>(journal.EnsureNoPending);
    }

    [Theory]
    [InlineData("lost-commit")]
    [InlineData("lost-commit-pending")]
    public async Task Lost_manual_commit_cannot_be_submitted_again_after_reopening_the_journal(string fault)
    {
        var (router, preview) = await AwaitingCommit(fault: fault);
        using (var client = router.Connect())
        using (var journal = new ApplyJournal(Journal))
        {
            var error = await Record.ExceptionAsync(() => journal.InspectAsync(client, router.Saved, default, preview));
            if (error != null) Assert.IsType<RouterException>(error);
            Assert.Equal(CommitTimer, Assert.Single(router.Commands));
        }
        using var reconnect = router.Connect();
        using var reopened = new ApplyJournal(Journal);
        if (fault == "lost-commit-pending")
        {
            var pending = await reopened.InspectAsync(reconnect, router.Saved, default);
            Assert.True(pending!.Blocks);
            Assert.Null(pending.Id);
            Assert.Throws<RouterException>(reopened.EnsureNoPending);
            router.ShowPlannedStartup();
            router.Remaining = 0;
        }
        var verified = await reopened.InspectAsync(reconnect, router.Saved, default);
        Assert.Equal("JournalSaved", verified!.Message);
        Assert.Equal(CommitTimer, Assert.Single(router.Commands));
        reopened.EnsureNoPending();
    }

    [AvaloniaTheory]
    [InlineData("ended", "Отсчёт Fail-safe уже остановлен")]
    [InlineData("short", "слишком мало времени")]
    [InlineData("off", "Режим Fail-safe выключен")]
    [InlineData("blocked", "о блокировке Fail-safe")]
    [InlineData("rollback", "об откате настроек")]
    [InlineData("inconsistent", "не согласуются")]
    public async Task Confirmation_explains_the_specific_timer_condition_without_sending_a_command(string issue, string text)
    {
        var settings = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(settings + ".language", "ru");
        var path = ApplyJournal.FileFor(settings, Endpoint);
        var (router, _) = await AwaitingCommit(plannedStartup: true, path: path);
        var window = new MainWindow(settings, _ => router.Connect());
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            window.Show();
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Endpoint.Authority;
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("JournalOpen").Press();
            var confirm = Find<Button>("JournalConfirm");
            Assert.True(confirm.IsEnabled && confirm.IsVisible);
            if (issue is "ended" or "off") router.Remaining = 0;
            if (issue == "off") router.Enabled = false;
            if (issue == "short") router.Remaining = 10;
            router.ReadFailure = issue;
            confirm.Press();
            while (confirm.IsVisible) await Task.Delay(10, limit.Token);
            var notice = Find<TextBlock>("JournalNotice");
            Assert.True(notice.IsVisible);
            Assert.Contains(text, notice.Text);
            Assert.Contains("Команда не отправлена", notice.Text);
            Assert.DoesNotContain("Не удалось подтвердить защиту", notice.Text);
            Assert.True(Find<Button>("JournalRefresh").IsVisible);
            Assert.Empty(router.Commands);
            Assert.True(ApplyJournal.HasPending(path));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconnect_explains_a_verified_transfer_still_awaiting_fail_safe_without_writing(bool confirmInApp)
    {
        var settings = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(settings + ".language", "ru");
        var path = ApplyJournal.FileFor(settings, Endpoint);
        var router = new Device { Enabled = true, AfterSaveTimeout = "second-timeout" };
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
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("ApplyPlanButton").Press();
            while (!Find<Button>("PlanReconnect").IsVisible) await Task.Delay(10, limit.Token);
            var message = Find<TextBlock>("PlanSummary").Text;
            Assert.Contains("проверены перед сохранением", message);
            Assert.Contains("running-config", message);
            Assert.Contains(Save, message);
            Assert.True(ApplyJournal.HasPending(path));
            Find<Button>("PlanReconnect").Press();
            router.ShowPlannedStartup();
            await Connect();
            var notice = Find<TextBlock>("JournalNotice");
            Assert.True(notice.IsVisible);
            Assert.Contains("План уже действует", notice.Text);
            Assert.Contains("warning", notice.Classes);
            var open = Find<Button>("JournalOpen");
            var confirm = Find<Button>("JournalConfirm");
            Assert.True(open.IsVisible);
            Assert.Equal("Подтвердить сохранение…", open.Content);
            Assert.False(confirm.IsEffectivelyVisible);
            Assert.True(Find<Button>("JournalRefresh").IsVisible);
            Assert.True(ApplyJournal.HasPending(path));
            string[] sent = [Save, Target, RemoveOld, Save];
            Assert.Equal(sent, router.Commands);
            if (confirmInApp)
            {
                open.Press();
                Assert.True(Find<Grid>("PlanPage").IsVisible);
                Assert.True(confirm.IsVisible && confirm.IsEnabled);
                Assert.Equal("Сохранить на роутере", confirm.Content);
                Assert.Equal(sent, router.Commands);
                confirm.Press();
                while (confirm.IsVisible) await Task.Delay(10, limit.Token);
                Assert.Equal(Final, Assert.Single(router.Committed));
            }
            else
            {
                router.Remaining = 0;
                Find<Button>("JournalRefresh").Press();
                while (!Find<Button>("RefreshRouter").IsEnabled) await Task.Delay(10, limit.Token);
            }
            Assert.Contains("сохранение подтверждено", notice.Text);
            Assert.DoesNotContain("warning", notice.Classes);
            Assert.False(ApplyJournal.HasPending(path));
            Assert.Equal(confirmInApp ? [.. sent, CommitTimer] : sent, router.Commands);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task A_new_transfer_replaces_the_previous_journal_result_with_live_progress()
    {
        var settings = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(settings + ".language", "ru");
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var router = new Device { Enabled = true, RemovalReply = reply.Task };
        var path = ApplyJournal.FileFor(settings, Endpoint);
        using (var first = router.Connect())
        using (var journal = new ApplyJournal(path)) journal.Begin(await Plan(first));

        var window = new MainWindow(settings, _ => router.Connect());
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Endpoint.Authority;
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            var notice = Find<TextBlock>("JournalNotice");
            Assert.True(notice.IsVisible);
            Assert.DoesNotContain("warning", notice.Classes);
            Assert.Contains("Исходные настройки", notice.Text);
            Assert.False(ApplyJournal.HasPending(path));

            Find<Button>("VpnPageButton").Press();
            Find<Button>("VpnStartTransfer").Press();
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, limit.Token);
            Assert.False(notice.IsVisible);
            Find<Button>("ApplyPlanButton").Press();
            var summary = Find<TextBlock>("PlanSummary");
            while (summary.Text?.Contains(RemoveOld) != true) await Task.Delay(10, limit.Token);
            var message = summary.Text;
            var progressing = Find<ProgressBar>("ReadProgress").IsVisible;
            var staleNotice = notice.IsVisible;
            reply.SetResult();
            while (!Find<Button>("DeletePreviousTunnel").IsVisible) await Task.Delay(10, limit.Token);
            Assert.Contains("Применение плана", message);
            Assert.True(progressing);
            Assert.False(staleNotice);
            Assert.False(notice.IsVisible);
            Assert.Equal(Final, router.Saved);
        }
        finally { reply.TrySetResult(); window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("lost-enable-offline")]
    [InlineData("lost-enable-active")]
    [InlineData("lost-enable")]
    public async Task Interrupted_protected_transfer_keeps_the_timer_warning_after_the_plan_is_cleared(string fault)
    {
        var router = new Device(fault);
        var settings = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(settings + ".language", "ru");
        var window = new MainWindow(settings, _ => router.Connect());
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Endpoint.Authority;
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("VpnPageButton").Press();
            Find<Button>("VpnStartTransfer").Press();
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("ApplyPlanButton").Press();
            while (!Find<Button>("RouterPageButton").IsEnabled) await Task.Delay(10, limit.Token);
            Assert.Equal(EnableTimer, Assert.Single(router.Commands));
            var journal = ApplyJournal.FileFor(settings, Endpoint);
            if (fault == "lost-enable")
            {
                Assert.False(ApplyJournal.HasPending(journal));
                Assert.Contains("Режим Fail-safe остался включённым", Find<TextBlock>("JournalNotice").Text);
                Assert.Contains("warning", Find<TextBlock>("JournalNotice").Classes);
                Assert.True(Find<TextBlock>("JournalNotice").IsVisible);
                Assert.Contains("IPv4 и DNS не отправлялись", Find<TextBlock>("VpnManagementStatus").Text);
                Assert.True(Find<ScrollViewer>("VpnPage").IsVisible);
                Assert.True(Find<Button>("VpnStartTransfer").IsEnabled);
                Assert.False(Find<Button>("PlanReconnect").IsVisible);
                Find<Button>("VpnStartTransfer").Press();
                Find<Button>("VpnStage").Press();
                while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, limit.Token);
                Assert.Equal(EnableTimer, Assert.Single(router.Commands));
                Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
                Find<Button>("ApplyPlanButton").Press();
                while (!Find<Button>("DeletePreviousTunnel").IsVisible) await Task.Delay(10, limit.Token);
                Assert.Equal(new[] { EnableTimer, Save, Target, RemoveOld, Save, CommitTimer }, router.Commands);
                Assert.Equal(Final, router.Saved);
                Assert.True(router.Enabled);
                return;
            }
            Assert.True(ApplyJournal.HasPending(journal));
            Assert.False(Find<Button>("VpnPageButton").IsEnabled);
            Assert.True(Find<Button>("PlanPageButton").IsEnabled);
            var message = Find<TextBlock>("PlanSummary").Text;
            Assert.Contains("Проверьте Fail-safe", message);
            Assert.Contains("IPv4 и DNS не отправлялись", message);
            Assert.Contains("не подтвердил включение", message);
            Assert.Contains("ещё не запрашивал запуск отсчёта", message);
            Assert.DoesNotContain("размер пакета", message);
            Assert.True(Find<Button>("PlanReconnect").IsVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Interrupted_transfer_reports_both_the_route_and_readback_failures_without_replaying_the_write()
    {
        var router = new Device { Enabled = true, ReadFailure = "target-and-readback" };
        var settings = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(settings + ".language", "ru");
        var window = new MainWindow(settings, _ => router.Connect());
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Endpoint.Authority;
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("VpnPageButton").Press();
            Find<Button>("VpnStartTransfer").Press();
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("ApplyPlanButton").Press();
            while (!Find<Button>("RouterPageButton").IsEnabled) await Task.Delay(10, limit.Token);

            var message = Find<TextBlock>("PlanSummary").Text;
            Assert.Contains("HTTP 502", message);
            Assert.Contains("running-config", message);
            Assert.Contains("HTTP 503", message);
            Assert.Contains("Проверьте Fail-safe", message);
            Assert.DoesNotContain("private-value", message);
            Assert.True(Find<Button>("PlanReconnect").IsVisible);
            Assert.Equal(new[] { Save, Target }, router.Commands);
            Assert.Contains(Target, router.Rules);
            Assert.Equal(Initial, router.Saved);
            Assert.Empty(router.Committed);
            Assert.True(router.Remaining > 0);
            Assert.True(ApplyJournal.HasPending(ApplyJournal.FileFor(settings, Endpoint)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_transfer_requires_explicit_remote_selection_and_can_return_to_guarded_commands(bool remote)
    {
        var router = new Device();
        router.AddSavedRoute("ip route 203.0.114.0/24 Wireguard0 auto");
        var settings = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(settings + ".language", "ru");
        var window = new MainWindow(settings, _ => router.Connect());
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Preview()
        {
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, limit.Token);
            Assert.Empty(router.Commands);
            Assert.Equal(router.Saved, router.Running);
            Assert.False(ApplyJournal.HasPending(ApplyJournal.FileFor(settings, Endpoint)));
        }

        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = remote;
            Find<TextBox>("Address").Text = Endpoint.GetLeftPart(UriPartial.Authority);
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("VpnPageButton").Press();
            Find<Button>("VpnStartTransfer").Press();
            var file = Find<CheckBox>("VpnUseStartup");
            var advanced = Find<Expander>("VpnAdvanced");
            window.UpdateLayout();
            Assert.False(file.IsChecked);
            Assert.Equal(remote, Find<Border>("VpnFileChoice").IsVisible);
            Assert.Equal(remote, file.IsEffectivelyVisible);
            Assert.True(advanced.IsEffectivelyVisible);
            if (!remote)
            {
                Assert.False(Find<TextBlock>("VpnFileOffer").IsEffectivelyVisible);
                return;
            }

            Assert.True(file.IsEffectivelyEnabled);
            file.IsChecked = true;
            Assert.True(Find<TextBlock>("VpnFileOffer").IsEffectivelyVisible);
            Assert.False(advanced.IsVisible);
            await Preview();
            var target = Find<TextBlock>("PlanTarget");
            var summary = Find<TextBlock>("PlanSummary");
            var apply = Find<Button>("ApplyPlanButton");
            Assert.Contains("startup-config", target.Text);
            Assert.Contains("перезагруз", summary.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("перезагруз", Assert.IsType<string>(apply.Content), StringComparison.OrdinalIgnoreCase);

            Find<Button>("NavigateBack").Press();
            Assert.True(file.IsEffectivelyVisible);
            Assert.True(file.IsChecked);
            Assert.False(advanced.IsVisible);
            file.IsChecked = false;
            Assert.True(advanced.IsEffectivelyVisible);
            await Preview();
            Assert.Contains("Fail-safe", target.Text);
            Assert.DoesNotContain("startup-config", target.Text);
            Assert.DoesNotContain("перезагруз", Assert.IsType<string>(apply.Content), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(Find<ListBox>("PlanList").Items.OfType<PlanRow>(), row => row.Commands == Target + "\n" + RemoveOld);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Remote_wizard_explains_the_timer_before_confirmation()
    {
        var router = new Device();
        var settings = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(settings + ".language", "ru");
        var window = new MainWindow(settings, address =>
        {
            Assert.Equal(Endpoint, address);
            return router.Connect();
        }) { Height = 720 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Endpoint.Authority;
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, deadline.Token);
            Find<Button>("VpnPageButton").Press();
            Find<Button>("VpnStartTransfer").Press();
            Assert.True(Find<TextBlock>("VpnRemoteNotice").IsVisible);
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, deadline.Token);
            Assert.Contains("5 минут", Find<TextBlock>("PlanTarget").Text);
            Assert.Contains("HTTPS", Find<TextBlock>("PlanSummary").Text);
            Assert.Empty(router.Commands);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "vpn-fail-safe-ru");
            Find<Button>("ApplyPlanButton").Press();
            while (!Find<Button>("DeletePreviousTunnel").IsVisible) await Task.Delay(10, deadline.Token);
            Assert.Equal(Final, router.Saved);
            Assert.Equal(DisableTimer, router.Commands.Last());
            int afterTransfer = router.Commands.Count;
            await DocumentationTests.CaptureAfterLayoutAsync(window, "vpn-complete-ru");
            Find<Button>("DeletePreviousTunnel").Press();
            while (!Find<Button>("ApplyPlanButton").IsVisible || !Find<Button>("ApplyPlanButton").IsEnabled)
                await Task.Delay(10, deadline.Token);
            Assert.Equal(afterTransfer, router.Commands.Count);
            Assert.Equal("Удалить туннель", Find<Button>("ApplyPlanButton").Content);
            Assert.Contains("London", Find<TextBlock>("PlanSummary").Text);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "vpn-remove-remote-ru");
            Find<Button>("ApplyPlanButton").Press();
            while (!Find<ScrollViewer>("VpnPage").IsVisible) await Task.Delay(10, deadline.Token);
            Assert.DoesNotContain("Wireguard0", router.Saved);
            Assert.Contains(Target, router.Saved);
            Assert.Equal(new[] { EnableTimer, Save, "interface Wireguard0 down", "no interface Wireguard0",
                Save, CommitTimer, DisableTimer }, router.Commands.Skip(afterTransfer));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Remote_removal_distinguishes_the_original_and_final_save_while_waiting_for_each_reply()
    {
        var original = new SavePause();
        var result = new SavePause();
        var router = new Device { Enabled = true, SavePauses = [original, result] };
        router.PrepareExcludedTunnel();
        var settings = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(settings + ".language", "ru");
        var window = new MainWindow(settings, _ => router.Connect()) { Height = 720 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Endpoint.Authority;
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("VpnPageButton").Press();
            window.TunnelCard("Wireguard0").Delete.Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, limit.Token);
            var apply = Find<Button>("ApplyPlanButton");
            var bar = Find<ProgressBar>("ReadProgress");
            var footer = Find<TextBlock>("Footer");
            async Task CheckSave(SavePause pause, string expected)
            {
                await pause.Sent.Task.WaitAsync(limit.Token);
                // Уведомление о команде ставится в очередь UI перед отправкой запроса.
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(expected, Find<TextBlock>("PlanSummary").Text, StringComparison.OrdinalIgnoreCase);
                Assert.True(bar.IsEffectivelyVisible && bar.IsIndeterminate);
                Assert.True(footer.IsEffectivelyVisible);
                Assert.Contains("Прошло", footer.Text);
                Assert.False(apply.IsEffectivelyEnabled);
            }

            apply.Press();
            await CheckSave(original, "исходные настройки");
            var firstTime = footer.Text;
            while (footer.Text == firstTime) await Task.Delay(20, limit.Token);
            Assert.Contains("Прошло", footer.Text);
            Assert.Contains("исходные настройки", Find<TextBlock>("PlanSummary").Text);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "vpn-delete-saving-ru");
            original.Reply.SetResult();
            await CheckSave(result, "результат удаления");
            await DocumentationTests.CaptureAfterLayoutAsync(window, "vpn-delete-result-ru");
            result.Reply.SetResult();
            while (!Find<ScrollViewer>("VpnPage").IsVisible) await Task.Delay(10, limit.Token);
            Assert.False(bar.IsVisible);
            Assert.DoesNotContain("Прошло", footer.Text);
            Assert.DoesNotContain("Wireguard0", router.Saved);
            Assert.Equal(new[] { Save, "interface Wireguard0 down", "no interface Wireguard0", Save, CommitTimer }, router.Commands);
        }
        finally
        {
            original.Reply.TrySetResult();
            result.Reply.TrySetResult();
            window.Close();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_removal_commits_only_when_the_router_removes_the_policy_exclusion(bool keepExclusion)
    {
        var router = new Device(keepExclusion ? "kept-exclusion" : null);
        router.PrepareExcludedTunnel();
        using var client = router.Connect();
        var original = router.Saved;
        var plan = new RouteDraft(Endpoint, original);
        var mode = await client.PlanTransferProtectionAsync(default);
        Assert.Null(plan.StageTunnelRemoval("Wireguard0", mode).Issue);
        Assert.Empty(router.Commands);

        string[] removal = [EnableTimer, Save, "interface Wireguard0 down", "no interface Wireguard0"];
        var stages = new List<TunnelStage>();
        var apply = ApplyJournal.ApplyAsync(Journal, client, plan, _ => { }, default, tunnelProgress: stages.Add);
        if (keepExclusion)
        {
            var error = await Assert.ThrowsAsync<RouterException>(() => apply);
            Assert.Equal(RouterError.StateMismatch, error.Kind);
            Assert.Equal(removal, router.Commands);
            Assert.Equal(original, router.Saved);
            Assert.Empty(router.Committed);
            Assert.Contains("    no permit global Wireguard0", router.Running);
            Assert.True(router.Enabled && router.Remaining > 0);
        }
        else
        {
            var saved = await apply;
            Assert.Equal(saved, Assert.Single(router.Committed));
            Assert.Equal(saved, router.Running);
            Assert.DoesNotContain("Wireguard0", saved);
            Assert.Contains("ip policy Guest\n    permit global Wireguard1\nexit", saved);
            Assert.Contains(Target, saved);
            Assert.Equal([.. removal, Save, CommitTimer, DisableTimer], router.Commands);
            Assert.False(router.Enabled);
            Assert.Equal(0, router.Remaining);
        }
        TunnelStage[] beforeSave = [TunnelStage.CheckAccess, TunnelStage.SaveOriginal, TunnelStage.CheckTimer,
            TunnelStage.CheckOriginal, TunnelStage.Disable, TunnelStage.CheckDisabled, TunnelStage.Remove,
            TunnelStage.CheckRemoval];
        Assert.Equal(keepExclusion ? beforeSave :
            [.. beforeSave, TunnelStage.SaveResult, TunnelStage.Confirm, TunnelStage.CheckSaved], stages);
        Assert.Equal(keepExclusion, ApplyJournal.HasPending(Journal));
        Assert.DoesNotContain("interface Wireguard0", router.Running);
        Assert.Equal(new[] { original, original.Replace("description London\n    up", "description London\n    down"),
            router.Running }, router.FreshSnapshots);
    }

    private sealed class SavePause
    {
        internal TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Device(string? fault = null)
    {
        public readonly List<string> Rules = [Old];
        public readonly List<string> Commands = [];
        public readonly List<string> Committed = [];
        public readonly List<string> FreshSnapshots = [];
        public readonly List<string> Reads = [];
        public string? ReadFailure { get; set; }
        private string header = Header;
        public string Running => header + "\n" + string.Join('\n', Rules);
        public string Saved { get; private set; } = Initial;
        public void ShowPlannedStartup() => Saved = Final;
        public void ChangeStartup() => Saved = Initial + "\nhostname changed";
        public void PrepareExcludedTunnel()
        {
            header = Header.ReplaceLineEndings("\n")
                .Replace("interface Wireguard0", "interface Wireguard0\n    ip global 1")
                .Replace("interface Wireguard1", "interface Wireguard1\n    ip global 2") +
                "\nip policy Guest\n    permit global Wireguard1\n    no permit global Wireguard0\nexit";
            Rules[0] = Target;
            Saved = Running;
        }

        public void AddSavedRoute(string rule)
        {
            Rules.Add(rule);
            Saved = Running;
        }

        public bool Enabled { get; set; }
        public int Remaining { get; set; }
        public TimeSpan? Timeout { get; init; }
        public int SnapshotDelay { get; init; }
        public Task? RemovalReply { get; init; }
        public SavePause[]? SavePauses { get; init; }
        public string? AfterSaveTimeout { get; init; }
        public readonly List<(bool Fresh, string Path)> AfterSaveReads = [];

        private void CheckAfterSave(string path, bool fresh)
        {
            if (AfterSaveTimeout == null || Commands.LastOrDefault() != Save || Commands.Count(c => c == Save) != 2 ||
                path is not ("/ci/startup-config.txt" or "/rci/show/running-config")) return;
            AfterSaveReads.Add((fresh, path));
            if (AfterSaveReads.Count == 2)
            {
                if (AfterSaveTimeout == "short-timer") Remaining = 15;
                if (AfterSaveTimeout == "already-saved") Saved = Final;
                if (AfterSaveTimeout == "other-startup") Saved = Final + "\nhostname changed";
                if (AfterSaveTimeout == "other-running") Rules.Add("ip route 10.1.1.1/32 Wireguard0");
                throw new TaskCanceledException();
            }
            if (AfterSaveReads.Count != 4) return;
            if (AfterSaveTimeout == "second-timeout") throw new TaskCanceledException();
            if (AfterSaveTimeout == "timer-expiring") Remaining = 2;
            if (AfterSaveTimeout == "timer-refreshed") Remaining = 300;
        }

        public RouterClient Connect() => new(Endpoint, new Connection(this, false), Timeout,
            freshConnection: () => new RouterClient(Endpoint, new Connection(this, true), Timeout)) { RemoteManagement = true };

        private bool timedOut;
        private async Task DelayReply(string path, CancellationToken token)
        {
            if (Enabled && fault == "lost-enable-offline") throw new HttpRequestException();
            if (SnapshotDelay > 0 && path is "/ci/startup-config.txt" or "/rci/show/running-config")
                await Task.Delay(SnapshotDelay, token);
            if (timedOut || Commands.Count == 0) return;
            if (path == "/rci/" && Commands[^1] == RemoveOld && RemovalReply != null)
                await RemovalReply.WaitAsync(token);
            if (path == "/rci/" && Commands[^1] == Save && SavePauses != null)
            {
                var pause = SavePauses[Commands.Count(command => command == Save) - 1];
                pause.Sent.SetResult();
                await pause.Reply.Task.WaitAsync(token);
            }
            if (fault == "timeout-enable" && path == "/rci/" && Commands[^1] == EnableTimer ||
                fault == "timeout-start" && path == "/rci/" && Commands[^1] == Save ||
                fault == "timeout-after-enable" && path == "/ci/startup-config.txt" && Commands[^1] == EnableTimer)
            {
                timedOut = true;
                await Task.Delay(TimeSpan.FromSeconds(4), token);
                Assert.Fail("Request did not respect its timeout.");
            }
        }

        private int starting;
        private int committing;
        private object State()
        {
            // Счётчик меняется только при первом согласованном ответе. Команда
            // маршрута до него не пройдёт проверку Remaining в Apply.
            if (starting > 0)
            {
                if (--starting > 0) return CurrentState(unsaved: fault == "starting");
                Remaining = 298;
            }
            if (committing > 0)
            {
                if (--committing > 0) return CurrentState(unsaved: false);
                Remaining = 0;
            }
            if (fault == "inconsistent" || ReadFailure == "inconsistent") return CurrentState(unsaved: Remaining == 0);
            return CurrentState();
        }
        private object CurrentState(bool? unsaved = null) => fault switch
        {
            "missing" => new { },
            "malformed" => new Dictionary<string, object> { ["fail-safe"] = new { action = "reboot" } },
            _ => new Dictionary<string, object>
            {
                ["fail-safe"] = new Dictionary<string, object>
                {
                    ["action"] = Enabled || fault == "pending" ? "reboot" : "",
                    ["time-left"] = fault == "pending" ? 120 : Remaining,
                    ["unsaved"] = unsaved ?? (fault == "pending" || Remaining > 0),
                    ["blocked"] = ReadFailure == "blocked" || fault == "blocked" || fault == "blocked-after-save" && Remaining > 0,
                    ["rollback"] = ReadFailure == "rollback" || fault == "rollback" || fault == "rollback-after-save" && Remaining > 0
                }
            }
        };

        private void Apply(string command)
        {
            Commands.Add(command);
            switch (command)
            {
                case EnableTimer:
                    Assert.False(Enabled);
                    Enabled = true;
                    if (fault == "lost-enable-active") Remaining = 230;
                    if (fault is "lost-enable" or "lost-enable-offline" or "lost-enable-active") throw new HttpRequestException();
                    break;
                case DisableTimer: Assert.Equal(0, Remaining); Enabled = false; break;
                case KeepTimer: Assert.True(Remaining > 0); Remaining = 300; break;
                case Save:
                    Assert.True(Enabled);
                    if (fault == "stuck") break;
                    if (Remaining == 0)
                    {
                        Assert.Equal(Saved, Running);
                        // Номер первого подтверждающего ответа. При slow-start
                        // первые 25 чтений возвращают прежнее состояние.
                        starting = fault switch { "delayed" => 2, "starting" => 3, "slow-start" => 26, _ => 0 };
                        if (starting > 0) break;
                    }
                    Remaining = 299;
                    if (fault == "timer-lost") { Remaining = 0; Enabled = false; }
                    break;
                case CommitTimer:
                    Assert.True(Remaining > 0);
                    if (fault == "lost-commit-pending") throw new HttpRequestException();
                    Saved = Running;
                    Committed.Add(Saved);
                    if (fault == "committing") { committing = 3; break; }
                    Remaining = 0;
                    if (fault == "lost-commit") throw new HttpRequestException();
                    break;
                case "interface Wireguard0 down":
                    Assert.True(Remaining > 0);
                    Assert.Equal(Running, Saved);
                    Assert.Equal(Target, Assert.Single(Rules));
                    header = header.ReplaceLineEndings("\n").Replace("description London\n    up", "description London\n    down");
                    break;
                case "no interface Wireguard0":
                    Assert.True(Remaining > 0);
                    Assert.Contains("description London\n    down", header);
                    header = header[header.IndexOf("interface Wireguard1", StringComparison.Ordinal)..];
                    if (fault != "kept-exclusion")
                        header = header.Replace("    no permit global Wireguard0\n", "");
                    break;
                default:
                    Assert.True(Enabled && Remaining > 0);
                    if (command == RemoveOld) Assert.True(Rules.Remove(Old));
                    else if (command == RemoveTarget) Assert.True(Rules.Remove(Target));
                    else { Assert.Contains(command, new[] { Target, Old }); Rules.Add(command); }
                    break;
            }
        }

        private sealed class Connection(Device router, bool fresh) : HttpMessageHandler
        {
            private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Assert.Equal(Endpoint.Authority, request.RequestUri!.Authority);
                if (fresh) Assert.Equal(HttpMethod.Get, request.Method);
                if (request.Method == HttpMethod.Get)
                {
                    var path = request.RequestUri.AbsolutePath;
                    router.Reads.Add(path);
                    await router.DelayReply(path, token);
                    router.CheckAfterSave(path, fresh);
                    if (path == "/ci/startup-config.txt" && router.ReadFailure == "startup-dns")
                        throw new HttpRequestException(HttpRequestError.NameResolutionError, "private-value");
                    if (path == "/rci/show/running-config" &&
                        (router.ReadFailure == "running-timeout" || fresh && router.ReadFailure == "fresh-timeout"))
                        throw new TaskCanceledException("private-value");
                    if (path == "/rci/show/ip/route" && router.ReadFailure == "table-denied")
                        return new(HttpStatusCode.Forbidden) { Content = new StringContent("private-value") };
                    if (path == "/rci/show/interface" && router.ReadFailure == "interface-error")
                        return new(HttpStatusCode.BadGateway) { Content = new StringContent("private-value") };
                    if (path == "/rci/show/running-config" && router.ReadFailure == "target-and-readback" &&
                        router.Commands.LastOrDefault() == Target)
                        return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("private-value-readback") };
                }
                switch (request.RequestUri.AbsolutePath)
                {
                    case "/auth": return new(HttpStatusCode.OK);
                    case "/rci/show/last-change": return Json(router.State());
                    case "/ci/startup-config.txt":
                        if (fresh && router.FreshSnapshots.Count > 0) router.BeforeReconnect();
                        return new(HttpStatusCode.OK) { Content = new StringContent(router.Saved) };
                    case "/rci/show/running-config":
                        if (fresh) router.FreshSnapshots.Add(router.Running);
                        return Json(new { message = router.Running.ReplaceLineEndings("\n").Split('\n') });
                    case "/rci/show/interface":
                        return Json(new Dictionary<string, object> { ["Wireguard1"] = new { id = "Wireguard1", type = "Wireguard", state = "up",
                            connected = "yes", link = "up", wireguard = new { status = "up",
                                peer = new[] { new { online = true, via = "ISP" } } } } });
                    case "/rci/show/ip/route":
                        return Json(router.Rules.Select(line => line.Split(' ')).Select(parts =>
                            new { destination = parts[2], @interface = parts[3] }).ToArray());
                    case "/rci/":
                        using (var doc = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                            router.Apply(doc!.RootElement.GetProperty("parse").GetString()!);
                        // Шлюз потерял ответ после применения правила. Повторять POST нельзя.
                        if (router.ReadFailure == "target-and-readback" && router.Commands[^1] == Target)
                            return new(HttpStatusCode.BadGateway) { Content = new StringContent("private-value-write") };
                        await router.DelayReply(request.RequestUri.AbsolutePath, token);
                        return Json(new { parse = new { status = new[] { new { status = "message" } } } });
                    default: throw new InvalidOperationException(request.RequestUri.AbsolutePath);
                }
            }
        }

        private void BeforeReconnect()
        {
            if (fault == "fresh-failed") throw new HttpRequestException();
            if (fault == "drift") Rules.Add("ip route 10.1.1.1/32 Wireguard0");
        }
    }
}
