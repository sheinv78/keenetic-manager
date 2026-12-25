using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class BatchedTransferTests : IDisposable
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    private string JournalPath => Path.Combine(folder.FullName, "transfer.db");
    public void Dispose() => folder.Delete(true);

    private const string Header = """
        interface Wireguard1
            up
        !
        interface Wireguard0
            wireguard peer test
                endpoint 198.51.100.1:2345
                allow-ips 0.0.0.0/0
            !
            up
        !
        """;
    private const string Save = "system configuration save";
    private static string Network(int i) => i == 0 ? "20.33.0.0/16" : $"100.64.{i / 256}.{i % 256}/32";
    private static string Rule(int i, int exit) => $"ip route {Network(i)} Wireguard{exit} auto !" +
        (i == 0 ? "home-connect (частично) + Microsoft + xbox" : i <= 211 ? "KM:Work" : $"Manual-{i}");
    private static string Remove(int i, int exit) => $"no ip route {Network(i)} Wireguard{exit}";

    private static RouteDraft ServicePlan(Device device, bool batch)
    {
        var draft = new RouteDraft(Address, device.Saved);
        var profile = ServiceProfile.FromNetworks("Office",
            string.Join('\n', Enumerable.Range(0, 65).Select(i => $"203.0.113.{2 * i}/32")));
        Assert.Equal(65, draft.StageServiceDestination(profile, "Wireguard0", []).Added);
        Assert.True(draft.CanBatchRoutes);
        draft.BatchRoutes = batch;
        return draft;
    }

    [Fact]
    public async Task Service_additions_have_the_same_result_with_fewer_requests_and_verified_active_paths()
    {
        var single = new Device(0);
        var batched = new Device(0);
        using var first = new RouterClient(Address, single);
        using var second = new RouterClient(Address, batched);
        var expected = await ApplyJournal.ApplyAsync(JournalPath, first, ServicePlan(single, false), _ => { }, default);
        var actual = await ApplyJournal.ApplyAsync(JournalPath, second, ServicePlan(batched, true), _ => { }, default);
        Assert.Equal(expected, actual);
        Assert.Equal(batched.Running, actual);
        Assert.Equal(205, single.Requests);
        Assert.Equal(22, batched.Requests);
        Assert.Equal(6, batched.ActiveReads);
        Assert.Equal([32, 32, 1, 1], batched.Writes.Select(batch => batch.Length));
        Assert.Equal(Save, Assert.Single(batched.Writes[^1]));
    }

    [Theory]
    [InlineData("lost-all")]
    [InlineData("too-large")]
    [InlineData("service-path")]
    [InlineData("short-response")]
    [InlineData("error-status")]
    public async Task Unconfirmed_service_batches_restore_only_observed_changes_before_save(string fault)
    {
        var device = new Device(0, fault);
        using var client = new RouterClient(Address, device);
        var plan = ServicePlan(device, true);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default));
        Assert.Equal(RouterError.RoutesRestored, error.Kind);
        Assert.Equal(plan.Baseline, device.Saved);
        Assert.Equal(device.Saved, device.Running);
        Assert.DoesNotContain(Save, device.Writes.SelectMany(batch => batch));
        if (fault == "lost-all") Assert.Equal(31, device.Writes[1].Length);
    }

    [Fact]
    public async Task Independent_deletions_are_batched_but_mixed_changes_and_replacements_stay_sequential()
    {
        var device = new Device(65);
        var draft = new RouteDraft(Address, device.Saved);
        Assert.True(draft.Stage(draft.Report.Routes, null));
        Assert.True(draft.CanBatchRoutes);
        draft.BatchRoutes = true;
        using var client = new RouterClient(Address, device);
        var result = await ApplyJournal.ApplyAsync(JournalPath, client, draft, _ => { }, default);
        Assert.Empty(new RouteDraft(Address, result).Report.Routes);
        Assert.Equal(16, device.Requests);
        Assert.Equal([32, 32, 1, 1], device.Writes.Select(batch => batch.Length));
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard0"));
        Assert.False(draft.CanBatchRoutes);
        Assert.Empty(draft.RouteBatches());
        var move = new RouteDraft(Address, draft.Baseline);
        Assert.True(move.Stage(move.Report.Routes, "Wireguard0"));
        Assert.False(move.CanBatchRoutes);
    }

    private static async Task<RouteDraft> OptimizationPlan(Device device, RouterClient client, int pairs)
    {
        for (int i = 0; i < pairs; i++)
        {
            device.Apply($"ip route 203.0.{2 * i}.0/25 Wireguard1");
            device.Apply($"ip route 203.0.{2 * i}.128/25 Wireguard1");
        }
        device.Apply(Save);
        var plan = new RouteDraft(Address, device.Saved).PreviewOptimization(await client.ReadActiveRoutesAsync());
        Assert.NotNull(plan);
        Assert.True(plan.CanBatchRoutes);
        plan.BatchRoutes = true;
        return plan;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(33)]
    public async Task Optimization_checks_aggregates_before_removing_originals_in_separate_batches(int pairs)
    {
        var device = new Device(0);
        using var client = new RouterClient(Address, device);
        var plan = await OptimizationPlan(device, client, pairs);
        var result = await ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default);
        Assert.Equal(pairs == 1 ? new[] { 1, 2, 1 } : [32, 1, 32, 32, 2, 1], device.Writes.Select(batch => batch.Length));
        var commands = device.Writes.SelectMany(batch => batch).ToArray();
        Assert.All(commands.Take(pairs), command => Assert.StartsWith("ip route ", command));
        Assert.All(commands.Skip(pairs).Take(2 * pairs), command => Assert.StartsWith("no ip route ", command));
        Assert.Equal(Save, Assert.Single(device.Writes[^1]));
        Assert.Equal(pairs, new RouteDraft(Address, result).Report.Routes.Count);
        Assert.Equal(device.Saved, device.Running);
    }

    [Theory]
    [InlineData("inactive-aggregate")]
    [InlineData("lost-optimized-removal")]
    public async Task Failed_optimization_restores_only_verified_changes_before_save(string fault)
    {
        var device = new Device(0, fault);
        using var client = new RouterClient(Address, device);
        var plan = await OptimizationPlan(device, client, 33);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default));
        Assert.Equal(RouterError.RoutesRestored, error.Kind);
        Assert.Equal(plan.Baseline, device.Saved);
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.DoesNotContain(Save, device.Writes.SelectMany(batch => batch));
        if (fault == "inactive-aggregate")
            Assert.DoesNotContain(device.Writes.SelectMany(batch => batch), command => command.Contains("/25"));
        else
            Assert.Equal(31, device.Writes[3].Length);
    }

    [Fact]
    public async Task Foreign_edit_during_batched_deletions_stops_recovery_without_replaying_commands()
    {
        var device = new Device(98, "drift");
        var draft = new RouteDraft(Address, device.Saved) { BatchRoutes = true };
        Assert.True(draft.Stage(draft.Report.Routes, null));
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, draft, _ => { }, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(3, device.Writes.Count);
        Assert.Contains("ip route 192.0.2.4/32 ISP", device.Running);
        Assert.Equal(draft.Baseline, device.Saved);
        using var journal = new ApplyJournal(JournalPath);
        var review = await journal.InspectAsync(client, device.Saved, default);
        Assert.Equal("JournalConflict", review!.Message);
        Assert.Null(review.Commands);
    }

    [Fact]
    public async Task Service_batch_journal_recovers_a_partial_first_request_on_an_empty_table()
    {
        var device = new Device(0);
        var draft = ServicePlan(device, true);
        using var client = new RouterClient(Address, device);
        using var journal = new ApplyJournal(JournalPath);
        journal.Begin(draft);
        var steps = draft.Changes.ToArray();
        device.Apply(steps[0].AddCommand!);
        device.Apply(steps[3].AddCommand!);
        var review = await journal.InspectAsync(client, device.Saved, default);
        Assert.True(review!.Batched);
        Assert.Equal(2, review.Commands!.Length);
        Assert.Null(RouterClient.PreviewInterruptedRoutes(device.Saved, device.Running + "\n" + steps[34].AddCommand,
            RouterClient.RouteStepHashes(draft).ToArray()));
        var result = await journal.InspectAsync(client, device.Saved, default, review);
        Assert.Equal("JournalOriginal", result!.Message);
        Assert.Equal(2, Assert.Single(device.Writes).Length);
        Assert.Equal(device.Saved, device.Running);
    }

    private static RouteDraft Plan(Device device, int? batchSize = TunnelTransfer.DefaultBatchSize, bool probe = false)
    {
        var draft = new RouteDraft(Address, device.Saved);
        var result = draft.StageTunnelTransfer("Wireguard1", "Wireguard0", probe ? default : new(true, true),
            probe ? IPAddress.Parse("8.8.8.8") : null, probe, batchSize);
        Assert.Null(result.Issue);
        Assert.Equal(device.Count, result.Count);
        return draft;
    }

    [Theory]
    [InlineData(1, 32, 1)]
    [InlineData(2, 32, 1)]
    [InlineData(32, 32, 1)]
    [InlineData(33, 32, 2)]
    [InlineData(36, 1, 36)]
    [InlineData(1499, 16, 94)]
    [InlineData(1499, 32, 47)]
    [InlineData(1499, 64, 24)]
    [InlineData(1499, 128, 12)]
    [InlineData(1499, null, 1)]
    public async Task Each_batch_rechecks_the_target_between_verified_writes_and_checks_active_paths(int count, int? batchSize, int batches)
    {
        var device = new Device(count);
        var plan = Plan(device, batchSize);
        int size = batchSize ?? count;
        using var client = new RouterClient(Address, device);
        var progress = new List<TransferProgress>();
        var saved = await ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default, progress.Add);

        Assert.Equal(2 * batches + 1, device.Writes.Count);
        Assert.Equal(8 * batches + 16, device.Requests);
        Assert.Equal(batches + 2, device.StatusReads);
        Assert.Equal(batches + 3, device.ActiveReads);
        var expectedProgress = new List<TransferProgress>();
        for (int i = 0; i < batches; i++)
        {
            var indices = Enumerable.Range(i * size, Math.Min(size, count - i * size));
            Assert.Equal(indices.Select(n => Rule(n, 0)), device.Writes[i * 2]);
            Assert.Equal(indices.Select(n => Remove(n, 1)), device.Writes[i * 2 + 1]);
            if (indices.Count() > 1)
                expectedProgress.Add(new(i * size, count, AwaitingRemoval: indices.Count()));
            expectedProgress.Add(new(Math.Min((i + 1) * size, count), count));
        }
        Assert.Equal(expectedProgress, progress);
        Assert.Equal(Save, Assert.Single(device.Writes[^1]));
        Assert.Equal(saved, device.Running);
        Assert.Equal(count, new RouteDraft(Address, saved).TunnelRoutes("Wireguard0").Count);
        Assert.DoesNotContain(" Wireguard1 auto", saved);
    }

    [Theory]
    [InlineData("partial-add")]
    [InlineData("partial-delete")]
    [InlineData("lost-add")]
    [InlineData("lost-delete")]
    [InlineData("error-status")]
    [InlineData("short-response")]
    [InlineData("wrong-response")]
    [InlineData("inactive")]
    public async Task Partial_or_unconfirmed_batches_restore_only_the_changes_observed_on_the_device(string fault)
    {
        var device = new Device(36, fault);
        var plan = Plan(device);
        using var client = new RouterClient(Address, device);
        var progress = new List<TransferProgress>();
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default, progress.Add));

        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.Equal(plan.Baseline, device.Saved);
        var commands = device.Writes.SelectMany(batch => batch).ToArray();
        Assert.Equal(commands.Length, commands.Distinct().Count());
        Assert.DoesNotContain(Save, commands);
        Assert.Equal(new TransferProgress(32, 36), progress[1]);
        Assert.NotNull(progress[^1].Failure);
        Assert.Equal(progress[^1].Total, progress[^1].Verified);
        if (fault is "partial-add" or "lost-add" or "error-status" or "short-response" or "wrong-response")
            Assert.DoesNotContain(Remove(32, 1), commands);
        if (fault is "partial-add" or "lost-add") Assert.DoesNotContain(Remove(33, 0), commands);
        if (fault is "partial-delete" or "lost-delete") Assert.DoesNotContain(Rule(33, 1), commands);
        using var journal = new ApplyJournal(JournalPath);
        Assert.Null(await journal.InspectAsync(client, device.Saved, default));
    }

    [Fact]
    public async Task Lost_tunnel_after_adding_all_routes_preserves_every_original_without_disabling_either_interface()
    {
        var device = new Device(1499, "offline-after-add");
        var plan = Plan(device, null);
        using var client = new RouterClient(Address, device);
        var progress = new List<TransferProgress>();
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default, progress.Add));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal(RouterError.TunnelUnavailable, progress[^1].Failure);
        Assert.Equal(1499, device.Writes[0].Length);
        Assert.Equal(Enumerable.Range(0, 1499).Reverse().Select(i => Remove(i, 0)), device.Writes.Skip(1).SelectMany(w => w));
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.Equal(plan.Baseline, device.Saved);
    }

    [Theory]
    [InlineData("offline-second")]
    [InlineData("missing-second")]
    public async Task Unavailable_target_keeps_current_source_batch_and_restores_previous_batch(string fault)
    {
        var device = new Device(70, fault);
        var plan = Plan(device);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        var writes = device.Writes.SelectMany(w => w).ToArray();
        Assert.Contains(Remove(0, 1), writes);
        Assert.DoesNotContain(Remove(32, 1), writes);
        Assert.DoesNotContain(Rule(64, 0), writes);
        Assert.DoesNotContain(Save, writes);
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.Equal(plan.Baseline, device.Saved);
    }

    [Fact]
    public async Task Losing_an_earlier_path_stops_before_the_next_batch()
    {
        var device = new Device(70, "previous-path-lost");
        var plan = Plan(device);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.DoesNotContain(Rule(64, 0), device.Writes.SelectMany(w => w));
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.Equal(plan.Baseline, device.Saved);
    }

    [Fact]
    public async Task Refused_large_request_does_not_automatically_retry_or_save()
    {
        var device = new Device(1499, "too-large");
        var plan = Plan(device, null);
        using var client = new RouterClient(Address, device);
        var progress = new List<TransferProgress>();
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default, progress.Add));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal(RouterError.InvalidResponse, Assert.Single(progress).Failure);
        Assert.Equal(1499, Assert.Single(device.Writes).Length);
        Assert.Equal(plan.Baseline, device.Saved);
        Assert.Equal(plan.Baseline, device.Running);
    }

    [Fact]
    public async Task Interrupted_automatic_rollback_can_finish_with_single_commands_after_reconnection()
    {
        var device = new Device(36, "partial-rollback");
        var plan = Plan(device);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(5, device.Writes.Count);
        using var journal = new ApplyJournal(JournalPath);
        var preview = await journal.InspectAsync(client, device.Saved, default);
        Assert.True(preview!.Batched);
        Assert.Equal(Rule(34, 1), preview.Commands![0]);
        Assert.Equal(69, preview.Commands.Length);
        var restored = await journal.InspectAsync(client, device.Saved, default, preview with { Batched = false });
        Assert.Equal("JournalOriginal", restored!.Message);
        Assert.Equal(preview.Commands, device.Writes.Skip(5).Select(batch => Assert.Single(batch)));
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.Equal(plan.Baseline, device.Saved);
    }

    [Fact]
    public async Task Huge_partial_request_is_not_repeated_and_recovery_uses_smaller_batches()
    {
        var device = new Device(1499, "lost-all");
        var plan = Plan(device, null);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal(1499, device.Writes[0].Length);
        Assert.All(device.Writes.Skip(1), batch => Assert.InRange(batch.Length, 1, 32));
        Assert.Equal(1498, device.Writes.Skip(1).Sum(batch => batch.Length));
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.Equal(plan.Baseline, device.Saved);
    }

    [Fact]
    public async Task Concurrent_edits_block_automatic_and_manual_rollback()
    {
        var device = new Device(36, "drift");
        var plan = Plan(device);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(JournalPath, client, plan, _ => { }, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(3, device.Writes.Count);
        using var journal = new ApplyJournal(JournalPath);
        Assert.Equal("JournalConflict", (await journal.InspectAsync(client, device.Saved, default))!.Message);
        Assert.Equal(3, device.Writes.Count);
    }

    [Theory]
    [InlineData(false, 32, new int[] { 3, 35, 67 })]
    [InlineData(true, 32, new int[] { 3, 7, 39, 71 })]
    [InlineData(false, null, new int[] { 32, 35 })]
    [InlineData(true, null, new int[] { 32, 35, 67, 71 })]
    public async Task Restart_recognizes_a_partial_last_request_with_gaps_and_reverses_in_batches(
        bool removed, int? batchSize, int[] checkpoints)
    {
        var device = new Device(36);
        var plan = Plan(device, batchSize);
        using (var writing = new ApplyJournal(JournalPath)) writing.Begin(plan);
        for (int i = 0; i < device.Count; i++)
        {
            if (removed || i != 33) device.Apply(Rule(i, 0));
            if (batchSize == 32 && i < 32 || removed && i != 33) device.Apply(Remove(i, 1));
        }
        using var client = new RouterClient(Address, device);
        using var journal = new ApplyJournal(JournalPath);
        var preview = await journal.InspectAsync(client, device.Saved, default);
        Assert.Equal("JournalRollback", preview!.Message);
        Assert.Empty(device.Writes);
        var progress = new List<int>();
        var restored = await journal.InspectAsync(client, device.Saved, default, preview, progress.Add);
        Assert.Equal("JournalOriginal", restored!.Message);
        Assert.Equal(preview.Commands, device.Writes.SelectMany(w => w));
        Assert.Equal(checkpoints, progress);
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.Equal(plan.Baseline, device.Saved);
    }

    [Fact]
    public async Task Interrupted_ping_after_a_full_addition_is_undone_separately_before_batch_rollback()
    {
        var device = new Device(33);
        var plan = Plan(device, probe: true);
        using (var writing = new ApplyJournal(JournalPath)) writing.Begin(plan);
        for (int i = 0; i < 32; i++) device.Apply(Rule(i, 0));
        const string probe = "ip route 8.8.8.8/32 Wireguard0";
        device.Apply(probe);
        using var client = new RouterClient(Address, device);
        using var journal = new ApplyJournal(JournalPath);
        var preview = await journal.InspectAsync(client, device.Saved, default);
        Assert.Equal("JournalRollback", preview!.Message);
        Assert.Empty(device.Writes);
        var result = await journal.InspectAsync(client, device.Saved, default, preview);
        Assert.Equal("JournalOriginal", result!.Message);
        Assert.Equal(2, device.Writes.Count);
        Assert.Equal("no " + probe, Assert.Single(device.Writes[0]));
        Assert.Equal(Enumerable.Range(0, 32).Reverse().Select(i => Remove(i, 0)), device.Writes[1]);
        Assert.True(plan.MatchesSnapshot(device.Running));
        Assert.Equal(plan.Baseline, device.Saved);
    }

    [Fact]
    public void Recovery_rejects_later_phases_after_gaps_and_probes_outside_approved_checkpoints()
    {
        var device = new Device(33);
        var hashes = RouterClient.RouteStepHashes(Plan(device, probe: true)).ToArray();
        const string probe = "ip route 8.8.8.8/32 Wireguard0";
        string[]? Preview(string running) => RouterClient.PreviewInterruptedRoutes(device.Saved, running, hashes);
        Assert.Equal(["no " + probe], Preview(device.Running + "\n" + probe)!);
        device.Apply(Rule(1, 0));
        Assert.Equal([Remove(1, 0)], Preview(device.Running)!);
        Assert.Null(Preview(device.Running + "\n" + probe));
        Assert.Null(Preview(device.Running + "\n" + Rule(32, 0)));
        var added = device.Saved + "\n" + string.Join('\n', Enumerable.Range(0, 32).Select(i => Rule(i, 0)));
        Assert.Equal("no " + probe, Preview(added + "\n" + probe)![0]);
        Assert.Null(Preview(added.Replace(Rule(0, 1), "") + "\n" + probe));
        var legacy = hashes.Select(h => h.Replace("probe-before-remove:", "probe:")).ToArray();
        Assert.Null(RouterClient.PreviewInterruptedRoutes(device.Saved, added + "\n" + probe, legacy));
        Assert.Equal(["no " + probe], RouterClient.PreviewInterruptedRoutes(device.Saved, device.Saved + "\n" + probe, legacy)!);
        device.Apply(Remove(1, 1));
        Assert.Null(Preview(device.Running));
        for (int i = 0; i < 33; i++)
        {
            if (i == 1) continue;
            device.Apply(Rule(i, 0));
            device.Apply(Remove(i, 1));
        }
        Assert.Equal("no " + probe, Preview(device.Running + "\n" + probe)![0]);
    }

    private sealed class Device(int count, string? fault = null) : HttpMessageHandler
    {
        private static string Configuration(IEnumerable<string> routes) => Header + "\n" + string.Join('\n', routes);
        private static IEnumerable<string> Initial(int size) => Enumerable.Range(0, size).Select(i => Rule(i, 1));
        private readonly HashSet<string> routes = Initial(count).ToHashSet();
        private string? lastRead;
        public int Count => count;
        public string Saved { get; private set; } = Configuration(Initial(count));
        public string Running => Configuration(routes);
        public List<string[]> Writes { get; } = [];
        public int Requests { get; private set; }
        public int ActiveReads { get; private set; }
        public int StatusReads { get; private set; }

        public void Apply(string command)
        {
            if (command == Save) Saved = Running;
            else if (command.StartsWith("no ip route "))
                Assert.Equal(1, routes.RemoveWhere(row => row == command[3..] ||
                    row.StartsWith(command[3..] + " ", StringComparison.Ordinal)));
            else Assert.True(routes.Add(command));
        }

        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
        private static object Reply(string status) => new { parse = new { status = new[] { new { status } } } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/ci/startup-config.txt": return new(HttpStatusCode.OK) { Content = new StringContent(Saved) };
                case "/rci/show/running-config":
                    lastRead = Running;
                    return Json(new { message = lastRead.ReplaceLineEndings("\n").Split('\n') });
                case "/rci/show/interface":
                    StatusReads++;
                    if (fault == "missing-second" && Writes.Count == 3) return new(HttpStatusCode.NotFound);
                    bool online = !(fault == "offline-after-add" && Writes.Count == 1 ||
                        fault == "offline-second" && Writes.Count == 3);
                    return Json(new Dictionary<string, object> { ["Wireguard0"] = new { id = "Wireguard0", type = "Wireguard",
                        state = "up", connected = "yes", link = "up",
                        wireguard = new { status = "up", peer = new[] { new { online, via = "ISP" } } } } });
                case "/rci/show/ip/route":
                    ActiveReads++;
                    return Json(routes.Where(line => fault is not ("inactive" or "partial-rollback") || Writes.Count != 4 || line != Rule(34, 0))
                        .Where(line => fault != "previous-path-lost" || Writes.Count != 4 || line != Rule(1, 0))
                        .Where(line => fault != "service-path" || Writes.Count != 1 || !line.Contains("203.0.113.0/32"))
                        .Where(line => fault != "inactive-aggregate" || Writes.Count != 1 || !line.Contains("203.0.0.0/24"))
                        .Select(line => line.Split(' ')).Select(parts => new { destination = parts[2], @interface = parts[3], metric = 10 }).ToArray());
                case "/rci/":
                    Assert.Equal(HttpMethod.Post, request.Method);
                    Assert.Equal(Running, lastRead);
                    lastRead = null;
                    using (var doc = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var body = doc!.RootElement;
                        if (body.ValueKind == JsonValueKind.Object)
                        {
                            var command = body.GetProperty("parse").GetString()!;
                            Writes.Add([command]);
                            Apply(command);
                            return Json(Reply("message"));
                        }
                        var batch = body.EnumerateArray().Select(entry => entry.GetProperty("parse").GetString()!).ToArray();
                        Assert.InRange(batch.Length, 2, Count == 0 ? 32 : Count);
                        Assert.True(request.Content!.Headers.ContentLength > 0);
                        Assert.All(batch, c => Assert.Equal(batch[0].StartsWith("no "), c.StartsWith("no ")));
                        Assert.DoesNotContain(Save, batch);
                        Writes.Add(batch);
                        if (fault == "too-large") return new(HttpStatusCode.RequestEntityTooLarge);
                        bool skip = Writes.Count == 1 && fault == "lost-all" ||
                            Writes.Count == 3 && fault is ("partial-add" or "lost-add" or "lost-optimized-removal") ||
                            Writes.Count == 4 && fault is ("partial-delete" or "lost-delete") ||
                            Writes.Count == 5 && fault == "partial-rollback";
                        for (int i = 0; i < batch.Length; i++)
                            if (i != 1 || !skip) Apply(batch[i]);
                        if (skip && fault!.StartsWith("lost")) throw new HttpRequestException();
                        if (Writes.Count == 3 && fault == "drift") routes.Add("ip route 192.0.2.4/32 ISP");
                        if (Writes.Count == 3 && fault == "wrong-response") return Json(Reply("message"));
                        var failingWrite = Count == 0 ? 2 : 3;
                        if (Writes.Count == failingWrite && fault == "short-response") return Json(new[] { Reply("message") });
                        return Json(batch.Select((_, i) => Reply(Writes.Count == failingWrite && i == 1 && fault == "error-status"
                            ? "error" : "message")).ToArray());
                    }
                default: throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
        }
    }
}
