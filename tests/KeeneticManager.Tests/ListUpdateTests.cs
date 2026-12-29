using System.IO.Compression;
using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ListUpdateTests
{
    private static RockBlackCatalog Catalog(char revision, string ip = "192.0.2.1", string? domain = "one.example")
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            archive.Comment = new string(revision, 40);
            foreach (var name in ServiceProfile.LegacyCatalogNames)
            {
                using var writer = new StreamWriter(archive.CreateEntry($"ip-address-main/Global/{name}/routes.bat").Open());
                writer.Write($"route add {ip} mask 255.255.255.255 0.0.0.0");
            }
            if (domain != null)
            {
                using var writer = new StreamWriter(archive.CreateEntry("ip-address-main/Global/Google/list_domains").Open());
                writer.Write(domain);
            }
        }
        return RockBlackCatalog.FromBytes(buffer.ToArray(), default);
    }

    [Fact]
    public void Daily_schedule_is_opt_in_and_retries_failures_without_replaying_missed_runs()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Null(new UpdatePreferences().Due);
        var schedule = new UpdatePreferences(true).Checked(now, false);
        Assert.Equal(now.AddDays(1), schedule.Due);
        var later = now.AddDays(8);
        var first = schedule.Checked(later, true);
        Assert.Equal(now, first.Success);
        Assert.Equal(later.AddMinutes(5), first.Due);
        var second = first.Checked(first.Due!.Value, true);
        Assert.Equal(later.AddMinutes(15), second.Due);
        var success = second.Checked(later.AddHours(2), false);
        Assert.Equal(later.AddHours(26), success.Due);
        Assert.Null((success with { Hours = 0 }).Due);
    }

    [Fact]
    public void Comparison_includes_domain_changes_without_new_routes_and_rejects_missing_lists()
    {
        var old = Catalog('a');
        Assert.Empty(ServiceDifference.CompareCatalogs(old, Catalog('b')));
        var change = Assert.Single(ServiceDifference.CompareCatalogs(old, Catalog('b', domain: "two.example")));
        Assert.Empty(change.Added);
        Assert.Equal(["one.example"], change.RemovedDomains);
        Assert.Equal(["two.example"], change.NewDomains);
        Assert.Throws<InvalidDataException>(() => ServiceDifference.CompareCatalogs(old, Catalog('b', domain: null)));
        Assert.Throws<InvalidDataException>(() => Catalog('b', domain: ""));
    }

    [Fact]
    public void Updated_catalog_preserves_shared_owners_and_pins_the_approved_snapshot()
    {
        var old = Catalog('a');
        var next = Catalog('b', "198.51.100.8");
        var draft = new RouteDraft(new Uri("http://192.168.1.1"),
            "interface VPN\nexit\nip route 192.0.2.1/32 VPN !KM:Google+Other");
        var profile = next.Profiles.Single(p => p.Name == "Google");
        var result = draft.StageServiceUpdate(profile, "VPN", [new("192.0.2.1/32", "VPN", "", 10)]);
        Assert.Equal(2, result.Added);
        Assert.Contains(draft.Changes, change => change.AddCommand == "ip route 192.0.2.1/32 VPN !KM:Other");
        Assert.Equal("ip route 198.51.100.8/32 VPN !KM:Google", draft.Changes.First().AddCommand);
        Assert.NotEqual(old.Profiles.First().Fingerprint, profile.Fingerprint);
        Assert.All(draft.Changes, change => Assert.Equal(profile.Fingerprint, change.Sources!["Google"]));
    }

    private static void Click(MainWindow window, string control) =>
        window.FindControl<Button>(control)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public async Task Catalog_changes_are_reviewed_before_replacing_the_offline_copy()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "address");
        var current = Catalog('a');
        var window = new MainWindow(path, downloadCatalog: _ => Task.FromResult(current));
        window.Show();
        try
        {
            window.FindControl<ComboBox>("Language")!.SelectedIndex = 2;
            Click(window, "UpdatesPageButton");
            Assert.False(window.FindControl<CheckBox>("BackgroundMode")!.IsChecked);
            Assert.False(window.FindControl<ComboBox>("CheckFrequency")!.IsEnabled);
            await window.CheckUpdatesAsync();
            current = Catalog('b', "198.51.100.9");
            await window.CheckUpdatesAsync();
            window.AssertUpdateIndicator("Обновления", lists: 3);
            Assert.Equal(3, window.FindControl<ComboBox>("ChangedServices")!.ItemCount);
            Assert.Contains("+ 198.51.100.9/32", window.FindControl<TextBlock>("DifferenceLines")!.Text);
            Assert.Contains("− 192.0.2.1/32", window.FindControl<TextBlock>("DifferenceLines")!.Text);
            Assert.Equal(new string('a', 40), RockBlackCatalog.LoadCache(path + ".catalog.zip").Revision);
            window.Close();
            var next = new Version(AppRelease.Current.Major, AppRelease.Current.Minor + 1, 0);
            window = new MainWindow(path, downloadCatalog: _ => Task.FromResult(current),
                getLatestRelease: _ => Task.FromResult(next));
            window.Show();
            var release = window.FindControl<Border>("AppReleaseNotice")!;
            window.AssertUpdateIndicator("Обновления", lists: 3, app: true);
            Assert.False(release.IsAttachedToVisualTree() && release.IsEffectivelyVisible);
            Click(window, "UpdatesPageButton");
            window.UpdateLayout();
            Assert.True(release.IsAttachedToVisualTree());
            Assert.True(window.FindControl<ScrollViewer>("UpdatesPage")!.IsEffectivelyVisible);
            Assert.True(release.IsEffectivelyVisible);
            Assert.Equal(3, window.FindControl<ComboBox>("ChangedServices")!.ItemCount);
            current = Catalog('c', domain: null);
            await window.CheckUpdatesAsync();
            Assert.True(window.FindControl<Grid>("CatalogNotice")!.IsEffectivelyVisible);
            Assert.Contains("RockBlack", window.FindControl<TextBlock>("UpdateWarning")!.Text);
            Assert.Equal(3, window.FindControl<ComboBox>("ChangedServices")!.ItemCount);
            window.AssertUpdateIndicator("Обновления", lists: 3, app: true);
            Click(window, "AcceptUpdates");
            window.AssertUpdateIndicator("Обновления", app: true);
            Assert.Equal(new string('b', 40), RockBlackCatalog.LoadCache(path + ".catalog.zip").Revision);
            window.Close();
            window = new MainWindow(path, downloadCatalog: _ => throw new Exception("Unexpected download."));
            window.Show();
            Click(window, "ServicesPageButton");
            Assert.Contains(new string('b', 12), window.FindControl<TextBlock>("CatalogDetails")!.Text);
        }
        finally { window.Close(); directory.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Schedule_and_manual_check_share_one_request_and_closing_cancels_it()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "address");
        var pending = new TaskCompletionSource<RockBlackCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var window = new MainWindow(path, downloadCatalog: token =>
        {
            calls++;
            token.Register(() => pending.TrySetCanceled(token));
            return pending.Task;
        });
        window.Show();
        try
        {
            await window.CheckDueAsync();
            Assert.Equal(0, calls);
            window.FindControl<CheckBox>("BackgroundMode")!.IsChecked = true;
            var first = window.CheckDueAsync();
            await window.CheckUpdatesAsync();
            await window.CheckDueAsync();
            Assert.Equal(1, calls);
            window.FindControl<CheckBox>("BackgroundMode")!.IsChecked = false;
            await first;
            Assert.True(pending.Task.IsCanceled);
            Assert.False(File.Exists(path + ".catalog.zip"));
            window.Close();
            window = new MainWindow(path, downloadCatalog: _ => throw new Exception("Unexpected download."));
            window.Show();
            Assert.False(window.FindControl<CheckBox>("BackgroundMode")!.IsChecked);
        }
        finally { pending.TrySetCanceled(); window.Close(); directory.Delete(true); }
    }

    [AvaloniaFact]
    public void Background_mode_restores_the_same_window_and_disabling_it_allows_exit()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "address");
        var window = new MainWindow(path, downloadCatalog: _ => Task.FromResult(Catalog('a')));
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Show();
        try
        {
            var background = window.FindControl<CheckBox>("BackgroundMode")!;
            background.IsChecked = true;
            window.FindControl<ComboBox>("CheckFrequency")!.SelectedIndex = 0;
            var input = window.FindControl<TextBox>("CustomName")!;
            input.Text = "StillHere";
            window.Close();
            if (OperatingSystem.IsWindows())
            {
                Assert.False(closed);
                Assert.False(window.IsVisible);
                window.RestoreMainWindow("plan");
                Assert.True(window.IsVisible);
                Assert.True(window.FindControl<Grid>("PlanPage")!.IsVisible);
                Assert.Equal("StillHere", input.Text);
                background.IsChecked = false;
                window.Close();
            }
            Assert.True(closed);
        }
        finally
        {
            if (!closed)
            {
                window.FindControl<CheckBox>("BackgroundMode")!.IsChecked = false;
                window.Close();
            }
            directory.Delete(true);
        }
    }

    [AvaloniaFact]
    public async Task Profile_dns_is_opt_in_and_review_reuses_answers_without_saving_or_requerying()
    {
        var root = Directory.CreateTempSubdirectory();
        var path = Path.Combine(root.FullName, "address");
        var file = Path.Combine(Directory.CreateDirectory(path + ".profiles").FullName, "profile-Work.txt");
        var initial = new CustomServiceSnapshot("", [new("site.example", ["192.0.2.9"])])
            { ExcludedAddresses = ["192.0.2.10"] }.Serialize();
        File.WriteAllText(file, initial);
        int queries = 0;
        var window = new MainWindow(path, downloadCatalog: _ => Task.FromResult(Catalog('a')), resolveDomain: (_, _) =>
        {
            queries++;
            return Task.FromResult<IPAddress[]>([IPAddress.Parse("192.0.2.10"), IPAddress.Parse("192.0.2.11")]);
        });
        window.Show();
        try
        {
            Click(window, "UpdatesPageButton");
            await window.CheckUpdatesAsync();
            Assert.Equal(0, queries);
            window.FindControl<CheckBox>("CheckDomains")!.IsChecked = true;
            await window.CheckUpdatesAsync();
            var diff = window.FindControl<TextBlock>("DifferenceLines")!.Text;
            Assert.Contains("192.0.2.11", diff);
            Assert.DoesNotContain("192.0.2.10", diff);
            Click(window, "ReviewProfileUpdate");
            Assert.True(window.FindControl<StackPanel>("RefreshPanel")!.IsVisible);
            Assert.Equal(1, queries);
            Assert.Equal(initial, File.ReadAllText(file));
            Click(window, "SaveServiceRefresh");
            Assert.Contains("192.0.2.11", File.ReadAllText(file));
            Assert.Equal(0, window.FindControl<ComboBox>("ChangedServices")!.ItemCount);
        }
        finally { window.Close(); root.Delete(true); }
    }
}
