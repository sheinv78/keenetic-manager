using System.Net;
using KeeneticManager.Core.Router;
using Xunit;

namespace KeeneticManager.Tests;

public class RouteOptimizationTests
{
    private static RouteDraft Draft(params string[] rules) => new(new Uri("http://192.0.2.1/"),
        "interface VPN\nexit\ninterface ISP\nexit\n" + string.Join('\n', rules.Select(rule => "ip route " + rule)));

    private static ActiveRoute[] Active(RouteDraft draft) => draft.Report.Routes
        .Select(route => new ActiveRoute(route.Network, route.Fields.Exit, "", 10)).ToArray();

    [Fact]
    public void One_preview_compacts_nested_and_adjacent_networks_across_exits_and_preserves_exceptions()
    {
        var draft = Draft("135.7.0.0/16 VPN auto", "192.0.2.128/25 ISP !Office", "135.6.0.0/15 VPN auto",
            "192.0.2.0/26 ISP !Office", "135.6.0.0/16 VPN auto", "192.0.2.64/26 ISP !Office",
            "135.6.123.0/24 ISP", "192.0.2.255/32 VPN", "default ISP");
        var preview = draft.PreviewOptimization(Active(draft));
        Assert.NotNull(preview);
        Assert.Equal(0, draft.PlanCount);
        var plan = Assert.IsType<ServiceRebuild>(preview.Rebuild);
        Assert.Equal(9, plan.Before);
        Assert.Equal(5, plan.After);
        Assert.True(plan.VerifiedIntervals >= 8);
        Assert.Equal("ip route 192.0.2.0/24 ISP !Office", plan.Steps[0].AddCommand);
        Assert.Equal(new[] { "135.6.0.0/16", "135.7.0.0/16", "192.0.2.0/26", "192.0.2.64/26", "192.0.2.128/25" },
            plan.Steps.Skip(1).Select(step => step.Route.Network));
        Assert.False(preview.StageAddition("198.51.100.0/24", "VPN"));
        preview.Undo(0);
        Assert.Equal(0, preview.PlanCount);
    }

    [Fact]
    public void Optimization_preserves_saved_configuration_and_initial_difference()
    {
        var running = Draft("192.0.2.0/25 VPN", "192.0.2.128/25 VPN");
        var saved = running.Baseline + "\nip route 198.51.100.0/24 ISP";
        var draft = RouteDraft.FromRouter(running.Address!, saved, running.Baseline);
        var preview = draft.PreviewOptimization(Active(draft));
        Assert.NotNull(preview);
        Assert.NotNull(preview.InitialDifference);
        Assert.Equal(saved, preview.SavedBaseline);
        Assert.Equal(running.Baseline, preview.Baseline);
    }

    [Fact]
    public void Unordered_host_routes_on_both_sides_of_a_gap_leave_exactly_that_gap()
    {
        var rules = Enumerable.Range(0, 2048).Where(i => i != 1023).Reverse()
            .Select(i => $"10.0.{i / 256}.{i % 256}/32 VPN").ToArray();
        var draft = Draft(rules);
        var preview = draft.PreviewOptimization(Active(draft));
        var plan = Assert.IsType<ServiceRebuild>(preview!.Rebuild);
        Assert.Equal(2047, plan.VerifiedIntervals);
        Assert.Equal(11, plan.After);
        var networks = plan.Steps.Where(step => step.IsAddition).Select(step => IPNetwork.Parse(step.Route.Network)).ToArray();
        Assert.Equal(10, networks.Length);
        Assert.DoesNotContain(networks, network => network.Contains(IPAddress.Parse("10.0.3.255")));
        Assert.DoesNotContain(plan.Steps, step => step.Route.Network == "10.0.3.254/32");
    }

    [Fact]
    public void Managed_ranges_keep_their_owners_and_address_space_ends_do_not_wrap()
    {
        var draft = Draft("255.255.255.255/32 VPN !KM:Right", "0.0.0.0/32 ISP", "255.255.255.254/32 VPN !KM:Left");
        var preview = draft.PreviewOptimization(Active(draft));
        var combined = Assert.Single(preview!.Changes, change => change.IsAddition).Result!;
        Assert.Equal("255.255.255.254/31", combined.Network);
        Assert.Equal("Left", Assert.Single(ServiceOwnership.OwnersAt(combined, IPAddress.Parse("255.255.255.254"))));
        Assert.Equal("Right", Assert.Single(ServiceOwnership.OwnersAt(combined, IPAddress.Parse("255.255.255.255"))));
        Assert.DoesNotContain(preview.Changes, step => step.Route.Network == "0.0.0.0/32");
    }

    [Fact]
    public void Unlabeled_children_can_fall_back_to_a_labeled_parent_without_extending_the_label()
    {
        var draft = Draft("135.6.0.0/15 VPN auto !Microsoft", "135.6.0.0/16 VPN auto", "135.7.0.0/16 VPN auto",
            "135.6.1.0/24 VPN auto !Keep", "135.6.1.128/25 ISP auto");
        var preview = draft.PreviewOptimization(Active(draft));
        var plan = Assert.IsType<ServiceRebuild>(preview!.Rebuild);
        Assert.Equal(3, plan.After);
        Assert.Equal(new[] { "135.6.0.0/16", "135.7.0.0/16" }, plan.Steps.Select(step => step.Route.Network));
        Assert.All(plan.Steps, step => Assert.Null(step.AddCommand));
    }

    [Theory]
    [InlineData("192.0.2.0/24 VPN", "192.0.2.0/25 VPN !Keep")]
    [InlineData("192.0.2.0/24 VPN !Work", "192.0.2.0/25 VPN !Keep")]
    [InlineData("192.0.2.0/24 VPN !KM:Work", "192.0.2.0/25 VPN")]
    [InlineData("192.0.2.0/25 VPN !Work", "192.0.2.128/25 VPN")]
    [InlineData("192.0.2.0/25 VPN", "192.0.2.192/26 VPN")]
    [InlineData("192.0.2.0/25 VPN", "192.0.2.128/25 ISP")]
    [InlineData("192.0.2.0/25 VPN", "192.0.2.128/25 VPN auto")]
    [InlineData("192.0.2.0/25 VPN !Work", "192.0.2.128/25 VPN !Personal")]
    [InlineData("192.0.2.0/25 VPN !KM:Work", "192.0.2.128/25 VPN !Work")]
    [InlineData("0.0.0.0/1 VPN", "128.0.0.0/1 VPN")]
    [InlineData("default VPN", "192.0.2.0/24 VPN")]
    public void A_gap_or_incompatible_rules_are_never_collapsed(string left, string right)
    {
        var draft = Draft(left, right);
        Assert.Null(draft.PreviewOptimization(Active(draft)));
    }

    [Fact]
    public void Dynamic_or_ambiguous_paths_prevent_unsafe_replacements()
    {
        var draft = Draft("192.0.2.0/25 VPN", "192.0.2.128/25 VPN");
        var active = Active(draft);
        Assert.Null(draft.PreviewOptimization([active[0], active[1] with { Gateway = "192.0.2.1" }]));
        Assert.Null(draft.PreviewOptimization([active[0], active[1] with { Metric = 11 }]));
        Assert.Null(draft.PreviewOptimization([.. active, active[1]]));
        Assert.Null(draft.PreviewOptimization([.. active, new("192.0.2.0/24", "ISP", "", 10)]));
        var nested = Draft("192.0.2.0/24 VPN", "192.0.2.64/26 VPN");
        Assert.Null(nested.PreviewOptimization([.. Active(nested), new("192.0.2.0/25", "ISP", "", 10)]));
    }
}
