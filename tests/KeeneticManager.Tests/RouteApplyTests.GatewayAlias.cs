using KeeneticManager.Core.Router;
using Xunit;

namespace KeeneticManager.Tests;

public partial class RouteApplyTests
{
    private const string GatewayConfig = Baseline + "\ninterface GigabitEthernet1\n    rename Uplink\n!\n";
    private const string SavedGateway = GatewayConfig + "ip route default 192.0.2.1 Uplink";
    private const string LiveGateway = GatewayConfig + "ip route 0.0.0.0/0 192.0.2.1 GigabitEthernet1";

    [Fact]
    public void Gateway_alias_is_equivalent_in_a_large_snapshot_but_keeps_both_originals()
    {
        var routes = string.Concat(Enumerable.Range(0, 663)
            .Select(i => $"ip route 10.1.{i / 256}.{i % 256}/32 Wireguard2 auto\n"));
        var prefix = new string('\n', 1034 - GatewayConfig.Count(c => c == '\n') - 663) + routes;
        var saved = prefix + SavedGateway;
        var running = prefix + LiveGateway;
        var draft = RouteDraft.FromRouter(Address, saved, running);
        Assert.Equal(666, draft.Report.Routes.Count);
        Assert.Equal(1035, draft.Report.Routes[^1].Line);
        Assert.Null(draft.InitialDifference);
        Assert.Empty(draft.InitialGroups);
        Assert.True(draft.MatchesSnapshot(saved));
        var a = new RouterClient.ConfigurationState(saved);
        var b = new RouterClient.ConfigurationState(running);
        Assert.True(a.Matches(b));
        Assert.True(b.Matches(a));
        Assert.NotEqual(a.Fingerprint(), b.Fingerprint());
        Assert.Equal(saved, draft.SavedBaseline);
        Assert.Equal(running, draft.Baseline);
    }

    [Theory]
    [InlineData("interface Uplink\n")]
    [InlineData("interface GigabitEthernet1\n")]
    [InlineData("interface GigabitEthernet2\n    rename Uplink\n")]
    [InlineData("interface GigabitEthernet2\n    rename Uplink\n    rename Backup\n")]
    public void Conflicting_or_repeated_interface_definitions_cannot_resolve_a_gateway_alias(string extra)
    {
        var draft = RouteDraft.FromRouter(Address, extra + SavedGateway, extra + LiveGateway);
        Assert.NotNull(draft.InitialDifference);
        Assert.Equal(SnapshotRouteChanges.Exit, Assert.Single(draft.InitialGroups).RouteChanges);
    }

    [Theory]
    [InlineData("default 192.0.2.1 uplink", "default 192.0.2.1 GigabitEthernet1")]
    [InlineData("default 192.0.2.1 Uplink", "default 192.0.2.2 GigabitEthernet1")]
    [InlineData("default 192.0.2.1 Uplink", "default 192.0.2.1 Wireguard2")]
    [InlineData("default 192.0.2.1 Uplink", "default 192.0.2.1 GigabitEthernet1 auto reject")]
    [InlineData("default 192.0.2.1 Uplink", "default 192.0.2.1 GigabitEthernet1 !private")]
    [InlineData("default 192.0.2.1 !Uplink", "default 192.0.2.1 !GigabitEthernet1")]
    [InlineData("default Uplink", "default GigabitEthernet1")]
    [InlineData("default 192.0.2.1  Uplink", "default 192.0.2.1 GigabitEthernet1")]
    [InlineData("default 192.0.2.1 Uplink", "default 192.0.2.1 GigabitEthernet1\nip route default 192.0.2.1 Uplink")]
    [InlineData("default 192.1 Uplink", "default 192.1 GigabitEthernet1")]
    [InlineData("default ::1 Uplink", "default ::1 GigabitEthernet1")]
    [InlineData("198.51.100.0/24 192.0.2.1 Uplink", "198.51.100.0/24 192.0.2.1 GigabitEthernet1")]
    public void Gateway_comparison_rejects_changes_or_an_unrecognised_form(string before, string after)
    {
        var draft = RouteDraft.FromRouter(Address, GatewayConfig + "ip route " + before, GatewayConfig + "ip route " + after);
        Assert.NotNull(draft.InitialDifference);
        Assert.Single(draft.InitialGroups);
        Assert.False(draft.MatchesSnapshot(draft.SavedBaseline));
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("reject")]
    [InlineData("metric")]
    public void Route_option_is_never_an_interface_reference(string option)
    {
        var draft = RouteDraft.FromRouter(Address, SavedGateway.Replace("Uplink", option), LiveGateway.Replace("Uplink", option));
        Assert.NotNull(draft.InitialDifference);
    }

