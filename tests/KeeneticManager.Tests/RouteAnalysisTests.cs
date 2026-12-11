using KeeneticManager.Core;
using Xunit;

namespace KeeneticManager.Tests;

public class RouteAnalysisTests
{
    [Fact]
    public void Offline_analysis_distinguishes_duplicates_backup_candidates_and_policy()
    {
        const string config = """
            ip route 192.0.2.0 255.255.255.0 Wireguard0 metric 10 !primary
            ip route 192.0.2.0/24 Wireguard0 metric 10 !primary
            ip route 192.0.2.0/24 Wireguard1 metric 20 !backup
            ip policy Guest
              ip route 192.0.2.0/24 Wireguard0 metric 10 !primary
            """;
        var result = RouteAnalysis.Read(new StringReader(config));
        Assert.Equal(0, result.Skipped);
        Assert.Equal(4, result.Entries.Count);
        Assert.Equal(RouteFindingKind.None, result.Entries[0].Kind);
        Assert.Equal(RouteFindingKind.ExactDuplicate, result.Entries[1].Kind);
        Assert.Equal(RouteFindingKind.PossibleBackup, result.Entries[2].Kind);
        Assert.Equal(RouteFindingKind.DifferentPolicy, result.Entries[3].Kind);
        Assert.All(result.Entries.Skip(1), row => Assert.Equal(1, row.RelatedLine));
        Assert.Equal("Guest", result.Entries[3].Policy);
        Assert.Equal("Wireguard1", result.Entries[2].Exit);
        Assert.Equal(20, result.Entries[2].Metric);
        Assert.Equal("  ip route 192.0.2.0/24 Wireguard0 metric 10 !primary", result.Entries[3].Command);
    }

    [Fact]
    public void Unknown_contexts_and_unrecognized_routes_are_skipped()
    {
        const string config = """
            interface Foo
              ip route 192.0.2.0/24 ISP
            ip policy Guest
              nested something
                ip route 192.0.2.0/24 ISP
              ip route broken ISP
            ipv6 route 2001:db8::/32 ISP
            ip route 192.0.2.0/24 ISP
            """;
        var result = RouteAnalysis.Read(new StringReader(config));
        Assert.Equal(4, result.Skipped);
        Assert.Equal(8, Assert.Single(result.Entries).Line);
    }

    [Fact]
    public void Ambiguous_metric_and_changed_comment_are_not_treated_as_exact_duplicates_or_backups()
    {
        const string config = """
            ip route 192.0.2.0/24 ISP metric 10 !one
            ip route 192.0.2.0/24 ISP metric 10 !two
            ip route 192.0.2.0/24 VPN metric 20 metric 30
            """;
        var rows = RouteAnalysis.Read(new StringReader(config)).Entries;
        Assert.Equal(RouteFindingKind.Conflict, rows[1].Kind);
        Assert.Equal(RouteFindingKind.Conflict, rows[2].Kind);
        Assert.Null(rows[2].Metric);
    }

    [Fact]
    public void Policy_terminator_prevents_attributing_following_nested_routes_to_the_policy()
    {
        const string config = """
            ip policy Guest
              ip route 192.0.2.0/24 ISP
            !
              ip route 192.0.2.0/24 VPN
            """;
        var result = RouteAnalysis.Read(new StringReader(config));
        Assert.Equal("Guest", Assert.Single(result.Entries).Policy);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public void Unknown_options_prevent_classification_as_possible_backup()
    {
        const string config = """
            ip route 192.0.2.0/24 ISP metric 10 unsupported
            ip route 192.0.2.0/24 VPN metric 20
            """;
        var rows = RouteAnalysis.Read(new StringReader(config)).Entries;
        Assert.Equal(RouteFindingKind.Conflict, rows[1].Kind);
    }
}
