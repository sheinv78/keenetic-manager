using KeeneticManager.Core.Router;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class SnapshotGroupTests
{
    private static readonly Uri Address = new("https://router.example.test");
    private const string Host = "known host \"Home computer\" 02:00:00:00:00:01\n";

    [Fact]
    public void One_added_device_and_two_missing_lines_do_not_flag_the_shifted_settings()
    {
        var known = string.Concat(Enumerable.Range(1, 13).Select(i => $"known host \"Device {i}\" 02:00:00:00:00:{i:D2}\n"));
        var common = string.Concat(Enumerable.Range(1, 400).Select(i => $"interface Test{i}\n    description private{i}\n!\n"));
        var header = new string('\n', 34);
        var saved = header + known + common + "private-keyword example\nuser private-name";
        var running = header + Host + known + common;
        var draft = RouteDraft.FromRouter(Address, saved, running);
        Assert.NotNull(draft.InitialDifference);
        Assert.False(draft.MatchesSnapshot(saved));
        Assert.Equal(3, draft.InitialGroups.Count);
        var hosts = draft.InitialGroups[0];
        Assert.Equal(new SnapshotGroup("known host", 0, 1, null, 35, 13, 14), hosts);
        Assert.Equal(new[] { "known host", "…", "user" }, draft.InitialGroups.Select(g => g.Command));
        var text = string.Join(" ", draft.InitialGroups);
        Assert.DoesNotContain("private", text);
        Assert.DoesNotContain("02:00", text);
        Assert.DoesNotContain("Home computer", text);
    }

    [Fact]
    public void Duplicate_hosts_are_counted_and_an_order_change_still_blocks_writes()
    {
        const string next = "known host \"Printer\" 02:00:00:00:00:02\n";
        var extra = RouteDraft.FromRouter(Address, Host, Host + Host);
        Assert.Equal(1, Assert.Single(extra.InitialGroups).RunningOnly);
        var reordered = RouteDraft.FromRouter(Address, Host + next, next + Host);
        Assert.NotNull(reordered.InitialDifference);
        Assert.Empty(reordered.InitialGroups);
    }

    [Fact]
    public void Preserves_section_context_and_counts_routes_separately()
    {
        const string saved = "interface Wireguard0\n    description hidden\ninterface Wireguard1\nip route 192.0.2.0/24 Wireguard0 auto";
        const string live = "interface Wireguard0\ninterface Wireguard1\n    description hidden\nip route 192.0.2.0/24 Wireguard1 auto";
        var draft = RouteDraft.FromRouter(Address, saved, live);
        Assert.Equal(new SnapshotGroup("interface Wireguard › description", 1, 1, 2, 3), draft.InitialGroups[0]);
        Assert.Equal(new SnapshotGroup("ip route", 1, 1, 4, 4, 1, 1, SnapshotRouteChanges.Exit), draft.InitialGroups[1]);
        Assert.DoesNotContain("hidden", string.Join(" ", draft.InitialGroups));
    }

    [Fact]
    public void Matched_gateway_alias_and_reordered_routes_are_excluded_from_the_redacted_report()
    {
        const string header = "interface GigabitEthernet1\n    rename Uplink\n!\n";
        const string common = "ip route 192.0.2.0/24 Wireguard0 auto\n";
        const string saved = header + "ip route default 192.0.2.1 Uplink\n" + common +
            "ip route 192.0.2.0/24 Wireguard1 auto !Private";
        const string live = header + "ip route 192.0.2.0 255.255.255.0 Wireguard2 auto reject !Hidden\n" +
            common + "ip route default 192.0.2.1 GigabitEthernet1";
        var draft = RouteDraft.FromRouter(Address, saved, live);
        Assert.Equal(new SnapshotDifference(new(6, "ip route"), new(4, "ip route")), draft.InitialDifference);
        var group = Assert.Single(draft.InitialGroups);
        Assert.Equal(new SnapshotGroup("ip route", 1, 1, 6, 4, 3, 3,
            SnapshotRouteChanges.Exit | SnapshotRouteChanges.Options | SnapshotRouteChanges.Comment), group);
        foreach (var value in new[] { "Private", "Hidden", "Wireguard", "192.0.2", "Uplink" })
            Assert.DoesNotContain(value, $"{draft.InitialDifference} {group}");
    }

    [Fact]
    public void Report_distinguishes_an_extra_copy_from_an_added_or_removed_rule()
    {
        const string route = "ip route 192.0.2.0/24 Wireguard0 auto\n";
        var added = RouteDraft.FromRouter(Address, Host, Host + route);
        Assert.Equal(new SnapshotDifference(null, new(2, "ip route")), added.InitialDifference);
        Assert.Equal(new SnapshotGroup("ip route", 0, 1, null, 2, 0, 1, SnapshotRouteChanges.RunningOnly),
            Assert.Single(added.InitialGroups));
        var removed = RouteDraft.FromRouter(Address, Host + route, Host);
        Assert.Equal(new SnapshotDifference(new(2, "ip route"), null), removed.InitialDifference);
        Assert.Equal(SnapshotRouteChanges.SavedOnly, Assert.Single(removed.InitialGroups).RouteChanges);
        var extra = RouteDraft.FromRouter(Address, route + Host, route + Host + route);
        Assert.Equal(new SnapshotGroup("ip route", 0, 1, null, 3, 1, 2, SnapshotRouteChanges.Copies),
            Assert.Single(extra.InitialGroups));
    }

    [Fact]
    public void Ambiguous_routes_and_formatting_remain_blocked_without_guessing_a_pair()
    {
        const string route = "ip route 192.0.2.0/24 Wireguard0 auto\n";
        var multiple = RouteDraft.FromRouter(Address, route + route.Replace("guard0", "guard1"), route.Replace("guard0", "guard2"));
        Assert.NotNull(multiple.InitialDifference);
        Assert.Equal(SnapshotRouteChanges.Multiple, Assert.Single(multiple.InitialGroups).RouteChanges);
        var spacing = RouteDraft.FromRouter(Address, route, route.Replace(" auto", "  auto"));
        Assert.NotNull(spacing.InitialDifference);
        Assert.Equal(SnapshotRouteChanges.Format, Assert.Single(spacing.InitialGroups).RouteChanges);
    }
}
