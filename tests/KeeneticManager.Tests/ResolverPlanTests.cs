using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ResolverPlanTests
{
    private static readonly Uri Address = new("http://192.168.1.1");
    private const string Baseline = "interface ISP\nexit\ndns-proxy\n    route object-group Sites ISP auto\nexit";
    private static readonly EncryptedResolver Dot = EncryptedResolver.Tls("192.0.2.8", "853", "dns.example");
    private static readonly EncryptedResolver Doh = EncryptedResolver.Https("https://dns.example/dns-query");
    private const string Save = "system configuration save";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Confirmed_answer_saves_only_the_new_upstream_and_preserves_domain_routes(bool https)
    {
        var resolver = https ? Doh : Dot;
        var device = new Device(resolver);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        Assert.Null((await client.PrepareResolverAsync(draft, resolver, default)).Error);
        Assert.Empty(device.Commands);
        Assert.False(draft.StageAddition("203.0.113.7", "ISP"));
        Assert.Equal(1, draft.PlanCount);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Contains("route object-group Sites ISP auto", saved);
        Assert.Contains(resolver.Upstream, saved);
        Assert.Equal(2, device.Checks);
        Assert.Equal([resolver.AddCommand, Save], device.Commands);
        Assert.False(new RouteDraft(Address, saved).CanAddResolver);
    }

    [Theory]
    [InlineData("failed", 0)]
    [InlineData("recheck", 0)]
    [InlineData("unsupported", 0)]
    [InlineData("stale", 0)]
    [InlineData("changed-servers", 0)]
    [InlineData("cached", 2)]
    [InlineData("plaintext", 2)]
    [InlineData("wrong-server", 2)]
    [InlineData("concurrent-query", 2)]
    [InlineData("network", 2)]
    [InlineData("other-edit", 1)]
    public async Task Failure_never_saves_and_only_known_changes_are_reverted(string fault, int commands)
    {
        var device = new Device(Dot, fault);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        if (fault == "unsupported")
        {
            await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, Dot, default));
            Assert.Equal(0, draft.PlanCount);
        }
        else if (fault == "failed")
        {
            Assert.NotNull((await client.PrepareResolverAsync(draft, Dot, default)).Error);
            Assert.Equal(0, draft.PlanCount);
        }
        else
        {
            await client.PrepareResolverAsync(draft, Dot, default);
            var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
            if (commands == 2)
            {
                Assert.Equal(RouterError.ResolverRestored, error.Kind);
                Assert.Equal(Dot.RemoveCommand, device.Commands.Last());
                Assert.Equal(Baseline, device.Running);
            }
            if (fault == "other-edit") Assert.Contains("foreign", device.Running);
        }
        Assert.Equal(commands, device.Commands.Count);
        Assert.Equal(Baseline, device.Saved);
    }

    [Fact]
    public async Task Remote_and_preconfigured_routers_do_not_receive_test_writes()
    {
        var device = new Device(Doh);
        foreach (var url in new[] { Address, new Uri("https://router.example") })
        {
            using var client = device.Client(url);
            var draft = new RouteDraft(url, url == Address ? Baseline + "\n" + Dot.AddCommand : Baseline);
            await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, Doh, default));
            Assert.Empty(device.Commands);
        }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("0.0.0.0")]
    public async Task Local_test_endpoints_cannot_be_used_as_router_upstreams(string ip)
    {
        var resolver = EncryptedResolver.Tls(ip, "853", "dns.example");
        var device = new Device(resolver);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, resolver, default));
        Assert.Empty(device.Commands);
        Assert.Equal(0, draft.PlanCount);
    }

    [AvaloniaFact]
    public async Task Editing_an_endpoint_invalidates_the_result_and_plan_requires_confirmation()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var device = new Device(Doh);
        var window = new MainWindow(path, device.Client);
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            window.FindControl<TextBox>("Address")!.Text = Address.ToString();
            window.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!window.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("ResolverPageButton");
            var field = window.FindControl<TextBox>("ResolverUrl")!;
            field.Text = Doh.Url!.AbsoluteUri;
            var stage = window.FindControl<Button>("ResolverStage")!;
            Assert.False(stage.IsEnabled);
            Click("ResolverTest");
            Assert.True(stage.IsEnabled);
            var strict = window.FindControl<CheckBox>("ResolverOnly")!;
            strict.IsChecked = true;
            Assert.False(stage.IsEnabled);
            Click("ResolverTest");
            Assert.Equal(1, device.Checks);
            Assert.False(stage.IsEnabled);
            strict.IsChecked = false;
            field.Text += "/changed";
            Assert.False(stage.IsEnabled);
            field.Text = Doh.Url.AbsoluteUri;
            Click("ResolverTest");
            Click("ResolverStage");
            var list = window.FindControl<ListBox>("PlanList")!;
            while (list.ItemCount == 0) await Task.Delay(10, timeout.Token);
            var plan = Assert.IsType<PlanRow>(list.Items[0]);
            Assert.Contains(Doh.AddCommand, plan.Commands);
            Assert.Contains("192.0.2.4:53", plan.Commands);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            while (list.ItemCount > 0) await Task.Delay(10, timeout.Token);
            Assert.Equal([Doh.AddCommand, Save], device.Commands);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("network", false)]
    [InlineData("plaintext", false)]
    [InlineData("reject-intercept", false)]
    public async Task Strict_mode_checks_interception_and_restores_in_reverse_order(string fault, bool success)
    {
        var device = new Device(Dot, fault);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        await client.PrepareResolverAsync(draft, Dot, default, true);
        Assert.True(draft.SecureDnsOnly && draft.AddDnsIntercept);
        Assert.Empty(device.Commands);
        if (success)
        {
            var saved = await client.ApplyRoutesAsync(draft, null, default);
            Assert.Contains("intercept enable", saved);
            Assert.Equal([Dot.AddCommand, RouteDraft.InterceptCommand, Save], device.Commands);
        }
        else
        {
            var error = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
            Assert.Equal(RouterError.ResolverRestored, error.Kind);
            Assert.Equal(Baseline, device.Running);
            Assert.Equal(Baseline, device.Saved);
            Assert.Equal(fault == "plaintext" ? new[] { Dot.AddCommand, Dot.RemoveCommand } :
                fault == "reject-intercept" ? new[] { Dot.AddCommand, RouteDraft.InterceptCommand, Dot.RemoveCommand }
                : [Dot.AddCommand, RouteDraft.InterceptCommand, "no " + RouteDraft.InterceptCommand, Dot.RemoveCommand],
                device.Commands);
        }
    }

    [Fact]
    public async Task Strict_mode_rejects_bootstrap_and_keeps_existing_interception()
    {
        var device = new Device(Dot);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline.Replace("    route", "    intercept enable\n    route"));
        await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, Doh, default, true));
        Assert.Equal(0, device.Checks);
        await client.PrepareResolverAsync(draft, Dot, default, true);
        Assert.True(draft.SecureDnsOnly);
        Assert.False(draft.AddDnsIntercept);
        Assert.Empty(device.Commands);
    }

    [Theory]
    [InlineData("dns-proxy filter profile Family")]
    [InlineData("ip name-server 192.0.2.15")]
    [InlineData("ipv6 name-server 2001:db8::53")]
    public async Task Strict_mode_does_not_override_other_dns_policies(string command)
    {
        var device = new Device(Dot);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline + "\n" + command);
        await Assert.ThrowsAsync<RouterException>(() => client.PrepareResolverAsync(draft, Dot, default, true));
        Assert.Empty(device.Commands);
        Assert.Equal(0, draft.PlanCount);
    }

    [Fact]
    public async Task Strict_https_with_ip_confirms_upstream_and_interception()
    {
        var resolver = EncryptedResolver.Https("https://192.0.2.8/dns-query");
        var device = new Device(resolver);
        using var client = device.Client(Address);
        var draft = new RouteDraft(Address, Baseline);
        await client.PrepareResolverAsync(draft, resolver, default, true);
        await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal([resolver.AddCommand, RouteDraft.InterceptCommand, Save], device.Commands);
    }

    private sealed class Device(EncryptedResolver resolver, string fault = "") : HttpMessageHandler
    {
        private bool installed, queried, intercept;
        public int Checks { get; private set; }
        public string Saved { get; private set; } = Baseline;
        public string Running => (installed ? Baseline.Replace("\n    route", "\n    " + resolver.Upstream + (intercept ? "\n    intercept enable" : "") + "\n    route") : Baseline)
            + (fault == "stale" || installed && fault == "other-edit" ? "\nforeign" : "");
        public List<string> Commands { get; } = [];

        public RouterClient Client(Uri address) => new(address, this)
        {
            CheckResolver = (value, _) =>
            {
                Assert.Equal(resolver.AddCommand, value.AddCommand);
                Checks++;
                return Task.FromResult(fault == "failed" || fault == "recheck" && Checks > 1 ?
                    new ResolverCheck("ResolverNetwork", null, null, 5) :
                    new ResolverCheck(null, "192.0.2.8", IPAddress.Parse("203.0.113.5"), 5));
            },
            QueryProxy = (ip, _) =>
            {
                Assert.Equal(Address.Host, ip.ToString());
                Assert.True(installed);
                if (fault == "network") throw new IOException();
                queried = true;
                return Task.FromResult(IPAddress.Parse("203.0.113.5"));
            }
        };

        private object Statistics()
        {
            if (fault == "unsupported") return new { message = "n/a" };
            int received = queried ? fault == "concurrent-query" ? 2 : 1 : 0;
            int forwarded = queried && fault != "cached" ? 1 : 0;
            int plain = queried && fault == "plaintext" ? 1 : 0;
            int secure = forwarded - plain;
            var text = $"Total incoming requests: {received}\nProxy requests sent: {forwarded}\nDNS Servers\n" +
                "Ip Port R.Sent A.Rcvd NX.Rcvd\n";
            var source = fault == "changed-servers" && Checks > 1 ? "192.0.2.5" : "192.0.2.4";
            if (!installed || fault == "plaintext") text += $"{source} 53 {plain} {plain} 0\n";
            var result = new Dictionary<string, object>();
            if (installed)
            {
                text += $"127.0.0.1 40500 {secure} {secure} 0\n";
                if (resolver.Url != null) result["proxy-https"] = new Dictionary<string, object>
                    { ["server-https"] = new[] { new { uri = resolver.Url.AbsoluteUri, format = "dnsm" } } };
                else result["proxy-tls"] = new Dictionary<string, object>
                    { ["server-tls"] = new[] { new { address = "192.0.2.8", port = 853,
                        sni = fault == "wrong-server" ? "wrong.example" : resolver.Name } } };
            }
            result["proxy-stat"] = text;
            return result;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt": response.Content = new StringContent(Saved); break;
                case "/rci/show/running-config": response.Content = JsonContent.Create(new { message = Running.Split('\n') }); break;
                case "/rci/show/dns-proxy": response.Content = JsonContent.Create(Statistics()); break;
                case "/rci/":
                    using (var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = json!.RootElement.GetProperty("parse").GetString()!;
                        Commands.Add(command);
                        if (command == resolver.AddCommand) installed = true;
                        else if (command == resolver.RemoveCommand) installed = false;
                        else if (command == RouteDraft.InterceptCommand) intercept = fault != "reject-intercept";
                        else if (command == "no " + RouteDraft.InterceptCommand) intercept = false;
                        else if (command == Save) Saved = Running;
                        else Assert.Fail("Unexpected command.");
                    }
                    response.Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } });
                    break;
                default: Assert.Fail("Unexpected request."); break;
            }
            return response;
        }
    }
}
