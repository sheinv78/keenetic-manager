using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class RockBlackCatalogTests
{
    private const string Routes = "route add 192.0.2.0 mask 255.255.255.0 0.0.0.0";
    private const string Prefix = "ip-address-main/Global/";
    private static readonly string Revision = new('c', 40);

    private static RockBlackCatalog Snapshot(string? extra = null, string body = Routes, bool missing = false)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            archive.Comment = Revision;
            void Add(string path, string text)
            {
                var file = archive.CreateEntry(Prefix + path);
                file.LastWriteTime = new DateTimeOffset(2026, 11, 11, 0, 0, 0, TimeSpan.Zero);
                using var writer = new StreamWriter(file.Open());
                writer.Write(text);
            }
            Add("Google/All_Google.bat", Routes);
            Add("Youtube/Youtube.bat", Routes);
            if (!missing) Add("Telegram/telegram.bat", Routes);
            Add("ChatGPT(OpenAI)/other.bat", "REM ignored\n" + Routes);
            Add("ChatGPT(OpenAI)/ChatGPT_domains", "example.com  \nEXAMPLE.com\n# a note\nwww.example.com");
            Add("Youtube/Youtube_domain", "example.com");
            Add("Notepad++/editor.bat", Routes);
            Add("Microsoft/windows.bat", Routes);
            if (extra != null) Add(extra, body);
        }
        buffer.Position = 0;
        return RockBlackCatalog.Read(buffer);
    }

    [Fact]
    public void Archive_uses_folder_names_and_keeps_domain_counts_separate_from_routes()
    {
        var catalog = Snapshot();
        Assert.Equal(Revision, catalog.Revision);
        Assert.Equal(6, catalog.Profiles.Count);
        Assert.Equal(2026, catalog.Date.Year);
        var profile = catalog.Profiles.Single(item => item.DisplayName == "ChatGPT(OpenAI)");
        Assert.Equal(2, profile.Domains.Count);
        Assert.Single(profile.Networks);
        Assert.Contains(catalog.Profiles, item => item.Name == "YouTube" && item.Domains.Count == 1);
        Assert.Equal(6, catalog.Match("192.0.2.42/32").Count);
        Assert.Contains(catalog.Match("192.0.2.0/23"), item => item.Name == "Notepad++" && item.Kind == CoverageKind.PartialCoverage);
        Assert.Empty(catalog.Match("198.51.100.0/24"));
    }

    [Fact]
    public void Broken_or_ambiguous_snapshot_is_rejected_as_a_unit()
    {
        Assert.Throws<InvalidDataException>(() => Snapshot(missing: true));
        Assert.Throws<InvalidDataException>(() => Snapshot("Google/duplicate.bat"));
        Assert.Throws<InvalidDataException>(() => Snapshot("New/network.bat", "echo invalid"));
        Assert.Throws<InvalidDataException>(() => Snapshot("New/network.bat", "route add 0.0.0.0 mask 0.0.0.0 0.0.0.0"));
        Assert.Throws<InvalidDataException>(() => Snapshot("Orphan/name_domain", "test.org"));
        Assert.Throws<InvalidDataException>(() => Snapshot("nested/folder/list.bat"));
    }

    [Fact]
    public void Catalog_and_custom_profiles_with_same_label_have_independent_ownership()
    {
        var address = new Uri("http://192.0.2.1/");
        var draft = new RouteDraft(address, "interface VPN");
        var custom = ServiceProfile.FromNetworks("Microsoft", "192.0.2.0/24");
        Assert.Equal(1, draft.StageService(custom, "VPN").Added);
        foreach (var profile in Snapshot().Profiles.Where(item => item.DisplayName is "Microsoft" or "Notepad++"))
            Assert.Equal(1, draft.StageService(profile, "VPN").Added);
        var saved = new RouteDraft(address, "interface VPN\n" + Assert.Single(draft.Changes).AddCommand);
        Assert.Equal(3, saved.ConfiguredServiceNames.Count());
        Assert.Equal(1, saved.StageServiceRemoval("RB.Microsoft", "VPN").Added);
        Assert.Equal(1, saved.CountServiceRoutes("Microsoft", "VPN", true));
        Assert.Equal(0, saved.CountServiceRoutes("RB.Microsoft", "VPN", true));
        Assert.Contains("RB.Notepad.2B.2B", Assert.Single(saved.Changes).AddCommand);
    }

    [AvaloniaFact]
    public async Task Failed_refresh_retains_catalog_and_shared_groups_preserve_explicit_owners()
    {
        var requests = 0;
        var window = new MainWindow(Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt"),
            downloadCatalog: _ => ++requests == 1 ? Task.FromResult(Snapshot()) :
                Task.FromException<RockBlackCatalog>(new InvalidDataException()));
        window.Show();
        try
        {
            void Click(string name) => window.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
                "ip route 192.0.2.0/24 VPN\nip route 198.51.100.0/24 ISP !KM:Google+Telegram"));
            await window.ReadConfigurationAsync("routes.txt", stream);
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            var combo = window.FindControl<ListBox>("CatalogService")!;
            Assert.Equal(6, combo.ItemCount);
            window.FindControl<TextBox>("CatalogSearch")!.Text = "micro";
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, combo.ItemCount);
            Assert.Equal("RB.Microsoft", combo.SelectedItem);
            Assert.Contains("SHA-256", window.FindControl<TextBlock>("CatalogSummary")!.Text);
            Click("RefreshCatalog");
            Assert.Equal("RB.Microsoft", combo.SelectedItem);
            Assert.Contains(Revision[..12], window.FindControl<TextBlock>("CatalogDetails")!.Text);
            Assert.Contains("GitHub", window.FindControl<TextBlock>("ServiceStatus")!.Text);
            Click("RoutesPageButton");
            Assert.Equal(3, window.FindControl<ComboBox>("RouteGroup")!.SelectedIndex);
            var rows = window.FindControl<ItemsControl>("Routes")!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            while (rows.Items.OfType<RouteGroupHeading>().Count() != 8) await Task.Delay(10, timeout.Token);
            Assert.Equal(6, rows.Items.OfType<StaticRoute>().Count(row => row.Line == 1));
            Assert.Equal(2, rows.Items.OfType<StaticRoute>().Count(row => row.Line == 2));
            window.FindControl<TabControl>("RouteTabs")!.SelectedIndex = 2;
            Click("SuggestComments");
            while (!window.FindControl<Button>("SuggestComments")!.IsEnabled) await Task.Delay(10, timeout.Token);
            Assert.Equal(2, requests);
            Assert.Equal(1, window.FindControl<ItemsControl>("AnalysisRows")!.ItemCount);
        }
        finally { window.Close(); }
    }
}