    [Fact]
    public void Recovery_accounts_for_aliases_without_proposing_a_default_route_change()
    {
        var plan = RouteDraft.FromRouter(Address, SavedGateway, LiveGateway);
        Assert.True(plan.StageAddition("203.0.113.42", "Wireguard3"));
        var hashes = RouterClient.RouteStepHashes(plan).ToArray();
        var running = LiveGateway + "\n" + NewRoute;
        Assert.Equal(["no ip route 203.0.113.42/32 Wireguard3"],
            RouterClient.PreviewInterruptedRoutes(SavedGateway, running, hashes)!);
        Assert.Null(RouterClient.PreviewInterruptedRoutes(SavedGateway, running.Replace("192.0.2.1", "192.0.2.2"), hashes));
        Assert.Null(RouterClient.PreviewInterruptedRoutes(SavedGateway, running + "\nip route default 192.0.2.1 Uplink", hashes));
        Assert.Null(RouterClient.PreviewInterruptedRoutes(SavedGateway, GatewayConfig + NewRoute, hashes));
    }

    [Fact]
    public async Task Default_gateway_alias_allows_preflight_and_apply_without_rewriting_the_default_route()
    {
        var router = new TestRouter(baseline: SavedGateway, initialRunning: LiveGateway);
        using var client = new RouterClient(Address, router);
        var draft = await client.ReadLiveDraftAsync(router.Saved, default);
        Assert.Null(draft.InitialDifference);
        Assert.Empty(draft.InitialGroups);
        Assert.Equal(SavedGateway, draft.SavedBaseline);
        Assert.Equal(LiveGateway, draft.Baseline);
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));
        await client.CheckPlanSnapshotAsync(draft, default);
        Assert.Empty(router.Commands);

        await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal([NewRoute, "system configuration save"], router.Commands);
        Assert.Equal(LiveGateway + "\n" + NewRoute, router.Running);
        Assert.Equal(router.Running, router.Saved);
    }

    [Theory]
    [InlineData(true, "192.0.2.2 Uplink")]
    [InlineData(true, "192.0.2.1 Wireguard2")]
    [InlineData(false, "192.0.2.2 GigabitEthernet1")]
    [InlineData(false, "192.0.2.1 Wireguard2")]
    public async Task Default_gateway_or_interface_change_after_preflight_blocks_apply(bool saved, string changed)
    {
        var router = new TestRouter(baseline: SavedGateway, initialRunning: LiveGateway);
        using var client = new RouterClient(Address, router);
        var draft = await client.ReadLiveDraftAsync(router.Saved, default);
        Assert.True(draft.StageAddition("203.0.113.42", "Wireguard3"));
        await client.CheckPlanSnapshotAsync(draft, default);
        if (saved) router.Saved = GatewayConfig + "ip route default " + changed;
        else router.Running = GatewayConfig + "ip route 0.0.0.0/0 " + changed;

        var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(saved ? SnapshotConflict.SavedChanged : SnapshotConflict.UnsavedChanges, error.Conflict);
        Assert.Empty(router.Commands);
    }
}
