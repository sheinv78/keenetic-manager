using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class DnsQueryLogTests
{
    private const string Client = "192.0.2.7";
    private const string Activity = """
        Dec 14 09:00:00 dnsmasq[100]: query[A] API.Example.org. from 192.0.2.7
        query[AAAA] api.example.org from 192.0.2.7
        query[HTTPS] common.example from 192.0.2.7
        query[A] private.example from 192.0.2.8
        reply private.example is 192.0.2.3
        query[PTR] 7.2.0.192.in-addr.arpa from 192.0.2.7
        query[A] https://bad.example/secret from 192.0.2.7
        """;
    private const string Idle = """
        192.0.2.7,common.example,A
        192.0.2.7,idle-only.example,AAAA
        192.0.2.8,api.example.org,A
        """;

    private static MemoryStream Input(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task Comparison_counts_queries_only_for_the_selected_client()
    {
        using var active = Input(Activity);
        using var background = Input(Idle);
        var log = await DnsQueryLog.ReadAsync(active, default);
        var idle = await DnsQueryLog.ReadAsync(background, default);
        Assert.Equal(4, log.Accepted);
        Assert.Equal(3, log.Skipped);
        Assert.Equal([Client, "192.0.2.8"], log.Clients);
        Assert.Equal([new DnsObservation("api.example.org", 2, 0), new DnsObservation("common.example", 1, 1)],
            log.Observe(Client, idle));
        Assert.Equal("private.example", Assert.Single(log.Observe("192.0.2.8", idle)).Domain);
        Assert.Empty(log.Observe("192.0.2.9", idle));
    }

    [Fact]
    public async Task Tabular_input_groups_normalized_names_and_ignores_unrelated_lines()
    {
        using var input = Input("\uFEFF2001:db8::1\tпример.рф\t1\n2001:db8:0::1;xn--e1afmkfd.xn--p1ai;28\n" +
            "2001:db8::1,other.example,65\n192.0.2.1,one.example\ninvalid,secret.example\n" +
            "1,secret.example,A\n192.0.2.1,wrong.example,MX\n192.0.2.1,bad.example,A,extra");
        var log = await DnsQueryLog.ReadAsync(input, default);
        Assert.Equal(4, log.Accepted);
        Assert.Equal(4, log.Skipped);
        Assert.Equal(new DnsObservation("xn--e1afmkfd.xn--p1ai", 2, 0), log.Observe("2001:db8::1", null)[0]);
        Assert.Equal("one.example", Assert.Single(log.Observe("192.0.2.1", null)).Domain);
    }

    [Fact]
    public async Task Oversized_invalid_and_cancelled_input_never_returns_a_partial_log()
    {
        using var large = new MemoryStream(new byte[DnsQueryLog.MaxBytes + 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => DnsQueryLog.ReadAsync(large, default));
        using var invalid = new MemoryStream([0xff, 0xfe]);
        await Assert.ThrowsAsync<DecoderFallbackException>(() => DnsQueryLog.ReadAsync(invalid, default));
        using var input = Input(Activity);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DnsQueryLog.ReadAsync(input, new CancellationToken(true)));
    }

    [Fact]
    public void Selection_merges_with_existing_domains_and_checks_the_combined_limit()
    {
        Assert.Equal("api.example.org\nother.example", DnsQueryLog.AppendDomains("API.EXAMPLE.ORG.",
            ["api.example.org", "other.example"]));
        var names = Enumerable.Range(0, CustomServiceSnapshot.MaxDomains).Select(index => $"d{index}.example");
        Assert.Throws<InvalidDataException>(() => DnsQueryLog.AppendDomains("existing.example", names));
        Assert.Throws<InvalidDataException>(() => DnsQueryLog.AppendDomains("invalid name", ["api.example.org"]));
    }

    private static void Click(MainWindow window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task Import_requires_a_client_and_explicit_selection_without_dns_or_file_writes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(path, resolveDomain: (_, _) => throw new Exception("Unexpected DNS lookup."));
        window.Show();
        try
        {
            Click(window, "ServicesPageButton");
            window.FindControl<Button>("CreateService")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<Expander>("ImportSources")!.IsExpanded = true;
            window.FindControl<Expander>("DnsLogEditor")!.IsExpanded = true;
            var domains = window.FindControl<TextBox>("CustomDomains")!;
            domains.Text = "existing.example";
            using var activity = Input(Activity);
            using var background = Input(Idle);
            await window.ImportDnsLogAsync(false, activity);
            await window.ImportDnsLogAsync(true, background);
            var clients = window.FindControl<ComboBox>("DnsClient")!;
            var rows = window.FindControl<StackPanel>("DnsRows")!;
            var add = window.FindControl<Button>("AddDnsDomains")!;
            Assert.Null(clients.SelectedItem);
            Assert.Empty(rows.Children);
            clients.SelectedItem = "192.0.2.8";
            Assert.Single(rows.Children.OfType<CheckBox>()).IsChecked = true;
            Assert.True(add.IsEnabled);
            clients.SelectedItem = Client;
            Assert.False(add.IsEnabled);
            Assert.Equal(2, rows.Children.Count);
            rows.Children.OfType<CheckBox>().First().IsChecked = true;
            Click(window, "AddDnsDomains");
            Assert.Equal("existing.example\napi.example.org", domains.Text);
            Assert.Empty(rows.Children);
            Assert.Empty(clients.Items);
            Assert.False(window.FindControl<Button>("SaveCustomService")!.IsEnabled);
            Assert.False(Directory.Exists(path + ".profiles"));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Paging_keeps_selection_and_leaving_services_clears_the_log()
    {
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"));
        window.Show();
        try
        {
            Click(window, "ServicesPageButton");
            using var input = Input(string.Join('\n', Enumerable.Range(0, 50).Select(i => $"{Client},site{i:D2}.example")));
            await window.ImportDnsLogAsync(false, input);
            var rows = window.FindControl<StackPanel>("DnsRows")!;
            rows.Children.OfType<CheckBox>().First().IsChecked = true;
            Click(window, "NextDns");
            Assert.Equal(10, rows.Children.Count);
            Click(window, "PreviousDns");
            Assert.True(rows.Children.OfType<CheckBox>().First().IsChecked);
            Click(window, "RouterPageButton");
            Assert.Empty(rows.Children);
            Assert.Empty(window.FindControl<ComboBox>("DnsClient")!.Items);
        }
        finally { window.Close(); }
    }
}
