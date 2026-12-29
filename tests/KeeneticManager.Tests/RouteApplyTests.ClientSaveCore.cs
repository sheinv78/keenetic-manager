using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KeeneticManager.Core.Router;
using Xunit;

namespace KeeneticManager.Tests;

public partial class RouteApplyTests
{
    private static readonly Uri RegistrationOrigin = new("http://192.168.77.1");
    private static readonly Uri RemoteRegistrationOrigin = new("https://router.example.org:8443");

    [Fact]
    public void Registration_requires_one_new_device_and_only_settings_for_that_device()
    {
        const string mac = "02:00:00:00:00:02";
        const string permit = "    host " + mac + " permit\n";
        const string priority = "    host " + mac + " priority 3\n";
        bool Eligible(string running) => RouteDraft.FromRouter(RegistrationOrigin, SavedClients, running).CanSaveClientRegistration;

        Assert.True(Eligible(LiveClients));
        Assert.True(Eligible(LiveClients.Replace(permit + priority, "")));
        Assert.False(Eligible(LiveClients.Replace(mac, "02:00:00:00:00:01")));
        Assert.False(Eligible(LiveClients.Replace(permit, permit + permit)));
        Assert.False(Eligible(LiveClients.Replace(priority, "    host 02:00:00:00:00:03 priority 3\n")));
        Assert.False(Eligible(LiveClients.Replace(priority, "    policy Home permit\n")));
        Assert.False(Eligible(LiveClients.Replace("ip hotspot", "known host \"Second\" 02:00:00:00:00:03\nip hotspot")));
        Assert.False(Eligible(LiveClients.Replace(Other, Remove)));
        Assert.False(Eligible(LiveClients.Replace("interface Wireguard2\nexit\ninterface Wireguard3",
            "interface Wireguard3\nexit\ninterface Wireguard2")));
        var draft = RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients);
        Assert.False(draft.CanPrepareClientSave);
        Assert.Throws<RouterException>(() => draft.ClientRegistrationSnapshot());
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));
        Assert.False(draft.CanSaveClientRegistration);
        Assert.True(draft.CanPrepareClientSave);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("already-saved")]
    [InlineData("already-saved-countdown")]
    [InlineData("remote")]
    [InlineData("not-gateway")]
    [InlineData("stale-saved")]
    [InlineData("stale-live")]
    [InlineData("enabled")]
    [InlineData("countdown")]
    [InlineData("unavailable")]
    public async Task Checking_a_plan_with_client_settings_never_saves_or_unlocks_apply(string mode)
    {
        var router = new RegistrationRouter(mode);
        using var client = router.Client();
        var plan = RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients);
        Assert.True(plan.StageAddition("203.0.113.42", "Wireguard3"));
        var check = client.CheckPlanSnapshotAsync(plan, default);
        if (mode is "accepted" or "already-saved" or "not-gateway") await check;
        else await Assert.ThrowsAsync<RouterException>(() => check);
        Assert.True(plan.CanPrepareClientSave);
        Assert.Equal(SavedClients, plan.SavedBaseline);
        await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(plan, null, default));
        Assert.Empty(router.Events);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("already-saved")]
    public async Task Verified_client_save_preserves_the_plan_and_requires_new_preflight(string mode)
    {
        var plan = RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients);
        Assert.True(plan.StageAddition("203.0.113.42", "Wireguard3"));
        var change = Assert.Single(plan.Changes);
        var registration = plan.ClientRegistrationSnapshot();
        Assert.True(registration.CanSaveClientRegistration);
        Assert.Empty(registration.Changes);
        var router = new RegistrationRouter(mode);
        using var client = router.Client();
        var confirmed = await client.SaveClientRegistrationAsync(registration, router.Backup, router.Submitting, default);
        plan.AcceptClientSave(confirmed);
        Assert.Same(change, Assert.Single(plan.Changes));
        Assert.Equal(LiveClients, plan.Baseline);
        Assert.Equal(confirmed.SavedBaseline, plan.SavedBaseline);
        Assert.Null(plan.InitialDifference);
        Assert.Empty(plan.InitialGroups);
        Assert.Null(plan.ClientMacSuffix);
        Assert.Throws<RouterException>(() => plan.AcceptClientSave(confirmed));

        var device = new TestRouter(baseline: LiveClients, initialRunning: LiveClients + "\nhostname changed");
        using var apply = new RouterClient(RegistrationOrigin, device);
        await Assert.ThrowsAsync<RouterException>(() => apply.ApplyRoutesAsync(plan, null, default));
        Assert.Empty(device.Commands);
        device.Running = LiveClients;
        var result = await apply.ApplyRoutesAsync(plan, null, default);
        Assert.Equal([NewRoute, RouterClient.SaveCommand], device.Commands);
        Assert.Equal(LiveClients + "\n" + NewRoute, result);
    }

    [Fact]
    public void Client_save_cannot_clear_mixed_differences_or_accept_an_unrelated_snapshot()
    {
        var mixed = RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients + "\nhostname changed");
        Assert.True(mixed.StageAddition("203.0.113.42", "Wireguard3"));
        Assert.Throws<RouterException>(() => mixed.ClientRegistrationSnapshot());
        Assert.Throws<RouterException>(() => mixed.AcceptClientSave(new(RegistrationOrigin, mixed.Baseline)));
        var plan = RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients);
        Assert.True(plan.StageAddition("203.0.113.42", "Wireguard3"));
        Assert.Throws<RouterException>(() => plan.AcceptClientSave(new(Address, LiveClients)));
        Assert.Throws<RouterException>(() => plan.AcceptClientSave(new(RegistrationOrigin, SavedClients)));
        Assert.Throws<RouterException>(() => plan.AcceptClientSave(plan.ClientRegistrationSnapshot()));
        var staged = new RouteDraft(RegistrationOrigin, LiveClients);
        Assert.True(staged.StageAddition("203.0.113.42", "Wireguard3"));
        Assert.Throws<RouterException>(() => plan.AcceptClientSave(staged));
        Assert.True(plan.CanPrepareClientSave);
        Assert.Equal(SavedClients, plan.SavedBaseline);
    }

    [Theory]
    [InlineData("remote")]
    [InlineData("stale-saved")]
    [InlineData("stale-live")]
    [InlineData("enabled")]
    [InlineData("countdown")]
    [InlineData("unavailable")]
    [InlineData("backup-error")]
    [InlineData("running-during-backup")]
    [InlineData("already-saved-countdown")]
    [InlineData("startup-during-backup")]
    [InlineData("protection-during-backup")]
    public async Task Registration_preflight_never_submits_on_failure(string mode)
    {
        var router = new RegistrationRouter(mode);
        using var client = router.Client();
        var draft = RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients);
        var error = await Record.ExceptionAsync(() => client.SaveClientRegistrationAsync(draft, router.Backup, router.Submitting, default));
        Assert.True(error is RouterException or InvalidDataException);
        if (mode == "backup-error" || mode.EndsWith("-during-backup", StringComparison.Ordinal))
            Assert.Contains("backup", router.Events);
        Assert.DoesNotContain("submitting", router.Events);
        Assert.DoesNotContain("save", router.Events);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("not-gateway")]
    [InlineData("already-saved")]
    [InlineData("lost-response")]
    [InlineData("changed-after-save")]
    public async Task Registration_uses_one_save_at_most_and_checks_the_final_pair(string mode)
    {
        var router = new RegistrationRouter(mode);
        using var client = router.Client();
        var draft = RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients);
        var save = client.SaveClientRegistrationAsync(draft, router.Backup, router.Submitting, default);
        if (mode is "lost-response" or "changed-after-save")
            await Assert.ThrowsAsync<RouterException>(() => save);
        else
        {
            var result = await save;
            Assert.Null(result.InitialDifference);
            Assert.True(result.MatchesSnapshot(LiveClients));
        }
        if (mode == "already-saved") Assert.Empty(router.Events);
        else Assert.Equal(["backup", "submitting", "save"], router.Events);
    }

    [Theory]
    [InlineData("http://10.1.2.3", true)]
    [InlineData("http://172.31.0.2:8080", true)]
    [InlineData("https://router.example.org:8443", true)]
    [InlineData("http://192.0.2.1", false)]
    [InlineData("http://172.32.0.2", false)]
    [InlineData("http://router.example.org", false)]
    public async Task Local_client_save_is_limited_to_private_ipv4_or_https(string address, bool allowed)
    {
        var origin = new Uri(address);
        var router = new RegistrationRouter("accepted");
        using var client = new RouterClient(origin, router) { LocalGateways = () => [] };
        var draft = RouteDraft.FromRouter(origin, SavedClients, LiveClients);
        var save = client.SaveClientRegistrationAsync(draft, router.Backup, router.Submitting, default);
        if (allowed)
        {
            Assert.Null((await save).InitialDifference);
            Assert.Equal(["backup", "submitting", "save"], router.Events);
        }
        else
        {
            await Assert.ThrowsAsync<RouterException>(() => save);
            Assert.Empty(router.Events);
        }
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("missing")]
    [InlineData("http")]
    [InlineData("same-client")]
    [InlineData("wrong-origin")]
    [InlineData("stale-saved")]
    [InlineData("stale-live")]
    [InlineData("already-saved")]
    [InlineData("enabled")]
    [InlineData("countdown")]
    [InlineData("unavailable")]
    public async Task Remote_client_save_requires_independent_matching_https_reads_before_submission(string mode)
    {
        var original = new RegistrationRouter("accepted");
        var fresh = new RegistrationRouter(mode);
        var origin = mode == "http" ? new Uri("http://router.example.org:8080") : RemoteRegistrationOrigin;
        int connections = 0;
        RouterClient? current = null;
        RouterClient Connect()
        {
            connections++;
            if (mode == "same-client") return current!;
            var other = mode == "wrong-origin" ? new Uri("https://router.example.org:8444") : origin;
            return new RouterClient(other, fresh);
        }
        using var client = new RouterClient(origin, original, freshConnection: mode == "missing" ? null : Connect)
            { RemoteManagement = true };
        current = client;
        var plan = RouteDraft.FromRouter(origin, SavedClients, LiveClients);
        Assert.True(plan.StageAddition("203.0.113.42", "Wireguard3"));
        if (mode is not ("missing" or "http"))
        {
            await client.CheckPlanSnapshotAsync(plan, default);
            Assert.Equal(0, connections);
            Assert.Empty(original.Events);
            Assert.Empty(fresh.Reads);
        }
        void Submitting()
        {
            Assert.Equal("accepted", mode);
            Assert.Contains("/ci/startup-config.txt", fresh.Reads);
            Assert.Contains("/rci/show/running-config", fresh.Reads);
            Assert.Contains("/rci/show/last-change", fresh.Reads);
            original.Submitting();
        }
        var save = client.SaveClientRegistrationAsync(plan.ClientRegistrationSnapshot(), original.Backup, Submitting, default);
        if (mode == "accepted")
        {
            plan.AcceptClientSave(await save);
            Assert.Null(plan.InitialDifference);
            Assert.Equal(["backup", "submitting", "save"], original.Events);
        }
        else
        {
            await Assert.ThrowsAsync<RouterException>(() => save);
            Assert.DoesNotContain("submitting", original.Events);
            Assert.DoesNotContain("save", original.Events);
            Assert.True(plan.CanPrepareClientSave);
        }
        Assert.Equal(mode is "missing" or "http" ? 0 : 1, connections);
        if (mode == "wrong-origin") Assert.Empty(fresh.Reads);
        Assert.Empty(fresh.Events);
    }

    [Fact]
    public void File_transfer_keeps_client_settings_and_dns_after_preparation()
    {
        const string transfer = """
            interface Wireguard0
                wireguard peer demo
                    endpoint 198.51.100.1:2345
                    allow-ips 0.0.0.0/0
                !
                up
            !
            interface Wireguard1
                up
            !
            object-group fqdn Work include work.example
            dns-proxy route object-group Work Wireguard1 auto reject
            ip route 203.0.113.0/24 Wireguard1 auto
            """;
        var saved = SavedClients.Replace(Baseline, transfer);
        var live = LiveClients.Replace(Baseline, transfer);
        var plan = RouteDraft.FromRouter(RemoteRegistrationOrigin, saved, live);
        Assert.Equal(2, plan.StageTunnelTransfer("Wireguard1", "Wireguard0", new(true, true),
            protection: TransferProtection.Temporary, replaceStartup: true).Count);
        Assert.True(plan.CanPrepareClientSave);
        Assert.True(plan.ClientRegistrationSnapshot().CanSaveClientRegistration);
        Assert.Throws<RouterException>(() => plan.BuildTransferStartup(saved));
        plan.AcceptClientSave(RouteDraft.FromRouter(RemoteRegistrationOrigin, live, live));
        Assert.True(plan.Transfer!.ReplaceStartup);
        Assert.Single(plan.Transfer.Dns);
        Assert.Equal(live.Replace(" Wireguard1 auto", " Wireguard0 auto"), plan.BuildTransferStartup(plan.SavedBaseline));
    }

    private sealed class RegistrationRouter(string mode) : HttpMessageHandler
    {
        internal readonly List<string> Events = [];
        internal readonly List<string> Reads = [];
        internal RouterClient Client() => new(RegistrationOrigin, this)
        {
            RemoteManagement = mode == "remote",
            LocalGateways = () => mode == "not-gateway" ? [] : [new(IPAddress.Parse(RegistrationOrigin.Host), "Test adapter")]
        };

        internal void Backup(string text)
        {
            Assert.Equal(SavedClients, text);
            Events.Add("backup");
            if (mode == "backup-error") throw new InvalidDataException();
        }

        internal void Submitting() => Events.Add("submitting");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get) Reads.Add(request.RequestUri!.PathAndQuery);
            var submitted = Events.Contains("save");
            var backedUp = Events.Contains("backup");
            switch (request.Method.Method, request.RequestUri!.PathAndQuery)
            {
                case ("GET", "/ci/startup-config.txt"):
                    var saved = submitted || mode is "already-saved" or "already-saved-countdown" ? LiveClients : SavedClients;
                    if (mode == "stale-saved" || backedUp && mode == "startup-during-backup") saved += "\nhostname changed";
                    return new(HttpStatusCode.OK) { Content = new StringContent(saved) };
                case ("GET", "/rci/show/running-config"):
                    var running = LiveClients;
                    if (mode == "stale-live" || submitted && mode == "changed-after-save" ||
                        backedUp && mode == "running-during-backup") running += "\nhostname changed";
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = running.Split('\n') }) };
                case ("GET", "/rci/show/last-change"):
                    if (mode == "unavailable") return new(HttpStatusCode.NotFound);
                    var countdown = mode is "countdown" or "already-saved-countdown";
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new Dictionary<string, object>
                    {
                        ["fail-safe"] = new Dictionary<string, object>
                        {
                            ["action"] = mode == "enabled" || countdown ||
                                backedUp && mode == "protection-during-backup" ? "reboot" : "",
                            ["time-left"] = countdown ? 300 : 0,
                            ["unsaved"] = countdown, ["rollback"] = false, ["blocked"] = false
                        }
                    }) };
                case ("POST", "/rci/"):
                    Events.Add("save");
                    using (var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                        Assert.Equal(RouterClient.SaveCommand, json!.RootElement.GetProperty("parse").GetString());
                    if (mode == "lost-response") throw new HttpRequestException("Simulated interruption");
                    return new(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } })
                    };
                default: throw new InvalidOperationException();
            }
        }
    }
}
