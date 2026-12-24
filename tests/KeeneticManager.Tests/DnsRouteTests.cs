using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public partial class DnsRouteTests
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private const string Base = """
        interface Wireguard0
            description Amsterdam
        !
        interface ISP
            ip global 100
        !
        ip route 192.0.2.0/24 ISP
        object-group fqdn News
            include news.example
        exit
        dns-proxy
            cache-size 100
            route object-group News ISP auto
        exit
        """;
    private const string Id = "domain-name-list-0";
    private const string Group = "object-group fqdn " + Id;
    private const string Route = "dns-proxy route object-group " + Id;
    private static readonly DnsRouteBinding Tunnel = new("Wireguard0", true, true);

    private static string Config(string entries, string? destination = null, string description = "Work")
    {
        var text = Base + $"\n{Group}\n    description \"{description}\"" + entries + "\nexit";
        return destination == null ? text : text.Replace("cache-size 100", $"cache-size 100\n    route object-group {Id} {destination}");
    }

    private const string One = "\n    include example.com";
    private const string Two = One + "\n    include example.org";

    [Fact]
    public void Reads_blocks_flat_commands_exclusions_and_display_names()
    {
        var table = new DnsRouteTable(Config(Two + "\n    exclude mail.example.org", Tunnel.ToString(), @"\xd0\xa2ест") +
            "\nobject-group fqdn more include cdn.example\nobject-group fqdn more include 2001:db8::1\ndns-proxy route object-group more ISP");
        Assert.Equal(3, table.Lists.Count());
        var work = table.Find(Id)!;
        Assert.Null(work.Unsupported);
        Assert.Equal("Тест", work.Name);
        Assert.Equal(Tunnel, work.Route);
        Assert.Equal(["example.com", "example.org"], work.Includes);
        Assert.Equal("mail.example.org", Assert.Single(work.Excludes));
        Assert.Equal(["2001:db8::1", "cdn.example"], table.Find("more")!.Includes);
        Assert.Equal(new DnsRouteBinding("ISP", false, false), table.Find("more")!.Route);
    }

    [Fact]
    public void Router_counts_are_separate_from_configured_names_and_runtime_entries()
    {
        using var json = JsonDocument.Parse("""
            {"group":[{"group-name":"News","ipv4-addresses-count":0,"ipv6-addresses-count":2,
                       "entry":[{"fqdn":"cdn.news.example","type":"runtime",
                                 "ipv6":[{"address":"2001:db8::1","ttl":3},{"address":"2001:db8::2","ttl":5}]}]},
                      {"group-name":"Other","ipv4-addresses-count":-1}]}
            """);
        var data = DnsListStatus.Read(json.RootElement);
        Assert.Equal(0, data["News"].IPv4);
        Assert.Equal(2, data["News"].IPv6);
        var domain = Assert.Single(data["News"].Entries);
        Assert.Equal("cdn.news.example", domain.Domain);
        Assert.Empty(domain.IPv4);
        Assert.Equal(["2001:db8::1", "2001:db8::2"], domain.IPv6);
        Assert.Null(data["Other"].IPv4);
        Assert.Null(data["Other"].IPv6);
    }

    [Fact]
    public void First_route_may_create_a_dns_proxy_block_without_masking_other_settings()
    {
        const string initial = "interface Wireguard0\nexit";
        var draft = new RouteDraft(Address, initial);
        Assert.Null(draft.StageDnsList(null, "Work", "example.com", "", Tunnel));
        var plan = draft.DnsRoutes!;
        var config = initial + $"\n{Group}\n    description Work\n    include example.com\nexit\n" +
            $"dns-proxy\n    route object-group {Id} {Tunnel}\nexit";
        Assert.True(plan.Matches(config, plan.After));
        Assert.False(plan.Matches(config.Replace("dns-proxy", "dns-proxy\n    debug"), plan.After));
        Assert.False(plan.Matches(config.Replace("auto reject", "auto"), plan.After));
        Assert.False(plan.Matches(config.Replace("example.com", "example.org"), plan.After));
    }

    [Fact]
    public void Alias_and_interface_are_equivalent_only_when_unambiguous()
    {
        var saved = Config(One, "VPN auto").Replace("description Amsterdam", "rename VPN");
        var running = saved.Replace("VPN auto", "Wireguard0 auto");
        var draft = new RouteDraft(Address, saved);
        Assert.True(draft.MatchesSnapshot(running));
        Assert.Null(draft.StageDnsList(Id, "Work", "example.com", "", Tunnel));
        var plan = draft.DnsRoutes!;
        Assert.Equal($"{Route} {Tunnel}", Assert.Single(plan.Steps).Command);
        Assert.True(plan.Matches(running.Replace("Wireguard0 auto", "Wireguard0 auto reject"), plan.After));
        Assert.True(plan.Matches(saved.Replace("VPN auto", "VPN auto reject"), plan.After));
        var ambiguous = new RouteDraft(Address, saved + "\ninterface OpenVPN0\n    rename VPN\nexit");
        Assert.NotNull(ambiguous.StageDnsList(Id, "Work", "example.com", "", Tunnel));
    }

    [Fact]
    public void New_list_has_a_distinct_id_canonical_members_and_an_optional_route()
    {
        var draft = new RouteDraft(Address, Config(One));
        Assert.Null(draft.StageDnsList(null, "Медиа", "Example.org.\r\nexample.org\nпример.рф\n", "mail.example.org", null));
        var plan = draft.DnsRoutes!;
        Assert.Equal("domain-name-list-1", plan.Id);
        Assert.Equal(["example.org", "xn--e1afmkfd.xn--p1ai"], plan.After!.Includes);
        Assert.Null(plan.After.Route);
        Assert.Equal(4, plan.Steps.Count);
        Assert.True(draft.HasExclusivePlan);
        Assert.False(draft.StageAddition("198.51.100.1", "ISP"));
        Assert.NotNull(draft.StageDnsList(Id, "Work", "", "", null, true));
        Assert.Same(plan, draft.DnsRoutes);
        draft.Undo(0);
        Assert.Null(draft.DnsRoutes);
        Assert.Equal(0, draft.PlanCount);
    }

    [Theory]
    [InlineData("News", "x.example", "", "ISP")]
    [InlineData("Name\";system reboot", "x.example", "", "ISP")]
    [InlineData("Name\nsystem reboot", "x.example", "", "ISP")]
    [InlineData("Name", "", "", "ISP")]
    [InlineData("Name", "*.example.org", "", "ISP")]
    [InlineData("Name", "https://example.com", "", "ISP")]
    [InlineData("Name", "example.com;system reboot", "", "ISP")]
    [InlineData("Name", "example.com", "EXAMPLE.COM.", "ISP")]
    [InlineData("Name", "example.com", "no ip route default", "ISP")]
    [InlineData("Name", "example.com", "", "Missing")]
    [InlineData("Name", "example.com", "", "ISP\nsystem reboot")]
    public void Invalid_input_cannot_create_a_plan(string name, string entries, string excluded, string exit)
    {
        var draft = new RouteDraft(Address, Base);
        Assert.NotNull(draft.StageDnsList(null, name, entries, excluded, new(exit, true, false)));
        Assert.Null(draft.DnsRoutes);
    }

    [Theory]
    [InlineData("\nip policy Work\n    dns-proxy route object-group domain-name-list-0 ISP auto\nexit")]
    [InlineData("\ndns-proxy route object-group domain-name-list-0 192.0.2.3 ISP auto")]
    [InlineData("\ndns-proxy route object-group domain-name-list-0 ISP")]
    [InlineData("\nobject-group fqdn domain-name-list-0\n    include another.example\nexit")]
    [InlineData("\nobject-group fqdn domain-name-list-0 unexpected command")]
    [InlineData("\npermit ip object-group fqdn domain-name-list-0 any")]
    public void Unexpected_members_multiple_routes_and_shared_lists_are_read_only(string extra)
    {
        var draft = new RouteDraft(Address, Config(One, Tunnel.ToString()) + extra);
        Assert.NotNull(draft.DnsLists.Find(Id)!.Unsupported);
        Assert.NotNull(draft.StageDnsList(Id, "Work", "example.org", "", Tunnel));
        Assert.NotNull(draft.StageDnsList(Id, "", "", "", null, true));
        Assert.Equal(0, draft.PlanCount);
        Assert.Null(draft.StageDnsList("News", "News", "news.example", "", null));
    }

    [Fact]
    public async Task Only_commands_of_the_current_dns_plan_are_accepted()
    {
        var device = new Device(Base);
        using var client = new RouterClient(Address, device);
        var draft = new RouteDraft(Address, Base);
        Assert.Null(draft.StageDnsList(null, "Work", "example.com", "", Tunnel));
        foreach (var command in new[] { "no dns-proxy route", "no object-group fqdn News",
            $"{Route} ISP", $"{Group} include other.example" })
        {
            var error = await Assert.ThrowsAsync<RouterException>(() =>
                client.SendLiveCommandAsync(command, default, dnsRoutes: draft.DnsRoutes));
            Assert.Equal(RouterError.CommandFailed, error.Kind);
        }
        Assert.Empty(device.Commands);
    }

    [Fact]
    public void Moving_items_to_exclusions_keeps_unchanged_addresses_and_routes()
    {
        var config = Config(Two + "\n    include 192.0.2.0/24\n    exclude static.example", Tunnel.ToString());
        var draft = new RouteDraft(Address, config);
        Assert.Null(draft.StageDnsList(Id, "Work", "example.com\nstatic.example\n192.0.2.0/24", "example.org", Tunnel));
        Assert.Equal([$"no {Group} include example.org", $"{Group} exclude example.org",
            $"no {Group} exclude static.example", $"{Group} include static.example"], draft.DnsRoutes!.Steps.Select(s => s.Command));
    }

    [Fact]
    public void Detach_does_not_delete_the_list_and_delete_removes_only_its_own_route_first()
    {
        var draft = new RouteDraft(Address, Config(One, Tunnel.ToString()));
        Assert.Equal("DnsListUnchanged", draft.StageDnsList(Id, "Work", "example.com", "", Tunnel));
        Assert.Null(draft.StageDnsList(Id, "Work", "example.com", "", null));
        Assert.Equal($"no {Route} Wireguard0", Assert.Single(draft.DnsRoutes!.Steps).Command);
        Assert.True(draft.DnsRoutes.Matches(Config(One), draft.DnsRoutes.After));
        draft.Undo(0);
        Assert.Null(draft.StageDnsList(Id, "", "", "", null, true));
        Assert.Equal([$"no {Route} Wireguard0", $"no {Group}"], draft.DnsRoutes!.Steps.Select(s => s.Command));
        Assert.True(draft.DnsRoutes.Matches(Base, null));
        Assert.False(draft.DnsRoutes.Matches(Base + $"\n{Route} Wireguard0 auto", null));
        Assert.False(draft.DnsRoutes.Matches(Base.Replace("News ISP", "News Wireguard0"), null));
    }

    [Fact]
    public async Task Rejected_list_deletion_restores_the_original_binding_without_saving()
    {
        var initial = Config(One, Tunnel.ToString());
        var draft = new RouteDraft(Address, initial);
        Assert.Null(draft.StageDnsList(Id, "", "", "", null, true));
        var device = new Device(initial,
            ($"no {Route} Wireguard0", Config(One)),
            ($"no {Group}", Config(One)),
            ($"{Route} {Tunnel}", initial));
        using var client = new RouterClient(Address, device);
        var failure = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(RouterError.DnsRoutesRestored, failure.Kind);
        Assert.Equal(initial, device.Running);
        Assert.Equal(initial, device.Saved);
        Assert.Equal(3, device.Commands.Count);
    }

    [Fact]
    public async Task A_lost_save_response_never_triggers_rollback_or_retry()
    {
        var initial = Config(One, Tunnel.ToString());
        var draft = new RouteDraft(Address, initial);
        Assert.Null(draft.StageDnsList(Id, "", "", "", null, true));
        var device = new Device(initial, ($"no {Route} Wireguard0", Config(One)), ($"no {Group}", Base)) { LoseResponse = 3 };
        using var client = new RouterClient(Address, device);
        await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(Base, device.Saved);
        Assert.Equal(3, device.Commands.Count);
        Assert.Equal("system configuration save", device.Commands.Last());
    }

    [Fact]
    public async Task Enabling_routing_for_an_existing_list_preserves_members_and_exclusions()
    {
        const string entries = Two + "\n    exclude mail.example.org";
        const string command = Route + " Wireguard0 auto";
        var initial = Config(entries);
        var expected = Config(entries, "Wireguard0 auto");
        var device = new Device(initial, (command, expected));
        var draft = new RouteDraft(Address, initial);
        Assert.Null(draft.StageDnsList(Id, "Work", "example.com\nexample.org", "mail.example.org",
            new DnsRouteBinding("Wireguard0", true, false)));
        using var client = new RouterClient(Address, device);
        Assert.Equal(expected, await client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal([command, "system configuration save"], device.Commands);
        Assert.Equal(expected, device.Saved);
        Assert.Equal(expected, device.Running);
    }

    [Fact]
    public async Task Edit_verifies_every_step_and_saves_only_the_expected_configuration()
    {
        var initial = Config(Two, "ISP auto");
        var device = new Device(initial,
            ($"{Group} description \"Project\"", Config(Two, "ISP auto", "Project")),
            ($"no {Group} include example.org", Config(One, "ISP auto", "Project")),
            ($"no {Route} ISP", Config(One, description: "Project")),
            ($"{Route} {Tunnel}", Config(One, Tunnel.ToString(), "Project")));
        var draft = new RouteDraft(Address, initial);
        Assert.Null(draft.StageDnsList(Id, "Project", "example.com", "", Tunnel));
        using var client = new RouterClient(Address, device);
        var saved = await client.ApplyRoutesAsync(draft, null, default);
        Assert.Equal(Config(One, Tunnel.ToString(), "Project"), saved);
        Assert.Equal(saved, device.Running);
        Assert.Equal("system configuration save", device.Commands.Last());
        Assert.Equal(5, device.Commands.Count);
    }

    [Theory]
    [InlineData("stale", RouterError.StateMismatch, 0)]
    [InlineData("ignored", RouterError.DnsRoutesRestored, 3)]
    [InlineData("lost", RouterError.DnsRoutesRestored, 3)]
    [InlineData("foreign", RouterError.StateMismatch, 2)]
    public async Task Interrupted_writes_recover_only_recognized_steps(string fault, RouterError error, int count)
    {
        string changed = fault == "ignored" ? Config("") : Config(One);
        var device = new Device(Base,
            ($"{Group} description \"Work\"", Config("")),
            ($"{Group} include example.com", changed + (fault == "foreign" ? "\nforeign" : "")),
            ($"no {Group}", Base)) { LoseResponse = fault == "lost" ? 2 : 0 };
        if (fault == "stale") device.Running += "\nforeign";
        using var client = new RouterClient(Address, device);
        var draft = new RouteDraft(Address, Base);
        Assert.Null(draft.StageDnsList(null, "Work", "example.com", "", Tunnel));
        var failure = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(error, failure.Kind);
        Assert.Equal(count, device.Commands.Count);
        Assert.Equal(Base, device.Saved);
        if (error == RouterError.DnsRoutesRestored) Assert.Equal(Base, device.Running);
        else Assert.Contains("foreign", device.Running);
    }

    [AvaloniaFact]
    public async Task Saved_nonstandard_exit_is_only_offered_for_its_list_and_survives_domain_edits()
    {
        var config = Config(One, "Bridge0 auto") + "\ninterface Bridge0\n    description Home\ninterface WifiMaster0";
        var device = new Device(config);
        var directory = Directory.CreateTempSubdirectory();
        var window = new MainWindow(Path.Combine(directory.FullName, "router.txt"), address => new RouterClient(address, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Open(string id)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Click(Find<ItemsControl>("DnsListRows").GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "DnsOpen" && b.DataContext is DnsListRow row && row.Id == id));
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click(Find<Button>("ConnectButton"));
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, timeout.Token);
            Find<TabControl>("RouteTabs").SelectedItem = Find<TabItem>("DnsRoutesTab");
            while (device.CounterReads == 0) await Task.Delay(10, timeout.Token);
            var picker = Find<ComboBox>("DnsListExit");
            Open(Id);
            Assert.Equal(["", "ISP", "Wireguard0", "Bridge0"], picker.Items.Cast<string>());
            Assert.Equal("Bridge0", picker.SelectedItem);
            Click(Find<Button>("DnsClose"));
            Open("News");
            Assert.Equal(["", "ISP", "Wireguard0"], picker.Items.Cast<string>());
            Assert.Equal("ISP", picker.SelectedItem);
            Click(Find<Button>("DnsClose"));
            Open(Id);
            Find<TextBox>("DnsIncludes").Text += "\nexample.org";
            Click(Find<Button>("DnsListStage"));
            var plan = Assert.Single(Find<ListBox>("PlanList").Items.OfType<PlanRow>());
            Assert.Contains($"{Group} include example.org", plan.Commands);
            Assert.DoesNotContain("dns-proxy route", plan.Commands);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); directory.Delete(true); }
    }

    [AvaloniaFact]
    public async Task File_shows_configured_lists_without_fabricating_addresses_or_allowing_writes()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()), _ => throw new InvalidOperationException());
        window.Show();
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Config(Two)));
            await window.ReadConfigurationAsync("startup.txt", stream);
            window.FindControl<TabControl>("RouteTabs")!.SelectedItem = window.FindControl<TabItem>("DnsRoutesTab");
            var rows = window.FindControl<ItemsControl>("DnsListRows")!.Items.Cast<DnsListRow>().ToArray();
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row => Assert.Equal("—", row.IPv4));
            Assert.False(window.FindControl<Button>("DnsListAdd")!.IsEnabled);
            Assert.False(window.FindControl<Button>("DnsListRefresh")!.IsEnabled);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("ru", 1100)]
    [InlineData("en", 720)]
    public async Task Tab_reads_router_addresses_and_only_applies_after_approval(string language, int width)
    {
        var device = new Device(Base,
            ($"{Group} description \"Work\"", Config("")),
            ($"{Group} include example.com", Config(One)),
            ($"{Group} include example.org", Config(Two)),
            ($"{Route} {Tunnel}", Config(Two, Tunnel.ToString())));
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var window = new MainWindow(path, address => new RouterClient(address, device)) { Width = width };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Until(Func<bool> check)
        {
            while (!check()) await Task.Delay(10, limit.Token);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            await Until(() => Find<Grid>("RoutesPage").IsVisible);
            Assert.Equal(0, device.CounterReads);
            Find<TabControl>("RouteTabs").SelectedItem = Find<TabItem>("DnsRoutesTab");
            var rows = Find<ItemsControl>("DnsListRows");
            await Until(() => rows.Items.Cast<DnsListRow>().Any(row => row.IPv4 == "1"));
            var news = Assert.Single(rows.Items.Cast<DnsListRow>());
            Assert.Equal("0", news.IPv6);
            Assert.Equal(1, news.Count);
            Click("DnsListRefresh");
            await Until(() => device.CounterReads == 2 && rows.Items.Cast<DnsListRow>().Any(row => row.IPv4 == "1"));
            await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-lists-" + language);
            rows.GetVisualDescendants().OfType<Button>().First(b => Equals(b.DataContext, news))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("192.0.2.19", Assert.Single(Find<ItemsControl>("DnsAddressGroups").Items.Cast<DnsDomainRow>()).IPv4);
            Assert.False(Find<Button>("DnsToRoutes").IsVisible);
            Assert.Equal("news.example", Find<TextBox>("DnsIncludes").Text);
            Click("DnsListDelete");
            var plan = Find<ListBox>("PlanList");
            var removal = Assert.IsType<PlanRow>(Assert.Single(plan.Items.Cast<object>()));
            Assert.Contains("no object-group fqdn News", removal.Commands);
            Assert.Empty(device.Commands);
            await Until(() => plan.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.DataContext, removal)));
            plan.GetVisualDescendants().OfType<Button>().First(b => Equals(b.DataContext, removal))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(0, plan.ItemCount);
            Assert.True(Find<Grid>("DnsListEditor").IsEffectivelyVisible);
            Click("DnsClose");
            Click("DnsListAdd");
            Assert.Equal("", Find<ComboBox>("DnsListExit").SelectedItem);
            Find<TextBox>("DnsListName").Text = "Work";
            Find<TextBox>("DnsIncludes").Text = "example.org\nexample.com";
            Find<ComboBox>("DnsListExit").SelectedItem = "Wireguard0";
            Find<CheckBox>("DnsListReject").IsChecked = true;
            await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-edit-" + language);
            Click("DnsListStage");
            Assert.Contains($"{Route} {Tunnel}", Assert.IsType<PlanRow>(Assert.Single(plan.Items.Cast<object>())).Commands);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            await Until(() => plan.ItemCount == 0 && device.Saved != Base);
            Assert.Equal(Config(Two, Tunnel.ToString()), device.Saved);
            Assert.True(Find<Grid>("RoutesPage").IsVisible);
            await Until(() => rows.ItemCount == 2 && device.CounterReads == 3);
            if (DocumentationTests.CaptureEnabled)
            {
                Find<ComboBox>("ThemePicker").SelectedIndex = 2;
                window.Width = 720;
                await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-narrow-" + language);
                window.Height = 440;
                await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-small-" + language);
            }
            Find<TextBox>("DnsListSearch").Text = "example.org";
            await Until(() => rows.ItemCount == 1);
            Assert.Equal("Work", Assert.IsType<DnsListRow>(rows.Items[0]).Name);
            device.RejectCounters = true;
            Click("DnsListRefresh");
            await Until(() => Find<Button>("DnsListRefresh").IsEnabled);
            Assert.Equal("—", Assert.IsType<DnsListRow>(rows.Items[0]).IPv4);
            Assert.True(Find<Button>("DnsListAdd").IsEnabled);
            Assert.Equal(5, device.Commands.Count);
        }
        finally { window.Close(); directory.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Dns_workspace_supports_quick_routing_search_and_safe_editing(string language)
    {
        string[] names = ["Arturia", "CapCut", "ChatGPT", "Claude", "Cloudflare", "Discord", "Dropbox",
            "GitHub", "Google", "Notion", "Reddit", "Spotify", "Telegram", "YouTube"];
        string[] domains = ["chatgpt.com", "auth.openai.com", "cdn.oaistatic.com", "files.oaiusercontent.com", "openai.com"];
        var config = new StringBuilder(Base + "\ninterface Wireguard1\n    description London\n!\n");
        config.AppendLine("interface Bridge0\ninterface WifiMaster0\ninterface GigabitEthernet0\n!");
        var counters = new List<Dictionary<string, object>>();
        for (int i = 0; i < names.Length; i++)
        {
            var id = $"domain-name-list-{i}";
            var members = i == 2 ? domains : Enumerable.Range(0, 1 + i % 4)
                .Select(j => $"cdn{j}.{names[i].ToLowerInvariant()}.example").ToArray();
            config.AppendLine($"object-group fqdn {id}\n    description \"{names[i]}\"");
            foreach (var member in members) config.AppendLine($"    include {member}");
            if (i == 2) config.AppendLine("    exclude status.openai.com");
            config.AppendLine("exit");
            var target = (i % 4) switch { 0 => "ISP auto", 1 => "Wireguard1 auto", 2 => "Wireguard0 auto reject", _ => null };
            if (target != null) config.AppendLine($"dns-proxy route object-group {id} {target}");
            counters.Add(new()
            {
                ["group-name"] = id, ["ipv4-addresses-count"] = i % 3 == 0 ? 0 : i + 1,
                ["ipv6-addresses-count"] = i % 3, ["entry"] = i == 2 ? new[]
                    { new { fqdn = "chatgpt.com", ipv4 = new[] { new { address = "192.0.2.18" } } } } : new object[0]
            });
        }
        var previous = "dns-proxy route object-group domain-name-list-2 Wireguard0 auto reject";
        var without = config.ToString().Replace(previous, "");
        var moved = config.ToString().Replace(previous, previous.Replace("Wireguard0", "Wireguard1"));
        var device = new Device(config.ToString(), ("no dns-proxy route object-group domain-name-list-2 Wireguard0", without),
            ("dns-proxy route object-group domain-name-list-2 Wireguard1 auto reject", moved))
            { Counters = JsonSerializer.Serialize(new { group = counters }) };
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var window = new MainWindow(path, address => new RouterClient(address, device)) { Width = 1310, Height = 826 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Click(string name) => Press(Find<Button>(name));
        var rows = Find<ItemsControl>("DnsListRows");
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        Button RowButton(string name, string control = "DnsOpen")
        {
            Layout();
            return rows.GetVisualDescendants().OfType<Button>().First(b => b.Name == control && b.DataContext is DnsListRow row && row.Name == name);
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        window.Show();
        try
        {
            Find<ComboBox>("ThemePicker").SelectedIndex = 2;
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<TabControl>("RouteTabs").SelectedItem = Find<TabItem>("DnsRoutesTab");
            while (!rows.Items.OfType<DnsListRow>().Any(r => r.IPv4 == "3")) await Task.Delay(10, limit.Token);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-table-" + language);
            Click("DnsListDomainTitle");
            Assert.Equal("ChatGPT", Assert.IsType<DnsListRow>(rows.Items[0]).Name);
            Click("DnsListNameTitle");
            Press(RowButton("ChatGPT"));
            Layout();
            Assert.True(Find<Border>("DnsListsView").IsEffectivelyVisible);
            Assert.True(Find<Grid>("DnsListEditor").IsEffectivelyVisible);
            Assert.Equal(["", "ISP", "Wireguard0", "Wireguard1"], Find<ComboBox>("DnsListExit").Items.Cast<string>());
            Assert.Equal("Wireguard0", Find<ComboBox>("DnsListExit").SelectedItem);
            Assert.False(Find<Button>("DnsListStage").IsEnabled);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-workspace-" + language);
            Click("DnsShowAddresses");
            Layout();
            Assert.Contains(Find<ItemsControl>("DnsAddressGroups").GetVisualDescendants().OfType<SelectableTextBlock>(),
                b => b.IsEffectivelyVisible && b.Text == "192.0.2.18");
            Assert.False(Find<Button>("DnsFoldAll").IsVisible);
            Click("DnsShowExcludes");
            var exclusions = Find<TextBox>("DnsExcludes");
            exclusions.Text = "status.openai.com\nopenai.com";
            Click("DnsListStage");
            Assert.Equal("openai.com", exclusions.SelectedText);
            Assert.Contains("2", Find<TextBlock>("DnsListIssue").Text);
            Press(RowButton("Cloudflare"));
            Assert.True(Find<StackPanel>("DnsDiscardActions").IsVisible);
            Click("DnsKeepEditing");
            Assert.Equal("ChatGPT", Find<TextBox>("DnsListName").Text);
            Press(RowButton("Cloudflare"));
            Click("DnsDiscard");
            Assert.Equal("Cloudflare", Find<TextBox>("DnsListName").Text);
            window.Width = 720;
            Layout();
            Assert.False(Find<Border>("DnsListsView").IsVisible);
            Click("DnsClose");
            var filter = Find<ComboBox>("DnsRouteFilter");
            filter.SelectedIndex = 1;
            Assert.All(rows.Items.Cast<DnsListRow>(), r => Assert.Equal(language == "ru" ? "Без маршрута" : "No route", r.Exit));
            filter.SelectedIndex = 0;
            var search = Find<TextBox>("DnsListSearch");
            search.Text = "test.example";
            Layout();
            Assert.True(Find<Button>("DnsFromSearch").IsVisible);
            Click("DnsFromSearch");
            Assert.Equal("test.example", Find<TextBox>("DnsIncludes").Text);
            Assert.Equal("test.example", Find<TextBox>("DnsListName").Text);
            Click("DnsClose");
            Click("DnsDiscard");
            search.Text = "auth.openai";
            Layout();
            Assert.Equal("auth.openai.com", Assert.Single(rows.Items.Cast<DnsListRow>()).Match);
            var button = RowButton("ChatGPT", "DnsQuickRoute");
            Press(button);
            var menu = Assert.IsType<MenuFlyout>(FlyoutBase.GetAttachedFlyout(button));
            Assert.Equal(["ChatGPT", "ISP", "Amsterdam (Wireguard0)", "London (Wireguard1)",
                language == "ru" ? "Без маршрута" : "No route"], menu.Items.OfType<MenuItem>().Select(i => i.Header));
            var item = menu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString()?.Contains("London") == true);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.Hide();
            var plan = Assert.Single(Find<ListBox>("PlanList").Items.OfType<PlanRow>());
            Assert.Contains("Amsterdam (Wireguard0) → London (Wireguard1)", plan.Description);
            Assert.Contains("domain-name-list-2 Wireguard1 auto reject", plan.Commands);
            Assert.DoesNotContain("include", plan.Commands);
            Assert.Empty(device.Commands);
            Click("ApplyPlanButton");
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Layout();
            Assert.Equal(moved, device.Saved);
            Assert.Equal("auth.openai", search.Text);
            Assert.Equal("London", Assert.Single(rows.Items.Cast<DnsListRow>()).Caption);
            Assert.False(Find<Grid>("DnsListEditor").IsVisible);
        }
        finally { window.Close(); directory.Delete(true); }
    }

    private static readonly ServiceProfile Work = ServiceProfile.Parse("Google",
        "route add 203.0.113.0 mask 255.255.255.0 0.0.0.0", ["example.com"]);
    private static readonly ServiceSelection ViaTunnel = new(Work.Name, new(Work, "Wireguard0"));
    private static readonly ActiveRoute[] BasePaths = [new("192.0.2.0/24", "ISP", "0.0.0.0", 10)];

    [Fact]
    public void Service_dns_reuses_only_an_exact_list_and_keeps_flags_and_exclusions()
    {
        var draft = new RouteDraft(Address, Config(One + "\n    exclude mail.example.com", "ISP auto reject"));
        var result = draft.StageServiceWithDns(Work.Name, "Wireguard0", "EXAMPLE.com.\nexample.com", null, []);
        Assert.Equal(1, result.Added);
        Assert.Empty(draft.Changes);
        var plan = draft.DnsRoutes!;
        Assert.Equal(Id, plan.Id);
        Assert.Equal(Tunnel, plan.After!.Route);
        Assert.Contains("mail.example.com", plan.After.Excludes);
        Assert.Equal([$"no {Route} ISP", $"{Route} {Tunnel}"], plan.Steps.Select(step => step.Command));
        draft.Undo(0);
        Assert.Null(draft.DnsServiceName);
        Assert.Equal(1, draft.StageServiceWithDns(Work.Name, null, "example.com", null, []).Added);
        Assert.Equal($"no {Route} ISP", Assert.Single(draft.DnsRoutes!.Steps).Command);
        Assert.NotNull(draft.DnsRoutes.After);
    }

    [Theory]
    [InlineData("example.com", "ServiceSharedDns")]
    [InlineData("cdn.example.com", "ServiceSharedDns")]
    [InlineData("192.0.2.1", "ServiceInvalidDomains")]
    [InlineData("https://example.com", "ServiceInvalidDomains")]
    [InlineData("", "ServiceInvalidDomains")]
    public void Service_dns_rejects_shared_or_invalid_domains_before_staging_ipv4(string domains, string issue)
    {
        var draft = new RouteDraft(Address, Config(Two, "ISP auto"));
        Assert.Equal(issue, draft.StageServiceWithDns(Work.Name, "Wireguard0", domains, ViaTunnel, BasePaths).Issue);
        Assert.Equal(0, draft.PlanCount);
        Assert.Null(draft.Rebuild);
        Assert.Null(draft.DnsRoutes);
    }

    [Fact]
    public void Service_dns_only_stages_the_missing_part_and_protects_unrelated_lists()
    {
        var existingDns = new RouteDraft(Address, Config(One, Tunnel.ToString()));
        Assert.Equal(1, existingDns.StageServiceWithDns(Work.Name, "Wireguard0", "example.com", ViaTunnel, BasePaths).Added);
        Assert.Null(existingDns.DnsRoutes);
        Assert.Single(existingDns.Changes);
        var existingIp = new RouteDraft(Address, Base + "\nip route 203.0.113.0/24 Wireguard0 !KM:Google");
        Assert.Equal(1, existingIp.StageServiceWithDns(Work.Name, "Wireguard0", "example.com", ViaTunnel,
            [.. BasePaths, new("203.0.113.0/24", "Wireguard0", "0.0.0.0", 10)]).Added);
        Assert.Empty(existingIp.Changes);
        Assert.NotNull(existingIp.DnsRoutes);
        var other = new RouteDraft(Address, Config(One, "ISP auto"));
        Assert.Equal("ServiceSharedDns", other.StageServiceWithDns(Work.Name, "Wireguard0", "example.com",
            null, [], manualDomains: true).Issue);
        Assert.Equal(0, other.PlanCount);
    }

    [Fact]
    public void Service_conflicts_and_undo_do_not_leave_half_a_plan()
    {
        var draft = new RouteDraft(Address, Base);
        var result = draft.StageServiceWithDns(Work.Name, "Wireguard0", "example.com", ViaTunnel,
            [.. BasePaths, new("203.0.113.0/24", "ISP", "0.0.0.0", 10)]);
        Assert.NotNull(result.Conflict);
        Assert.Equal(0, draft.PlanCount);
        Assert.Null(draft.DnsRoutes);
        Assert.Equal(2, draft.StageServiceWithDns(Work.Name, "Wireguard0", "example.com", ViaTunnel, BasePaths).Added);
        Assert.Equal(1, draft.PlanCount);
        Assert.NotNull(draft.StageServiceSelections([new(Work.Name, null)], BasePaths).Conflict);
        Assert.NotNull(draft.Rebuild);
        draft.Undo(0);
        Assert.Null(draft.DnsRoutes);
        Assert.Empty(draft.Changes);
        Assert.Equal(0, draft.PlanCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Service_dns_failure_rolls_back_both_parts_only_in_a_known_state(bool foreign)
    {
        var draft = new RouteDraft(Address, Base);
        Assert.Equal(2, draft.StageServiceWithDns("Google", "Wireguard0", "example.com", ViaTunnel, BasePaths).Added);
        var add = Assert.Single(draft.Changes).AddCommand!;
        var withAddress = Base + "\n" + add;
        var device = new Device(Base,
            (add, withAddress),
            ($"{Group} description \"Google\"", Config("", description: "Google") + "\n" + add),
            ($"{Group} include example.com", Config(One, description: "Google") + "\n" + add + (foreign ? "\nforeign" : "")),
            ($"no {Group}", withAddress),
            ("no ip route 203.0.113.0/24 Wireguard0", Base)) { LoseResponse = 3 };
        using var client = new RouterClient(Address, device);
        var failure = await Assert.ThrowsAsync<RouterException>(() => client.ApplyRoutesAsync(draft, null, default));
        Assert.Equal(foreign ? RouterError.StateMismatch : RouterError.RoutesRestored, failure.Kind);
        Assert.Equal(foreign ? 3 : 5, device.Commands.Count);
        Assert.Equal(Base, device.Saved);
        if (foreign) Assert.Contains("foreign", device.Running);
        else Assert.Equal(Base, device.Running);
    }

    private sealed class Device(string initial, params (string Command, string State)[] steps) : HttpMessageHandler
    {
        public string? Counters { get; init; }
        public string Saved { get; private set; } = initial;
        public string Running { get; set; } = initial;
        public int LoseResponse { get; init; }
        public int CounterReads { get; private set; }
        public bool RejectCounters { get; set; }
        public List<string> Commands { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": break;
                case "/ci/startup-config.txt": response.Content = new StringContent(Saved); break;
                case "/rci/show/running-config": response.Content = JsonContent.Create(new { message = Running.Split('\n') }); break;
                case "/rci/show/ip/route":
                    response.Content = JsonContent.Create(RouteReport.Read(new StringReader(Running)).Routes.Select(row => new
                    {
                        destination = row.Network, @interface = row.Fields.Exit, gateway = "0.0.0.0", metric = 10
                    }));
                    break;
                case "/rci/show/object-group/fqdn":
                    Assert.Equal(HttpMethod.Get, request.Method);
                    CounterReads++;
                    if (RejectCounters) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    response.Content = new StringContent(Counters ?? """
                        {"group":[{"group-name":"News","ipv4-addresses-count":1,"ipv6-addresses-count":0,
                          "entry":[{"fqdn":"news.example","ipv4":[{"address":"192.0.2.19","ttl":60}]}]}]}
                        """, Encoding.UTF8, "application/json");
                    break;
                case "/rci/":
                    using (var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var command = body!.RootElement.GetProperty("parse").GetString()!;
                        Commands.Add(command);
                        if (command == "system configuration save") Saved = Running;
                        else
                        {
                            var step = steps[Commands.Count - 1];
                            Assert.Equal(step.Command, command);
                            Running = step.State;
                        }
                        if (Commands.Count == LoseResponse) throw new HttpRequestException();
                    }
                    response.Content = JsonContent.Create(new { parse = new { status = new[] { new { status = "message" } } } });
                    break;
                default: throw new InvalidOperationException(request.RequestUri.ToString());
            }
            return response;
        }
    }
}
