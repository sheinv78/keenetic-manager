using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class TunnelDnsTransferTests : IDisposable
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    private string Journal => Path.Combine(folder.FullName, "transfer.db");
    public void Dispose() => folder.Delete(true);

    private const string Header = """
        interface Wireguard0
            description Amsterdam
            rename NL
            wireguard peer demo
                endpoint 198.51.100.1:2345
                allow-ips 0.0.0.0/0
            !
            up
        !
        interface Wireguard1
            description London
            rename UK
            up
        !
        interface ISP
            ip global 100
        !
        object-group fqdn Music
            description "Music and video"
            include music.example
            include 203.0.113.0/25
            exclude private.music.example
        exit
        object-group fqdn Work include work.example
        object-group fqdn News include news.example
        object-group fqdn Office include office.example
        object-group fqdn Unbound include untouched.example
        """;
    private const string Route = "dns-proxy route object-group ";
    private const string RemoveMusic = "no " + Route + "Music Wireguard1";
    private const string AddMusic = Route + "Music Wireguard0 auto reject";
    private const string RemoveWork = "no " + Route + "Work Wireguard1";
    private const string AddWork = Route + "Work Wireguard0";
    private const string Save = "system configuration save";

    [Fact]
    public async Task Ordinary_ipv4_plans_use_the_same_dns_comparison_as_tunnel_transfers()
    {
        var device = new Device(0);
        using var client = new RouterClient(Address, device);
        var draft = await client.ReadLiveDraftAsync(device.Saved, default);
        Assert.Null(draft.InitialDifference);
        Assert.True(draft.MatchesSnapshot(device.Saved));
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard1"));
        await client.CheckPlanSnapshotAsync(draft, default);
        Assert.Empty(device.Writes);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(["ip route 203.0.113.42/32 Wireguard1", Save], device.Writes);
        Assert.True(new RouteDraft(Address, device.Running).MatchesSnapshot(saved));
    }

    [Fact]
    public void Alternate_dns_notation_does_not_hide_changes_to_settings_lists_or_targets()
    {
        var device = new Device(0);
        var draft = new RouteDraft(Address, device.Saved);
        Assert.True(draft.MatchesSnapshot(device.Running));
        foreach (var changed in new[]
        {
            device.Running.Replace("Music Wireguard1", "Music Wireguard0"),
            device.Running.Replace("auto reject", "auto"),
            device.Running.Replace("music.example", "other.example"),
            device.Running.Replace("Music and video", "Video"),
            device.Running + "\n" + Route + "Music Wireguard1 auto reject",
            device.Running + "\ndns-proxy\n    debug\nexit",
            device.Running + "\ninterface OpenVPN0\n    rename UK\nexit",
            device.Running + "\ndns-proxy\nexit",
            device.Running + "\n" + Rule(0, 1)
        })
            Assert.False(draft.MatchesSnapshot(changed));
    }

    [Fact]
    public void First_difference_skips_equivalent_dns_blocks_and_preserves_source_line_numbers()
    {
        var device = new Device(2);
        var saved = device.Saved + "\nhostname first";
        var running = device.Running + "\nhostname second";
        var draft = RouteDraft.FromRouter(Address, saved, running);
        Assert.Equal(new SnapshotDifference(
            new(saved.Count(c => c == '\n') + 1, "hostname"),
            new(running.Count(c => c == '\n') + 1, "hostname")), draft.InitialDifference);
    }

    private static readonly string[] DnsCommands = [RemoveMusic, AddMusic, RemoveWork, AddWork];
    private static string Prefix(int n) => $"100.64.{n / 256}.{n % 256}/32";
    private static string Rule(int n, int exit) => $"ip route {Prefix(n)} Wireguard{exit} auto !KM:Work";
    private static string Remove(int n, int exit) => $"no ip route {Prefix(n)} Wireguard{exit}";
    private static RouteDraft Plan(Device device)
    {
        var draft = new RouteDraft(Address, device.Saved);
        var result = draft.StageTunnelTransfer("Wireguard1", "Wireguard0", new(true, true));
        Assert.Null(result.Issue);
        Assert.Equal(device.OldCount + 2, result.Count);
        Assert.Equal(result.Count, draft.PlanCount);
        Assert.Equal(2, draft.Transfer!.Dns.Count);
        return draft;
    }

    [Theory]
    [InlineData(0, 1499)]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(33, 0)]
    [InlineData(3, 1496)]
    [InlineData(1499, 0)]
    public async Task Moves_only_source_bindings_and_ipv4_in_a_single_verified_plan(int old, int moved)
    {
        var device = new Device(old, moved);
        var draft = Plan(device);
        Assert.Equal(old, draft.Changes.Count);
        Assert.Equal(["Music", "Work"], draft.Transfer!.Dns.Select(d => d.Id));
        using var client = new RouterClient(Address, device);
        var progress = new List<TransferProgress>();
        var saved = await ApplyJournal.ApplyAsync(Journal, client, draft, _ => { }, default, progress.Add);
        Assert.Equal(new TransferProgress(old + 2, old + 2), progress[^1]);
        Assert.All(progress, p => Assert.Equal(old + 2, p.Total));
        Assert.Equal(2 * old + 5, device.Writes.Count);
        Assert.Equal([.. DnsCommands, Save], device.Writes.TakeLast(5));
        Assert.Single(device.Writes, command => command == Save);
        var current = new RouteDraft(Address, saved);
        Assert.Empty(current.TunnelRoutes("Wireguard1"));
        Assert.Empty(current.TunnelDnsRoutes("Wireguard1"));
        Assert.Equal("VpnNoRoutes", current.StageTunnelTransfer("Wireguard1", "Wireguard0", new(true, true)).Issue);
        Assert.Equal(old + moved, current.TunnelRoutes("Wireguard0").Count);
        Assert.Equal(new DnsRouteBinding("Wireguard0", true, true), current.DnsLists.Find("Music")!.Route);
        Assert.Equal(new DnsRouteBinding("Wireguard0", false, false), current.DnsLists.Find("Work")!.Route);
        foreach (var id in new[] { "News", "Office", "Unbound" })
            Assert.True(draft.DnsLists.Find(id)!.Matches(current.DnsLists.Find(id)));
        Assert.Contains(Header.ReplaceLineEndings("\n"), saved.ReplaceLineEndings("\n"));
        Assert.DoesNotContain(device.Writes, c => c.Contains("object-group fqdn") || c.StartsWith("interface "));
    }

    [Theory]
    [InlineData("dns-proxy route object-group Music UK metric 25")]
    [InlineData("dns-proxy route object-group Music UK auto\ninterface OpenVPN0\n    rename UK\nexit")]
    [InlineData("dns-proxy route object-group Music \"UK\" auto")]
    [InlineData("dns-proxy route object-group Music Wireguard1 auto\ndns-proxy route object-group Music ISP")]
    [InlineData("dns-proxy route object-group Music ISP\ndns-proxy route object-group Music UK auto")]
    [InlineData("dns-proxy route object-group Unknown UK auto")]
    [InlineData("dns-proxy route object-group Music UK auto\npermit ip object-group fqdn Music any")]
    [InlineData("ip policy Test\n    dns-proxy route object-group Music UK auto\nexit")]
    public void Unsupported_source_rule_blocks_the_whole_plan_before_writing(string route)
    {
        var draft = new RouteDraft(Address, Header + "\n" + Rule(0, 1) + "\n" + route);
        Assert.Equal("VpnDnsConflict", draft.StageTunnelTransfer("Wireguard1", "Wireguard0", new(true, true)).Issue);
        Assert.Null(draft.Transfer);
        Assert.Empty(draft.Changes);
        Assert.Equal(0, draft.PlanCount);
    }

    [Theory]
    [InlineData("192.0.2.0/24", "VpnProtected")]
    [InlineData("198.51.100.1", "VpnEndpointConflict")]
    [InlineData("203.0.114.0/24", "VpnCoverage")]
    public void Explicit_dns_networks_share_ipv4_preflight_protections(string network, string issue)
    {
        var draft = new RouteDraft(Address, Header.Replace("0.0.0.0/0", "203.0.113.0/24")
            .Replace("203.0.113.0/25", network) + "\n" + Route + "Music UK auto");
        Assert.Equal(issue, draft.StageTunnelTransfer("Wireguard1", "Wireguard0", new(true, false)).Issue);
        Assert.Equal(0, draft.PlanCount);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("lost-remove")]
    [InlineData("lost-add")]
    [InlineData("offline")]
    public async Task Failed_dns_move_reverses_dns_and_ipv4_without_saving_or_repeating_the_failed_request(string fault)
    {
        var device = new Device(33, fault: fault);
        var draft = Plan(device);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(Journal, client, draft, _ => { }, default));
        Assert.Equal(RouterError.TransferRestored, error.Kind);
        Assert.Equal(draft.Baseline, device.Saved);
        Assert.True(new RouterClient.ConfigurationState(device.Saved, true).Matches(device.Running));
        Assert.DoesNotContain(Save, device.Writes);
        Assert.Equal(device.Writes.Count, device.Writes.Distinct().Count());
        Assert.Contains(Route + "Music Wireguard1 auto reject", device.Writes);
        Assert.Contains(Rule(0, 1), device.Writes);
        if (fault == "lost-remove") Assert.DoesNotContain(AddWork, device.Writes);
        using var journal = new ApplyJournal(Journal);
        Assert.Null(await journal.InspectAsync(client, device.Saved, default));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(2, 3)]
    [InlineData(2, 4)]
    public async Task Restart_after_one_or_both_dns_commands_requires_an_exact_rollback_preview(int ipv4, int sent)
    {
        var device = new Device(ipv4);
        var draft = Plan(device);
        using (var journal = new ApplyJournal(Journal)) journal.Begin(draft);
        for (int i = 0; i < ipv4; i++)
        {
            device.Apply(Rule(i, 0));
            device.Apply(Remove(i, 1));
        }
        foreach (var command in DnsCommands.Take(sent)) device.Apply(command);
        using var client = new RouterClient(Address, device);
        using var reopened = new ApplyJournal(Journal);
        var preview = await reopened.InspectAsync(client, device.Saved, default);
        Assert.Equal("JournalRollback", preview!.Message);
        Assert.Equal(2 * ipv4 + sent, preview.Commands!.Length);
        Assert.Empty(device.Writes);
        var result = await reopened.InspectAsync(client, device.Saved, default, preview);
        Assert.Equal("JournalOriginal", result!.Message);
        Assert.Equal(preview.Commands, device.Writes);
        Assert.True(new RouterClient.ConfigurationState(device.Saved, true).Matches(device.Running));
        Assert.Equal(draft.Baseline, device.Saved);
    }

    [Fact]
    public void Cannot_restore_out_of_order_or_modified_dns_rules()
    {
        var device = new Device(2);
        var hashes = RouterClient.RouteStepHashes(Plan(device)).ToArray();
        Assert.DoesNotContain(hashes, line => line.Contains("Music") || line.Contains("Work"));
        device.Apply(RemoveMusic);
        Assert.Null(RouterClient.PreviewInterruptedRoutes(device.Saved, device.Running, hashes));
        for (int i = 0; i < 2; i++)
        {
            device.Apply(Rule(i, 0));
            device.Apply(Remove(i, 1));
        }
        device.Apply(AddMusic);
        Assert.NotNull(RouterClient.PreviewInterruptedRoutes(device.Saved, device.Running, hashes));
        foreach (string changed in new[] { device.Running.Replace(AddMusic, AddMusic.Replace(" reject", "")),
            device.Running.Replace("private.music.example", "modified.example"),
            device.Running.Replace("News ISP auto", "News Wireguard0 auto") })
            Assert.Null(RouterClient.PreviewInterruptedRoutes(device.Saved, changed, hashes));
    }

    [AvaloniaTheory]
    [InlineData("ru", 0)]
    [InlineData("en", 0)]
    [InlineData("ru", 2)]
    [InlineData("en", 2)]
    public async Task Wizard_shows_dns_only_and_combined_transfer_as_one_confirmation(string language, int old)
    {
        var device = new Device(old, old == 0 ? 1499 : 0);
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var window = new MainWindow(path, address => new RouterClient(address, device)) { Height = 800 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "demo";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, deadline.Token);
            Find<Button>("VpnPageButton").Press();
            var card = window.TunnelCard("Wireguard1");
            Assert.Equal(2, card.DnsRouteCount);
            Assert.Contains("DNS — 2", card.Routes.Text);
            Find<Button>("VpnStartTransfer").Press();
            var from = Find<ComboBox>("VpnFrom");
            from.SelectedItem = from.Items.OfType<WireGuardTunnel>().Single(t => t.Name == "Wireguard1");
            Assert.True(Find<Button>("VpnStage").IsVisible);
            Assert.True(Find<TextBlock>("VpnDnsNotice").IsVisible);
            if (old == 0)
                Assert.Contains(language == "ru" ? "только оставшиеся" : "Only the remaining", Find<TextBlock>("VpnDnsNotice").Text);
            Assert.Equal(old > 1, Find<WrapPanel>("VpnBatchOptions").IsVisible);
            string scenario = old == 0 ? "dns" : "mixed";
            await DocumentationTests.CaptureAfterLayoutAsync(window, $"vpn-transfer-{scenario}-{language}");
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, deadline.Token);
            var rows = Find<ListBox>("PlanList").Items.OfType<PlanRow>().ToArray();
            Assert.Equal(old + 2, rows.Length);
            Assert.All(rows, row => Assert.False(row.CanUndo));
            Assert.Equal(RemoveMusic + "\n" + AddMusic, rows[^2].Commands);
            Assert.Contains("Music and video", rows[^2].Description);
            Assert.Contains("DNS — 2", Find<TextBlock>("PlanTarget").Text);
            await DocumentationTests.CaptureAfterLayoutAsync(window, $"vpn-plan-{scenario}-{language}");
            Assert.Empty(device.Writes);
            Find<Button>("CancelTransferButton").Press();
            Assert.Empty(Find<ListBox>("PlanList").Items);
            Assert.Empty(device.Writes);
            Find<Button>("VpnStartTransfer").Press();
            from.SelectedItem = from.Items.OfType<WireGuardTunnel>().Single(t => t.Name == "Wireguard1");
            Find<Button>("VpnStage").Press();
            while (!Find<Grid>("PlanPage").IsVisible) await Task.Delay(10, deadline.Token);
            Find<Button>("ApplyPlanButton").Press();
            while (Find<ListBox>("PlanList").ItemCount != 0) await Task.Delay(10, deadline.Token);
            Assert.Equal([.. DnsCommands, Save], device.Writes.TakeLast(5));
            Find<Button>("VpnPageButton").Press();
            Assert.Equal(0, window.TunnelCard("Wireguard1").RouteCount);
            Assert.Equal(3, window.TunnelCard("Wireguard0").DnsRouteCount);
        }
        finally { window.Close(); }
    }

    [Fact]
    public async Task External_edit_to_list_stops_the_plan_and_blocks_automatic_recovery()
    {
        var device = new Device(2, fault: "drift");
        var draft = Plan(device);
        using var client = new RouterClient(Address, device);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(Journal, client, draft, _ => { }, default));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal(AddMusic, device.Writes[^1]);
        using var journal = new ApplyJournal(Journal);
        Assert.Equal("JournalConflict", (await journal.InspectAsync(client, device.Saved, default))!.Message);
        Assert.Equal(draft.Baseline, device.Saved);
    }

    [Fact]
    public async Task Lost_save_response_is_recognized_from_both_snapshots_without_rollback()
    {
        var device = new Device(2, fault: "save-lost");
        var draft = Plan(device);
        using var client = new RouterClient(Address, device);
        await Assert.ThrowsAsync<RouterException>(() => ApplyJournal.ApplyAsync(Journal, client, draft, _ => { }, default));
        using var journal = new ApplyJournal(Journal);
        Assert.Equal("JournalSaved", (await journal.InspectAsync(client, device.Saved, default))!.Message);
        Assert.Equal(Save, device.Writes[^1]);
        Assert.Single(device.Writes, c => c == Save);
    }

    private sealed class Device : HttpMessageHandler
    {
        private readonly string? fault;
        private readonly HashSet<string> routes = [];
        private readonly Dictionary<string, string> bindings = new()
        {
            ["Music"] = "Wireguard1 auto reject", ["Work"] = "Wireguard1", ["News"] = "ISP auto", ["Office"] = "Wireguard0 auto"
        };
        public int OldCount { get; }
        public string Saved { get; private set; }
        public List<string> Writes { get; } = [];
        public string Running => (fault == "drift" && Writes.Contains(AddMusic)
            ? Header.Replace("private.music.example", "other.example") : Header) + "\n" +
            string.Join('\n', routes) + "\n" + string.Join('\n', bindings.Select(p => Route + p.Key + " " + p.Value));
        private string Startup => Header + "\n" + string.Join('\n', routes) + "\ndns-proxy\n" +
            string.Join('\n', bindings.Reverse().Select(p => $"    route object-group {p.Key} {p.Value}"
                .Replace("Wireguard1", "UK").Replace("Wireguard0", "NL"))) + "\nexit";

        public Device(int old, int moved = 0, string? fault = null)
        {
            this.fault = fault;
            OldCount = old;
            for (int i = 0; i < old + moved; i++) routes.Add(Rule(i, i < old ? 1 : 0));
            Saved = Startup;
        }

        public void Apply(string command)
        {
            if (command == Save) Saved = Startup;
            else if (command.StartsWith("no " + Route))
            {
                var parts = command.Split(' ');
                Assert.True(bindings.Remove(parts[4], out var old));
                Assert.Equal(parts[5], old!.Split(' ')[0]);
            }
            else if (command.StartsWith(Route))
            {
                var parts = command[Route.Length..].Split(' ', 2);
                bindings.Add(parts[0], parts[1]);
            }
            else if (command.StartsWith("no ip route "))
                Assert.Equal(1, routes.RemoveWhere(rule => rule.StartsWith(command[3..] + " ")));
            else if (command.StartsWith("ip route ")) Assert.True(routes.Add(command));
            else throw new InvalidOperationException(command);
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        private static object Ok() => new { parse = new { status = new[] { new { status = "message" } } } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": return new(HttpStatusCode.OK);
                case "/ci/startup-config.txt": return new(HttpStatusCode.OK) { Content = new StringContent(Saved) };
                case "/rci/show/running-config": return Json(new { message = Running.ReplaceLineEndings("\n").Split('\n') });
                case "/rci/show/interface":
                    return Json(new Dictionary<string, object> { ["Wireguard0"] = new { id = "Wireguard0", type = "Wireguard", state = "up", link = "up",
                        connected = "yes", wireguard = new { status = "up", peer = new[] {
                            new { online = fault != "offline" || !Writes.Contains(AddMusic), via = "ISP" } } } } });
                case "/rci/show/ip/route":
                    return Json(routes.Select(r => r.Split(' ')).Select(parts =>
                        new { destination = parts[2], @interface = parts[3] }).ToArray());
                case "/rci/":
                    using (var doc = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var body = doc!.RootElement;
                        if (body.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in body.EnumerateArray())
                            {
                                var text = item.GetProperty("parse").GetString()!;
                                Assert.Contains("ip route ", text);
                                Writes.Add(text);
                                Apply(text);
                            }
                            return Json(Enumerable.Range(0, body.GetArrayLength()).Select(_ => Ok()).ToArray());
                        }
                        var command = body.GetProperty("parse").GetString()!;
                        Writes.Add(command);
                        if (fault == "refused" && command == AddWork) return new(HttpStatusCode.BadRequest);
                        Apply(command);
                        if (fault == "lost-remove" && command == RemoveWork || fault == "lost-add" && command == AddWork ||
                            fault == "save-lost" && command == Save) throw new HttpRequestException();
                        return Json(Ok());
                    }
                default: throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
        }
    }
}
