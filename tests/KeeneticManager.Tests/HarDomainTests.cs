using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class HarDomainTests
{
    private const string Sample = """
        {"log":{"entries":[
          {"request":{"url":"https://user:password@API.example.org:8443/private?token=secret",
            "headers":[{"name":"Referer","value":"https://headers.example.org/"}],
            "cookies":[{"name":"session","value":"secret"}],"postData":{"text":"body.example.org"}},
            "response":{"redirectURL":"https://redirect.example.org","content":{"text":"https://response.example.org"}}},
          {"request":{"url":"wss://api.example.org/socket"}},
          {"request":{"url":"http://пример.рф/"}},
          {"request":{"url":"data:text/plain,example.org"}},
          {"request":{"url":"https://192.0.2.9/"}},
          {"request":{"url":"http://localhost:123/"}},
          {"request":{"url":"bad url"}},
          {"url":"https://ignored.example.org"},
          null
        ]}}
        """;

    [Fact]
    public async Task Parses_only_request_hosts_and_counts_duplicates()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("\uFEFF" + Sample));
        var result = await HarDomains.ReadAsync(input, default);
        Assert.Equal(6, result.Skipped);
        Assert.Equal([new DnsObservation("api.example.org", 2, 0), new DnsObservation("xn--e1afmkfd.xn--p1ai", 1, 0)],
            result.Domains);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("{\"log\":{\"entries\":{}}}")]
    [InlineData("{\"log\":{\"entries\":[{\"request\":{\"url\":\"https://bad.example/\\ud800\"}}]}}")]
    public async Task Invalid_archive_never_exposes_input_in_the_error(string invalid)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(invalid));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => HarDomains.ReadAsync(input, default));
        Assert.DoesNotContain("bad.example", error.ToString());
    }

    [Fact]
    public async Task Oversized_and_cancelled_input_are_rejected()
    {
        using var input = new MemoryStream(new byte[HarDomains.MaxBytes + 1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => HarDomains.ReadAsync(input, default));
        using var cancelled = new MemoryStream(Encoding.UTF8.GetBytes(Sample));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HarDomains.ReadAsync(cancelled, new CancellationToken(true)));
    }

    [AvaloniaFact]
    public async Task Only_checked_domains_are_transferred_without_dns_or_disk_access()
    {
        var file = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(file, resolveDomain: (_, _) => throw new Exception("Unexpected lookup."));
        void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Show();
        try
        {
            Click("ServicesPageButton");
            window.FindControl<Button>("CreateService")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<Expander>("ImportSources")!.IsExpanded = true;
            var domains = window.FindControl<TextBox>("CustomDomains")!;
            domains.Text = "existing.example";
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(Sample));
            await window.ImportHarAsync(input);
            Assert.False(window.FindControl<ComboBox>("DnsClient")!.IsVisible);
            var rows = window.FindControl<StackPanel>("DnsRows")!;
            Assert.Equal(2, rows.Children.Count);
            Assert.False(window.FindControl<Button>("AddDnsDomains")!.IsEnabled);
            rows.Children.OfType<CheckBox>().First().IsChecked = true;
            Click("AddDnsDomains");
            Assert.Equal("existing.example\napi.example.org", domains.Text);
            Assert.Empty(rows.Children);
            Assert.True(window.FindControl<StackPanel>("DnsSources")!.IsVisible);
            Assert.False(Directory.Exists(file + ".profiles"));
            Assert.False(window.FindControl<Button>("SaveCustomService")!.IsEnabled);
        }
        finally { window.Close(); }
    }
}
