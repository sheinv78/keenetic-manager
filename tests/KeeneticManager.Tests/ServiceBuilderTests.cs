using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ServiceBuilderTests
{
    private static readonly IPAddress Shared = IPAddress.Parse("192.0.2.8");
    private static readonly IPAddress Extra = IPAddress.Parse("198.51.100.23");

    [Fact]
    public async Task Snapshot_preserves_domain_sources_and_removes_duplicate_or_covered_addresses()
    {
        var requests = new ConcurrentBag<string>();
        var snapshot = await CustomServiceSnapshot.ResolveAsync(
            "example.org.\nEXAMPLE.org\nпример.рф", "192.0.2.0/24", (name, _) =>
            {
                requests.Add(name);
                return Task.FromResult(new[] { Shared, Shared, Extra, IPAddress.IPv6Loopback, IPAddress.Loopback });
            }, default);
        Assert.Equal(["example.org", "xn--e1afmkfd.xn--p1ai"], requests.Order(StringComparer.Ordinal));
        var profile = ServiceProfile.FromSavedProfile("Work", snapshot.Serialize());
        Assert.Equal(["192.0.2.0/24", "198.51.100.23/32"], profile.Networks.Select(network => network.ToString()));
        Assert.Equal(2, profile.Domains.Count);
        Assert.All(profile.Snapshot!.Answers, answer => Assert.Equal(["192.0.2.8", "198.51.100.23"], answer.Addresses));
        var draft = new RouteDraft(new Uri("https://router.example.org"), "interface VPN\nexit");
        Assert.Equal(2, draft.StageService(profile, "VPN").Added);
        Assert.All(draft.Changes, change => Assert.EndsWith("VPN !KM:Work", change.AddCommand));
    }

    [Theory]
    [InlineData("https://example.org")]
    [InlineData("*.example.org")]
    [InlineData("example.org:443")]
    [InlineData("192.0.2.1")]
    [InlineData("user@example.org")]
    [InlineData("localhost")]
    [InlineData("invalid..example")]
    [InlineData("example.org/query")]
    public async Task Invalid_domain_rejects_entire_input_before_queries(string input)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => CustomServiceSnapshot.ResolveAsync(
            "valid.example\n" + input, "", (_, _) => throw new Exception("Unexpected query."), default));
    }

    [Fact]
    public async Task Missing_or_unusable_results_cannot_be_saved_as_a_partial_profile()
    {
        var snapshot = await CustomServiceSnapshot.ResolveAsync("a.example\nb.example\nc.example", "192.0.2.0/24",
            (name, _) => name switch
            {
                "a.example" => Task.FromResult(new[] { Shared }),
                "b.example" => throw new SocketException(),
                _ => Task.FromResult(new[] { IPAddress.Any, IPAddress.IPv6Loopback, IPAddress.Parse("169.254.1.1"),
                    IPAddress.Parse("224.0.0.1"), IPAddress.Broadcast })
            }, default);
        Assert.Equal(2, snapshot.Answers.Count(item => item.Addresses.Length == 0));
        Assert.Throws<InvalidDataException>(() => ServiceProfile.FromSavedProfile("Work", snapshot.Serialize()));
        Assert.Throws<InvalidDataException>(() => ServiceProfile.FromSavedProfile("Work", "{"));
    }

    [Fact]
    public async Task Too_many_domains_rejects_input_before_any_lookup()
    {
        var domains = string.Join('\n', Enumerable.Range(0, 101).Select(index => $"site{index}.example"));
        await Assert.ThrowsAsync<InvalidDataException>(() => CustomServiceSnapshot.ResolveAsync(
            domains, "", (_, _) => throw new Exception("Unexpected query."), default));
    }

    [AvaloniaFact]
    public async Task Refresh_preserves_exclusions_and_refuses_incomplete_or_stale_snapshots()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var directory = Directory.CreateDirectory(path + ".profiles");
        var file = Path.Combine(directory.FullName, "profile-Work.txt");
        var original = new CustomServiceSnapshot("", [new("a.example", ["192.0.2.1"]), new("b.example", ["192.0.2.1"])])
            { ExcludedAddresses = [Extra.ToString()] }.Serialize();
        File.WriteAllText(file, original);
        var fail = true;
        var window = new MainWindow(path, resolveDomain: (name, _) =>
            Task.FromResult<IPAddress[]>(fail && name == "b.example" ? [] : [Shared, Extra]));
        window.Show();
        try
        {
            Click(window, "ServicesPageButton");
            window.FindControl<ListBox>("CatalogService")!.SelectedItem = "Work";
            Click(window, "LoadService");
            await WaitFor(() => window.FindControl<Button>("RefreshServiceDns")!.IsVisible);
            var panel = window.FindControl<StackPanel>("RefreshPanel")!;
            var save = window.FindControl<Button>("SaveServiceRefresh")!;
            Click(window, "RefreshServiceDns");
            await WaitFor(() => panel.IsVisible);
            Assert.False(save.IsEnabled);
            Click(window, "DiscardServiceRefresh");
            Assert.False(panel.IsVisible);
            Assert.Equal(original, File.ReadAllText(file));
            fail = false;
            Click(window, "RefreshServiceDns");
            await WaitFor(() => panel.IsVisible);
            var diff = window.FindControl<TextBlock>("RefreshDiff")!;
            Assert.Contains("− 192.0.2.1/32", diff.Text);
            Assert.Contains("+ 192.0.2.8/32", diff.Text);
            Assert.DoesNotContain(Extra.ToString(), diff.Text);
            var rows = window.FindControl<StackPanel>("ServiceRefreshRows")!;
            var excluded = Assert.Single(rows.Children.OfType<CheckBox>(), box => box.IsChecked == false);
            excluded.IsChecked = true;
            Assert.Contains(Extra.ToString(), diff.Text);
            Assert.True(save.IsEnabled);
            File.WriteAllText(file, "203.0.113.8");
            Click(window, "SaveServiceRefresh");
            Assert.Equal("203.0.113.8", File.ReadAllText(file));
            Assert.True(panel.IsVisible);
        }
        finally
        {
            window.Close();
            File.Delete(file);
            directory.Delete();
        }
    }

    [AvaloniaFact]
    public async Task Cancelled_refresh_ignores_a_late_dns_answer()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var directory = Directory.CreateDirectory(path + ".profiles");
        var file = Path.Combine(directory.FullName, "profile-Work.txt");
        var original = new CustomServiceSnapshot("", [new("site.example", ["192.0.2.1"])]).Serialize();
        File.WriteAllText(file, original);
        var pending = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new MainWindow(path, resolveDomain: (_, _) => pending.Task);
        window.Show();
        try
        {
            Click(window, "ServicesPageButton");
            window.FindControl<ListBox>("CatalogService")!.SelectedItem = "Work";
            Click(window, "LoadService");
            var refresh = window.FindControl<Button>("RefreshServiceDns")!;
            await WaitFor(() => refresh.IsVisible);
            Click(window, "RefreshServiceDns");
            Click(window, "CancelServiceRefresh");
            pending.SetResult([Extra]);
            await WaitFor(() => refresh.IsEnabled);
            Assert.False(window.FindControl<StackPanel>("RefreshPanel")!.IsVisible);
            Assert.Equal(original, File.ReadAllText(file));
        }
        finally
        {
            pending.TrySetCanceled();
            window.Close();
            File.Delete(file);
            directory.Delete();
        }
    }

    private static void Click(MainWindow window, string name) =>
        window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task WaitFor(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(10, limit.Token);
    }

    [AvaloniaFact]
    public async Task Preview_requires_current_inputs_and_loads_the_selection_offline()
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var file = Path.Combine(path + ".profiles", "profile-Work.txt");
        int reads = 0;
        var window = new MainWindow(path, resolveDomain: (_, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(new[] { Shared, Extra });
        });
        window.Show();
        try
        {
            Click(window, "ServicesPageButton");
            var tiles = window.FindControl<ListBox>("CatalogService")!;
            Assert.Equal(3, tiles.ItemCount);
            Click(window, "CreateService");
            Assert.False(window.FindControl<StackPanel>("ServiceBrowser")!.IsVisible);
            Assert.True(window.FindControl<StackPanel>("CustomServiceEditor")!.IsVisible);
            Assert.False(window.FindControl<Expander>("ManualNetworks")!.IsExpanded);
            Assert.False(window.FindControl<Expander>("ImportSources")!.IsExpanded);
            window.FindControl<TextBox>("CustomName")!.Text = "Work";
            window.FindControl<TextBox>("CustomDomains")!.Text = "example.org";
            var save = window.FindControl<Button>("SaveCustomService")!;
            Assert.False(save.IsEnabled);
            Assert.Equal(0, reads);
            Click(window, "PreviewService");
            await WaitFor(() => save.IsEnabled);
            var rows = window.FindControl<StackPanel>("PreviewRows")!;
            var boxes = rows.Children.OfType<CheckBox>().ToArray();
            Assert.Equal(2, boxes.Length);
            foreach (var box in boxes) box.IsChecked = false;
            Assert.False(save.IsEnabled);
            boxes[0].IsChecked = true;
            Assert.True(save.IsEnabled);
            window.FindControl<TextBox>("CustomNetworks")!.Text = "192.0.2.0/24";
            Assert.False(save.IsEnabled);
            Assert.Empty(rows.Children);
            Click(window, "PreviewService");
            await WaitFor(() => save.IsEnabled);
            Assert.Single(rows.Children.OfType<CheckBox>(), box => !box.IsEnabled);
            rows.Children.OfType<CheckBox>().Single(box => box.IsEnabled).IsChecked = false;
            Click(window, "SaveCustomService");
            Assert.True(File.Exists(file));
            Assert.True(window.FindControl<StackPanel>("ServiceBrowser")!.IsVisible);
            Assert.Equal("Work", tiles.SelectedItem);
            var saved = ServiceProfile.FromSavedProfile("Work", File.ReadAllText(file));
            Assert.Equal("192.0.2.0/24", Assert.Single(saved.Networks).ToString());
            Assert.Equal("192.0.2.8", Assert.Single(Assert.Single(saved.Snapshot!.Answers).Addresses));
            window.Close();
            window = new MainWindow(path, resolveDomain: (_, _) => throw new Exception("Unexpected query."));
            window.Show();
            Click(window, "ServicesPageButton");
            window.FindControl<ListBox>("CatalogService")!.SelectedItem = "Work";
            Click(window, "LoadService");
            await WaitFor(() => window.FindControl<TextBlock>("SavedDomains")!.IsVisible);
            Assert.Contains("example.org", window.FindControl<TextBlock>("SavedDomains")!.Text);
            Click(window, "CopyServiceInputs");
            Assert.Equal("example.org", window.FindControl<TextBox>("CustomDomains")!.Text);
            Assert.Equal("192.0.2.0/24", window.FindControl<TextBox>("CustomNetworks")!.Text);
            Assert.False(window.FindControl<Button>("SaveCustomService")!.IsEnabled);
            Assert.Equal(2, reads);
        }
        finally
        {
            window.Close();
            File.Delete(file);
            if (Directory.Exists(path + ".profiles")) Directory.Delete(path + ".profiles");
        }
    }

    [AvaloniaFact]
    public async Task Cancelling_a_lookup_keeps_the_editor_and_discards_late_responses()
    {
        var pending = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            resolveDomain: (_, _) => { started.TrySetResult(); return pending.Task; });
        window.Show();
        try
        {
            Click(window, "ServicesPageButton");
            window.FindControl<TextBox>("CustomName")!.Text = "Work";
            window.FindControl<TextBox>("CustomDomains")!.Text = "old.example";
            Click(window, "PreviewService");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Click(window, "CancelPreview");
            pending.SetResult([Shared]);
            await WaitFor(() => window.FindControl<Button>("PreviewService")!.IsEnabled);
            Assert.False(window.FindControl<Button>("SaveCustomService")!.IsEnabled);
            Assert.Empty(window.FindControl<StackPanel>("PreviewRows")!.Children);
            Assert.Equal("old.example", window.FindControl<TextBox>("CustomDomains")!.Text);
        }
        finally { pending.TrySetCanceled(); window.Close(); }
    }
}
