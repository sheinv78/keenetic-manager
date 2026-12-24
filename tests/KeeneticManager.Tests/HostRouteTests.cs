using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class HostRouteTests
{
    private const string Baseline = """
        interface PPPoE0
            description "Fiber"
            ip global 1000
        interface Wireguard0
            description "Amsterdam"
            up
        ip route 8.8.8.0/24 Wireguard0 !Video
        object-group fqdn feeds
            description "News"
            include news.example
            exclude private.news.example
        dns-proxy route object-group feeds Wireguard0 auto

        """;
    private static readonly Uri Router = new("http://192.0.2.1");
    private static readonly IPAddress Host = IPAddress.Parse("8.8.8.8");
    private static readonly ActiveRoute Default = new("0.0.0.0/0", "PPPoE0", "", 1);
    private static readonly ActiveRoute Tunnel = new("8.8.8.0/24", "Wireguard0", "", 50);

    private static HostRouteCheck Check(RouteDraft draft, string name, params ActiveRoute[] rows) =>
        HostRouteCheck.Build(HostDestination.Parse(name)!, [Host], draft.Report, draft.DnsLists, rows, null);

    [Theory]
    [InlineData("  HTTPS://EXAMPLE.COM:8443/path?q=secret#part  ", "example.com")]
    [InlineData("пример.рф.", "xn--e1afmkfd.xn--p1ai")]
    [InlineData("8.8.8.8", "8.8.8.8")]
    [InlineData("https://8.8.8.8/file", "8.8.8.8")]
    [InlineData("https://user:pass@news.example/", null)]
    [InlineData("ftp://news.example", null)]
    [InlineData("192.0.2.0/24", null)]
    [InlineData("2001:db8::1", null)]
    [InlineData("8.8.8.8\nip route", null)]
    [InlineData("127.1", null)]
    [InlineData("256.1.1.1", null)]
    public void Input_accepts_a_single_host_and_discards_link_details(string input, string? expected) =>
        Assert.Equal(expected, HostDestination.Parse(input)?.Name);

    [Fact]
    public async Task Address_lookup_never_calls_dns_and_domain_answers_are_distinct_ipv4_only()
    {
        var target = HostDestination.Parse("8.8.8.8")!;
        Assert.Equal([Host], await target.ResolveAsync((_, _) => throw new InvalidOperationException(), default));
        var site = HostDestination.Parse("https://news.example/article")!;
        Assert.Equal([Host], await site.ResolveAsync((name, _) =>
        {
            Assert.Equal("news.example", name);
            return Task.FromResult<IPAddress[]>([Host, IPAddress.IPv6Loopback, Host]);
        }, default));
    }

    [Fact]
    public void Longest_prefix_then_metric_wins_and_unresolved_routes_never_fall_back_to_default()
    {
        var draft = new RouteDraft(Router, Baseline);
        HostPath Path(params ActiveRoute[] routes) => Assert.Single(Check(draft, "news.example", routes).Paths);
        var path = Path(Default, Tunnel);
        Assert.Equal("Wireguard0", path.Exit);
        Assert.Equal(Tunnel, path.Routes[0]);
        Assert.Equal("Video", Assert.Single(path.Saved).Fields.Comment);
        Assert.Equal("PPPoE0", Path(Default, Tunnel, Tunnel with { Exit = "PPPoE0", Metric = 40 }).Exit);
        Assert.Equal("", Path(Default, Tunnel, Tunnel with { Exit = "PPPoE0" }).Exit);
        Assert.Equal("", Path(Default, Tunnel, Tunnel with { Exit = "PPPoE0", Metric = null }).Exit);
        Assert.Equal("", Path(Default, Tunnel with { Exit = "blackhole" }).Exit);
        Assert.Equal("", Path().Exit);
        Assert.Equal("PPPoE0", Path(Default).Exit);
    }

    [Fact]
    public void Domain_exclusions_ip_networks_and_shared_cache_addresses_are_distinguished_from_the_table()
    {
        var draft = new RouteDraft(Router, Baseline + """
            object-group fqdn network include 8.8.0.0/16
            object-group fqdn network exclude 8.8.8.8
            dns-proxy route object-group network Wireguard0 auto
            """);
        var target = HostDestination.Parse("x.private.news.example")!;
        var cache = new Dictionary<string, DnsListStatus>
        {
            ["feeds"] = new(1, 0, [new("other.news.example", ["8.8.8.8"], [])])
        };
        var result = HostRouteCheck.Build(target, [Host], draft.Report, draft.DnsLists, [Default], cache);
        var domain = Assert.Single(result.Domains);
        Assert.Equal("news.example", domain.Entry);
        Assert.Equal("private.news.example", domain.Exclusion);
        var path = Assert.Single(result.Paths);
        Assert.Equal("PPPoE0", path.Exit);
        Assert.Contains(path.Dns, match => match.Cached && match.Entry == "other.news.example");
        Assert.Contains(path.Dns, match => match.Entry == "8.8.0.0/16" && match.Exclusion == "8.8.8.8");
        Assert.Empty(Check(draft, "notnews.example", Default).Domains);
        Assert.Empty(Check(draft, "8.8.8.8", Default).Domains);
    }

    [Fact]
    public void Direct_host_plan_only_adds_or_changes_the_specific_address()
    {
        var draft = new RouteDraft(Router, Baseline);
        var path = Check(draft, "8.8.8.8", Tunnel).Paths[0];
        Assert.Equal("HostProtected", draft.StageHostAddress(path with { Address = IPAddress.Loopback }, "PPPoE0"));
        Assert.Equal("HostConflict", draft.StageHostAddress(path, "Wireguard0"));
        var precise = Tunnel with { Network = "8.8.8.8/32" };
        Assert.Equal("HostConflict", draft.StageHostAddress(path with { Routes = [precise] }, "PPPoE0"));
        Assert.Null(draft.StageHostAddress(path, "PPPoE0"));
        var change = Assert.Single(draft.Changes);
        Assert.Null(change.RemoveCommand);
        Assert.Equal("ip route 8.8.8.8/32 PPPoE0", change.AddCommand);
        Assert.Equal("ServicePendingPlan", draft.StageHostAddress(path, "PPPoE0"));
        var exact = new RouteDraft(Router, Baseline + "ip route 8.8.8.8/32 Wireguard0 auto !Music");
        Assert.Null(exact.StageHostAddress(Check(exact, "8.8.8.8", precise).Paths[0], "PPPoE0"));
        Assert.Equal("ip route 8.8.8.8/32 PPPoE0 auto !Music", Assert.Single(exact.Changes).AddCommand);
    }

    [Fact]
    public void Direct_domain_rule_does_not_redirect_a_shared_list_or_an_entire_parent_zone()
    {
        var draft = new RouteDraft(Router, Baseline);
        Assert.Equal("ServiceSharedDns", draft.StageHostDomain(Check(draft, "sub.news.example", Tunnel), "PPPoE0"));
        Assert.Equal(0, draft.PlanCount);
        Assert.Null(draft.StageHostDomain(Check(draft, "news.example", Tunnel), "PPPoE0"));
        Assert.Equal("PPPoE0", draft.DnsRoutes!.After!.Route!.Interface);
        Assert.Contains("private.news.example", draft.DnsRoutes.After.Excludes);
        var fresh = new RouteDraft(Router, Baseline);
        Assert.Null(fresh.StageHostDomain(Check(fresh, "site.example", Tunnel), "PPPoE0"));
        Assert.Equal("site.example", Assert.Single(fresh.DnsRoutes!.After!.Includes));
        Assert.Empty(fresh.Changes);
    }

    [Theory]
    [InlineData("8.8.8.0")]
    [InlineData("8.8.8.8")]
    [InlineData("8.8.8.255")]
    public void Excluding_one_address_preserves_every_other_address_once_and_can_be_undone(string input)
    {
        var source = new RouteDraft(Router, Baseline);
        var result = HostRouteCheck.Build(HostDestination.Parse(input)!, [IPAddress.Parse(input)], source.Report,
            source.DnsLists, [Tunnel, Default], null);
        var path = result.Paths.Single();
        Assert.Equal("PPPoE0", path.Without(Tunnel.Network));
        Assert.Null(source.StageHostExclusion(path, [Tunnel, Default]));
        var change = Assert.Single(source.Changes);
        Assert.Equal(8, change.SplitAdditions.Count);
        Assert.All(change.SplitAdditions, part => Assert.Equal("Wireguard0 !Video", part.Route.Parameters));
        var networks = change.SplitAdditions.Select(part => IPNetwork.Parse(part.Route.Network)).ToArray();
        foreach (var i in Enumerable.Range(0, 256))
        {
            var ip = IPAddress.Parse($"8.8.8.{i}");
            Assert.Equal(input == ip.ToString() ? 0 : 1, networks.Count(n => n.Contains(ip)));
        }
        Assert.Equal("no ip route 8.8.8.0/24 Wireguard0", change.Steps().Last().RemoveCommand);
        Assert.False(source.StageAddition("8.8.8.8/32", "PPPoE0"));
        source.Undo(change.Route.Line);
        Assert.False(source.HasExclusivePlan);
        Assert.Equal(0, source.PlanCount);
    }

    [Fact]
    public void Inactive_nested_rules_and_the_default_route_are_never_split()
    {
        var source = new RouteDraft(Router, Baseline + "ip route 8.8.8.64/26 PPPoE0");
        var path = Check(source, "8.8.8.8", Tunnel).Paths[0];
        Assert.Equal("HostConflict", source.StageHostExclusion(path, [Tunnel]));
        Assert.Empty(source.Changes);
        var all = new RouteDraft(Router, Baseline + "ip route default Wireguard0");
        var vpn = Default with { Exit = "Wireguard0" };
        Assert.Null(all.HostRule(Check(all, "8.8.8.8", vpn).Paths[0], [vpn]));
        var exact = new RouteDraft(Router, Baseline + "ip route 8.8.8.8/32 Wireguard0");
        var specific = Tunnel with { Network = "8.8.8.8/32" };
        var host = Check(exact, "8.8.8.8", specific, Tunnel, Default).Paths[0];
        Assert.Equal("Wireguard0", host.Without(specific.Network));
        Assert.Null(exact.StageHostExclusion(host, [specific, Tunnel, Default]));
        var removal = Assert.Single(exact.Changes);
        Assert.Empty(removal.SplitAdditions);
        Assert.Equal("no ip route 8.8.8.8/32 Wireguard0", removal.RemoveCommand);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Split_checks_the_current_table_and_saves_only_after_replacing_the_source(bool changed)
    {
        var source = new RouteDraft(Router, Baseline);
        var path = Check(source, "8.8.8.8", Tunnel, Default).Paths[0];
        Assert.Null(source.StageHostExclusion(path, [Tunnel, Default]));
        var device = new SplitDevice(changed);
        using var client = new RouterClient(Router, device);
        if (changed)
        {
            await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(source, null, default));
            Assert.Empty(device.Writes);
            return;
        }
        var after = await client.ApplyRoutesAsync(source, null, default);
        Assert.Equal(10, device.Writes.Count);
        Assert.Equal("no ip route 8.8.8.0/24 Wireguard0", device.Writes[^2]);
        Assert.Equal("system configuration save", device.Writes[^1]);
        Assert.Equal(8, new RouteDraft(Router, after).Report.Routes.Count);
    }

    [Fact]
    public void Excluding_from_dns_respects_a_parent_domain_shared_lists_and_the_last_entry()
    {
        var source = new RouteDraft(Router, Baseline);
        var match = Check(source, "x.news.example", Tunnel).Domains.Single();
        Assert.Null(source.StageHostDnsExclusion(match, "x.news.example"));
        var list = source.DnsRoutes!.After!;
        Assert.Contains("x.news.example", list.Excludes);
        Assert.Contains("private.news.example", list.Excludes);
        Assert.Equal("Wireguard0", list.Route!.Interface);
        Assert.Equal("news.example", Assert.Single(list.Includes));
        var shared = new RouteDraft(Router, Baseline + "object-group fqdn feeds include other.example");
        Assert.Null(shared.StageHostDnsExclusion(Check(shared, "news.example", Tunnel).Domains.Single(), "news.example"));
        Assert.Equal("other.example", Assert.Single(shared.DnsRoutes!.After!.Includes));
        var single = new RouteDraft(Router, Baseline);
        Assert.Null(single.StageHostDnsExclusion(Check(single, "news.example", Tunnel).Domains.Single(), "news.example"));
        Assert.Null(single.DnsRoutes!.After!.Route);
        Assert.Equal("news.example", Assert.Single(single.DnsRoutes.After.Includes));
        Assert.Empty(single.Changes);
    }

    [AvaloniaTheory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Window_checks_fresh_routes_and_stages_only_the_selected_address(string language)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(path + ".language", language);
        var router = new TestRouter();
        var window = new MainWindow(path, address => new RouterClient(address, router), resolveDomain: (name, _) =>
        {
            Assert.Equal("site.example", name);
            return Task.FromResult<IPAddress[]>([Host, IPAddress.Parse("1.1.1.1")]);
        });
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Router.ToString();
            Find<TextBox>("Password").Text = "test-only";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<TabControl>("RouteTabs").SelectedItem = Find<TabItem>("HostCheckTab");
            var input = Find<TextBox>("HostInput");
            var check = Find<Button>("CheckHost");
            var results = Find<StackPanel>("HostResults");
            var status = Find<TextBlock>("HostCheckStatus");
            input.Text = "https://site.example/path?secret=123";
            check.Press();
            while (results.Children.Count == 0) await Task.Delay(10, timeout.Token);
            Assert.Equal("site.example", input.Text);
            Assert.Contains(language == "ru" ? "разные подключения" : "different connections", status.Text);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "host-check-" + language);
            window.UpdateLayout();
            string Details() => string.Join('\n', results.GetVisualDescendants().OfType<SelectableTextBlock>().Select(t => t.Text));
            Assert.Contains("Amsterdam", Details());
            Assert.Contains("other.news.example", Details());
            Assert.Contains("Video", Details());
            Assert.Contains("1.1.1.1", Details());
            Assert.DoesNotContain("secret", Details());
            router.Deny = true;
            check.Press();
            while (status.Text?.Contains(language == "ru" ? "прав" : "cannot read") != true) await Task.Delay(10, timeout.Token);
            Assert.Empty(results.Children);
            router.Deny = false;
            input.Text = "8.8.8.8";
            check.Press();
            while (results.Children.Count == 0) await Task.Delay(10, timeout.Token);
            window.Width = 720;
            Find<Button>("HostExclude").Press();
            window.UpdateLayout();
            await DocumentationTests.CaptureAfterLayoutAsync(window, "host-ip-" + language);
            Assert.Equal(3, router.Reads);
            Assert.Contains("Wireguard0", status.Text);
            Assert.Equal(0, Find<ListBox>("PlanList").ItemCount);
            var buttons = results.GetVisualDescendants().OfType<Button>().ToArray();
            var direct = buttons.Single(b => b.Classes.Contains("accent"));
            var exclude = buttons.Single(b => b.Classes.Contains("excludeRule"));
            (language == "ru" ? direct : exclude).Press();
            Assert.Equal(1, Find<ListBox>("PlanList").ItemCount);
            Assert.True(Find<Button>("ApplyPlanButton").IsEnabled);
            Assert.Equal(3, router.Reads);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    private sealed class SplitDevice(bool changed) : HttpMessageHandler
    {
        internal List<string> Writes { get; } = [];
        private string saved = Baseline, running = Baseline;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            static HttpResponseMessage Reply(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/ci/startup-config.txt": return new(HttpStatusCode.OK) { Content = new StringContent(saved) };
                case "/rci/show/running-config": return Reply(new { message = running.Split('\n') });
                case "/rci/show/ip/route":
                    var routes = new List<object> { new { destination = Tunnel.Network, @interface = Tunnel.Exit } };
                    if (changed) routes.Add(new { destination = "8.8.8.128/25", @interface = "PPPoE0" });
                    return Reply(routes);
                case "/rci/":
                {
                    using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token);
                    var command = body!.RootElement.GetProperty("parse").GetString()!;
                    Writes.Add(command);
                    if (command == "system configuration save") saved = running;
                    else if (command.StartsWith("no ip route ", StringComparison.Ordinal))
                        running = running.Replace("ip route 8.8.8.0/24 Wireguard0 !Video", "");
                    else running += "\n" + command;
                    return Reply(new { parse = new { status = new[] { new { status = "message" } } } });
                }
                default: throw new InvalidOperationException();
            }
        }
    }

    private sealed class TestRouter : HttpMessageHandler
    {
        public int Reads { get; private set; }
        public bool Deny { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/rci/show/running-config")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { message = Baseline.Split('\n') })
                });
            if (path == "/rci/show/ip/route")
            {
                Reads++;
                if (Deny) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }
            string body = path switch
            {
                "/auth" => "",
                "/ci/startup-config.txt" => Baseline,
                "/rci/show/ip/route" => """
                    [{"destination":"default","interface":"PPPoE0","metric":1000},
                     {"destination":"8.8.8.0/24","interface":"Wireguard0","metric":10}]
                    """,
                "/rci/show/object-group/fqdn" => """
                    [{"group-name":"feeds","entry":[{"fqdn":"other.news.example","ipv4":["8.8.8.8"]}]}]
                    """,
                _ => throw new InvalidOperationException(path)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
