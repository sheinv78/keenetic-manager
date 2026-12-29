using KeeneticManager.Core.Router;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class StartupTransferFileTests
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private const string Source = "Wireguard1";
    private const string Target = "Wireguard20";
    private const string Header = """
        ! Wireguard1
        interface Wireguard1
            rename UK
            up
        !
        interface Wireguard20
            description "Wireguard1 stays"
            wireguard peer demo
                allow-ips 0.0.0.0/0
            !
            up
        !
        ip policy Office
            permit global Wireguard1
        exit
        """;
    private const string OneRoute = "ip route 203.0.113.8/32 Wireguard1 auto";

    private static RouteDraft Plan(string saved, int count, string? running = null)
    {
        var plan = RouteDraft.FromRouter(Address, saved, running ?? saved);
        var staged = plan.StageTunnelTransfer(Source, Target, new(true, true));
        Assert.Null(staged.Issue);
        Assert.Equal(count, staged.Count);
        return plan;
    }

    private static void Reject(RouteDraft plan, string startup)
    {
        var error = Assert.Throws<RouterException>(() => plan.BuildTransferStartup(startup));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.DoesNotContain("private-value", error.Message);
    }

    [Fact]
    public void Edits_only_planned_fields_and_preserves_every_other_character()
    {
        static string Config(string exit, string alias) => Header +
            "\r\n\r\nip route default Wireguard1 auto\n" +
            $"ip\troute  203.0.113.0 255.255.255.0   {exit}  auto reject !Wireguard1 Москва  \r" +
            "ip route 198.51.100.1 Wireguard10 auto !Wireguard1\r\n" +
            "object-group fqdn Music\n    include music.example\n    exclude private.music.example\nexit\n" +
            "object-group fqdn Work include work.example\r\n" +
            "object-group fqdn Other include other.example\r\n" +
            $"dns-proxy route object-group Work {exit}  \r\n" +
            "dns-proxy\n    debug\n    route object-group Other ISP auto\n" +
            $"    route object-group Music {alias} auto reject\t\nexit\n" +
            $"ip route 198.51.100.7 {exit}";

        var startup = Config(Source, "UK");
        var draft = Plan(startup, 4);
        var output = draft.BuildTransferStartup(startup);
        Assert.Equal(Config(Target, Target), output);
        Assert.Equal(startup, draft.SavedBaseline);
        Assert.Equal(output, draft.BuildTransferStartup(startup));
    }

    [Fact]
    public void Uses_saved_layout_when_live_routes_are_reordered_and_dns_is_flat()
    {
        var prefix = Header + "\nobject-group fqdn Work include work.example\n";
        var saved = prefix + "dns-proxy\r\n    route object-group Work UK auto\r\nexit\r\n" +
            "ip route 203.0.113.8 Wireguard1 auto\nip route 198.51.100.1 ISP\n";
        var running = prefix + "ip route 198.51.100.1/32 ISP\n" + OneRoute +
            "\ndns-proxy route object-group Work Wireguard1 auto";
        var draft = Plan(saved, 2, running);
        Assert.Null(draft.InitialDifference);
        Assert.Equal(prefix + "dns-proxy\r\n    route object-group Work Wireguard20 auto\r\nexit\r\n" +
            "ip route 203.0.113.8 Wireguard20 auto\nip route 198.51.100.1 ISP\n",
            draft.BuildTransferStartup(saved));
    }

    [Fact]
    public void Supports_dns_only_and_rejects_duplicate_bindings_or_changed_exclusions()
    {
        var prefix = Header + "\nobject-group fqdn Work include work.example\n" +
            "object-group fqdn Work exclude internal.work.example\n";
        const string rule = "dns-proxy route object-group Work UK auto reject";
        var saved = prefix + rule;
        var draft = Plan(saved, 1);
        Assert.Equal(prefix + "dns-proxy route object-group Work Wireguard20 auto reject",
            draft.BuildTransferStartup(saved));
        Reject(draft, saved + "\n" + rule);
        Reject(draft, saved.Replace("internal.", "private-value."));
        Reject(draft, saved.Replace("auto reject", "auto"));
    }

    [Fact]
    public void Rejects_ambiguous_tunnels_non_transfers_and_any_unrelated_setting_change()
    {
        var saved = Header + "\n" + OneRoute;
        var altered = saved + "\nhostname private-value";
        var duplicate = saved + "\ninterface Wireguard1\n    up\nexit";
        var collision = saved + "\ninterface ISP\n    rename Wireguard20\nexit";
        Reject(new RouteDraft(Address, saved), saved);
        Reject(Plan(saved, 1), altered);
        Reject(Plan(saved, 1, altered), saved);
        Reject(Plan(saved, 1), saved + "\n" + OneRoute);
        Reject(Plan(duplicate, 1), duplicate);
        Reject(Plan(collision, 1), collision);
    }

    [Fact]
    public void Large_plan_rewrites_only_the_chosen_routes()
    {
        static string Config(string exit) => Header + "\n" + string.Concat(Enumerable.Range(0, 4042)
            .Select(i => $"ip route 100.64.{i / 256}.{i % 256}/32 {exit} auto !KM:Work\r\n")) +
            string.Concat(Enumerable.Range(0, 4).Select(i =>
                $"object-group fqdn list{i} include service{i}.example\ndns-proxy route object-group list{i} {exit} auto\n"));
        var saved = Config(Source);
        Assert.Equal(Config(Target), Plan(saved, 4046).BuildTransferStartup(saved));
    }
}
