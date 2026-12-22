using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public partial class DnsRouteTests
{
    [Theory]
    [InlineData("default")]
    [InlineData("System")]
    public void Reads_only_the_default_policy_even_when_another_policy_has_the_same_group(string name)
    {
        using var json = JsonDocument.Parse($$"""
            {"policy":[
              {"policy-name":"Policy0","group":[{"group-name":"News","ipv4-addresses-count":52,
                "entry":[{"fqdn":"other.example","ipv4":["192.0.2.55"]}]}]},
              {"policy-name":"{{name}}","group":[{"group-name":"News","ipv4-addresses-count":1,"ipv6-addresses-count":0,
                "entry":[{"fqdn":"news.example","ipv4":[{"address":"192.0.2.19","ttl":60}]}]}]}
            ]}
            """);
        var data = DnsListStatus.Read(json.RootElement);
        var news = Assert.Single(data).Value;
        Assert.Equal(1, news.IPv4);
        Assert.Equal(0, news.IPv6);
        var domain = Assert.Single(news.Entries);
        Assert.Equal("news.example", domain.Domain);
        Assert.Equal("192.0.2.19", Assert.Single(domain.IPv4));
        Assert.Empty(domain.IPv6);
    }

    [Fact]
    public void Groups_cache_entries_by_domain_and_family_without_counting_shared_IPs_twice_in_one_domain()
    {
        using var json = JsonDocument.Parse("""
            [{"group-name":"News","ipv4-addresses-count":2,"ipv6-addresses-count":1,"entry":[
                {"fqdn":"www.example.","ipv4":["192.0.2.2","192.0.2.2","::1","invalid"]},
                {"fqdn":"WWW.EXAMPLE","ipv6":[{"address":"2001:db8::1"},{"address":"2001:db8:0::1"},"192.0.2.1"]},
                {"fqdn":"cdn.example","ipv4":[{"address":"192.0.2.2"}]},
                {"ipv4":["192.0.2.3"]},
                {"fqdn":"empty.example","ipv6":[false,"invalid"]}]}]
            """);
        var list = DnsListStatus.Read(json.RootElement)["News"];
        Assert.Equal(2, list.IPv4);
        Assert.Equal(1, list.IPv6);
        Assert.Equal(["cdn.example", "www.example", ""], list.Entries.Select(e => e.Domain));
        Assert.Equal("192.0.2.2", Assert.Single(list.Entries[0].IPv4));
        Assert.Equal("192.0.2.2", Assert.Single(list.Entries[1].IPv4));
        Assert.Equal("2001:db8::1", Assert.Single(list.Entries[1].IPv6));
        Assert.Equal("192.0.2.3", Assert.Single(list.Entries[2].IPv4));
    }

    [Theory]
    [InlineData("""[{"group-name":"News","ipv4-addresses":1}]""")]
    [InlineData("""{"group":[{"group-name":"News","ipv4-addresses-count":1}]}""")]
    public void Supports_unscoped_group_formats(string input)
    {
        using var json = JsonDocument.Parse(input);
        Assert.Equal(1, DnsListStatus.Read(json.RootElement)["News"].IPv4);
    }

    [Theory]
    [InlineData("""{"policy":[{"policy-name":"Policy0","group":[{"group-name":"News"}]}]}""")]
    [InlineData("""{"policy":[{"policy-name":"default","group":[]},{"policy-name":"default","group":[]}]}""")]
    [InlineData("""{"policy":[{"policy-name":"default","group":{}}]}""")]
    [InlineData("""{"policy":[{"policy-name":"default","group":[{"group-name":"News"},{"group-name":"News"}]}]}""")]
    public void Rejects_ambiguous_or_malformed_policy_data(string input)
    {
        using var json = JsonDocument.Parse(input);
        Assert.Throws<JsonException>(() => DnsListStatus.Read(json.RootElement));
    }

    [AvaloniaTheory]
    [InlineData("ru", 1020)]
    [InlineData("en", 1310)]
    public async Task Dns_domain_columns_allow_full_IPv6_and_distinguish_empty_from_unavailable(string language, int width)
    {
        const string longest = "2001:db8:ffff:ffff:aaaa:aaaa:bbbb:bbbb";
        var device = new Device(Base + "\nobject-group fqdn Empty include empty.example\nobject-group fqdn Missing include missing.example")
        {
            Counters = $$"""
                {"group":[{"group-name":"News","ipv4-addresses-count":3,"ipv6-addresses-count":2,
                    "entry":[{"fqdn":"accounts.news.example.","ipv4":["192.0.2.10","192.0.2.11"],"ipv6":["{{longest}}"]},
                             {"fqdn":"images.news.example","ipv4":["192.0.2.12"]},{"ipv6":["2001:db8::1"]}]},
                    {"group-name":"Empty","ipv4-addresses-count":0,"ipv6-addresses-count":0}]}
                """
        };
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var window = new MainWindow(path, address => new RouterClient(address, device)) { Width = width, Height = 880 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        var groups = Find<ItemsControl>("DnsAddressGroups");
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        void Open(string id)
        {
            Layout();
            Find<ItemsControl>("DnsListRows").GetVisualDescendants().OfType<Button>()
                .First(b => b.Name == "DnsOpen" && b.DataContext is DnsListRow row && row.Id == id).Press();
            Find<Button>("DnsShowAddresses").Press();
            Layout();
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<ComboBox>("ThemePicker").SelectedIndex = language == "ru" ? 2 : 1;
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<TabControl>("RouteTabs").SelectedItem = Find<TabItem>("DnsRoutesTab");
            while (device.CounterReads == 0 || !Find<Button>("DnsListRefresh").IsEnabled) await Task.Delay(10, limit.Token);
            Open("News");
            Assert.Equal(3, groups.ItemCount);
            var ip = groups.GetVisualDescendants().OfType<SelectableTextBlock>().First(b => b.Text == longest);
            var view = Find<ScrollViewer>("DnsAddressView");
            Assert.True(ip.TranslatePoint(new Point(ip.Bounds.Width, 0), view)!.Value.X <= view.Bounds.Width);
            Assert.Equal(language == "ru" ? "Домен не указан" : "Unspecified domain",
                Assert.IsType<DnsDomainRow>(groups.Items[2]).Domain);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-columns-" + language);
            Open("Empty");
            Assert.Empty(groups.Items);
            Assert.Contains(language == "ru" ? "сейчас нет" : "currently has no", Find<SelectableTextBlock>("DnsListDetails").Text);
            Open("Missing");
            Assert.Empty(groups.Items);
            Assert.Contains("—", Find<TextBlock>("DnsAddressTotals").Text);
            Assert.Contains(language == "ru" ? "не передал" : "supplied no", Find<SelectableTextBlock>("DnsListDetails").Text);
            Assert.Equal(1, device.CounterReads);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); directory.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(1100, 668, "ru")]
    [InlineData(720, 470, "en")]
    public async Task Close_dns_editor_by_mouse_or_escape_without_discarding_edits(int width, int height, string language)
    {
        var config = Base.Replace("News ISP auto", "News Wireguard0 auto reject") + "\n" +
            string.Join('\n', Enumerable.Range(1, 42).Select(i => $"object-group fqdn Site{i} include site{i}.example"));
        var groups = Enumerable.Range(0, 43).Select(i => new Dictionary<string, object>
        {
            ["group-name"] = i == 0 ? "News" : $"Site{i}",
            ["ipv4-addresses-count"] = i == 0 ? 53 : 11,
            ["ipv6-addresses-count"] = i < 32 ? 9 : 8,
            ["entry"] = i == 0 ? Enumerable.Range(1, 53).Select(n => new
            {
                fqdn = n <= 6 ? "assets.news.example." : $"cdn{n}.news.example",
                ipv4 = new[] { new { address = $"192.0.2.{n}" } },
                ipv6 = n <= 9 ? new[] { new { address = $"2001:db8:4010:10{n}::10" } } : []
            }) : []
        });
        var policy = new Dictionary<string, object> { ["policy-name"] = "default", ["group"] = groups };
        var device = new Device(config)
        {
            RejectCounters = true,
            Counters = JsonSerializer.Serialize(new { policy = new[] { policy } })
        };
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var window = new MainWindow(path, address => new RouterClient(address, device)) { Width = width, Height = height };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        var rows = Find<ItemsControl>("DnsListRows");
        var editor = Find<Grid>("DnsListEditor");
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
        Button News()
        {
            Layout();
            return rows.GetVisualDescendants().OfType<Button>().First(b => b.Name == "DnsOpen" &&
                b.DataContext is DnsListRow { Id: "News" });
        }
        void Mouse(Button button)
        {
            Layout();
            Assert.True(button.IsEffectivelyVisible, button.Name);
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Layout();
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<ComboBox>("ThemePicker").SelectedIndex = 2;
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<TabControl>("RouteTabs").SelectedItem = Find<TabItem>("DnsRoutesTab");
            while (device.CounterReads == 0 || !Find<Button>("DnsListRefresh").IsEnabled) await Task.Delay(10, limit.Token);
            Assert.Equal(43, rows.ItemCount);
            Mouse(News());
            Assert.True(editor.IsEffectivelyVisible);
            Mouse(Find<Button>("DnsShowAddresses"));
            Assert.True(Find<ScrollViewer>("DnsAddressView").IsEffectivelyVisible);
            Assert.Contains(language == "ru" ? "недоступен запрос" : "does not support",
                Find<SelectableTextBlock>("DnsListDetails").Text);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-error-" + language);
            Mouse(Find<Button>("DnsClose"));
            Assert.False(editor.IsVisible);
            Assert.True(Find<Border>("DnsListsView").IsEffectivelyVisible);
            device.RejectCounters = false;
            Mouse(Find<Button>("DnsListRefresh"));
            while (device.CounterReads < 2 || !Find<Button>("DnsListRefresh").IsEnabled) await Task.Delay(10, limit.Token);
            Assert.False(Find<TextBlock>("DnsListsStatus").IsVisible);
            Assert.Equal(515, rows.Items.Cast<DnsListRow>().Sum(r => int.Parse(r.IPv4)));
            Assert.Equal(376, rows.Items.Cast<DnsListRow>().Sum(r => int.Parse(r.IPv6)));
            await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-counts-" + language);
            Mouse(News());
            Mouse(Find<Button>("DnsShowAddresses"));
            var details = Find<ItemsControl>("DnsAddressGroups");
            Assert.Equal(48, details.ItemCount);
            Assert.Contains(details.Items.Cast<DnsDomainRow>(), row => row.Domain == "cdn53.news.example");
            var first = Assert.IsType<DnsDomainRow>(details.Items[0]);
            Assert.Equal("assets.news.example", first.Domain);
            SelectableTextBlock Column(string name) => details.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(b => b.Name == name && b.IsEffectivelyVisible && b.DataContext == first);
            var v4 = Column("DnsIPv4");
            var v6 = Column("DnsIPv6");
            Assert.StartsWith("192.0.2.1\n192.0.2.2\n", v4.Text);
            Assert.StartsWith("2001:db8:4010:101::10\n", v6.Text);
            Assert.Equal(v4.TranslatePoint(default, window)!.Value.Y, v6.TranslatePoint(default, window)!.Value.Y);
            v4.SelectionStart = 0;
            v4.SelectionEnd = "192.0.2.1".Length;
            Assert.Equal("192.0.2.1", v4.SelectedText);
            v4.SelectionEnd = 0;
            Assert.False(Find<Button>("DnsToRoutes").IsVisible);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-addresses-" + language);
            var fold = Find<Button>("DnsFoldAll");
            Mouse(fold);
            Assert.All(details.Items.Cast<DnsDomainRow>(), row => Assert.False(row.Expanded));
            Assert.Equal(language == "ru" ? "Развернуть все" : "Expand all", fold.Content);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "dns-domains-" + language);
            Button Header() => details.GetVisualDescendants().OfType<Button>().First(b => b.DataContext == first);
            Mouse(Header());
            Assert.True(first.Expanded);
            Assert.Single(details.Items.Cast<DnsDomainRow>(), row => row.Expanded);
            Mouse(Header());
            Mouse(fold);
            Assert.All(details.Items.Cast<DnsDomainRow>(), row => Assert.True(row.Expanded));
            var addresses = Find<ScrollViewer>("DnsAddressView");
            Assert.True(addresses.IsEffectivelyVisible);
            Assert.True(Find<Border>("DnsEntryTabs").TranslatePoint(default, Find<ScrollViewer>("DnsEditorScroll"))!.Value.Y >= 0);
            Assert.True(addresses.Extent.Height > addresses.Viewport.Height,
                $"Viewport {addresses.Viewport}, extent {addresses.Extent}, text {details.Bounds}, editor {Find<ScrollViewer>("DnsEditorScroll").Extent}");
            addresses.ScrollToEnd();
            Find<ScrollViewer>("DnsEditorScroll").ScrollToEnd();
            Layout();
            Assert.True(addresses.Offset.Y > 0);
            if (width > 1000) Assert.Equal(0, Find<ScrollViewer>("DnsEditorScroll").Offset.Y);
            Mouse(Find<Button>("DnsClose"));
            Assert.False(editor.IsVisible);
            Mouse(News());
            Find<TextBox>("DnsIncludes").Focus();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Layout();
            Assert.False(editor.IsVisible);
            if (width > 1000)
            {
                Mouse(News());
                Mouse(News());
                Assert.False(editor.IsVisible);
            }
            Mouse(News());
            Find<TextBox>("DnsIncludes").Text = "changed.example";
            Mouse(Find<Button>("DnsClose"));
            Assert.True(Find<StackPanel>("DnsDiscardActions").IsEffectivelyVisible);
            Mouse(Find<Button>("DnsKeepEditing"));
            Assert.Equal("changed.example", Find<TextBox>("DnsIncludes").Text);
            Mouse(Find<Button>("DnsClose"));
            Mouse(Find<Button>("DnsDiscard"));
            Assert.False(editor.IsVisible);
            Assert.Equal(2, device.CounterReads);
            Assert.Empty(device.Commands);
        }
        finally { window.Close(); directory.Delete(true); }
    }
}
