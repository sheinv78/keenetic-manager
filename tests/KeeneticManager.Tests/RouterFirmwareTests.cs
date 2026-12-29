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

public sealed class RouterFirmwareTests
{
    private static readonly Uri Address = new("https://router.example.test");
    private const string Configuration = "interface ISP\n    up\n!";
    private const string Current = "5.02.C.9.0-0";
    private const string Available = "5.02.C.10.0-0";
    private const string Commit = "POST /rci/components/commit";

    [AvaloniaFact]
    public async Task Firmware_app_and_service_list_updates_are_counted_and_cleared_independently()
    {
        var folder = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(settings + ".language", "ru");
        var device = new Device();
        var release = new Version(AppRelease.Current.Major, AppRelease.Current.Minor, AppRelease.Current.Build + 1);
        var catalog = TestCatalog.Create("route add 192.0.2.1 mask 255.255.255.255 0.0.0.0");
        var window = new MainWindow(settings, uri => new RouterClient(uri, device),
            downloadCatalog: _ => Task.FromResult(catalog), getLatestRelease: _ => Task.FromResult(release),
            checkFirmwareOnConnect: true) { Width = 1100, Height = 880 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<ComboBox>("ThemePicker").SelectedIndex = 2;
            await window.CheckUpdatesAsync();
            catalog = new(new string('b', 40), DateTimeOffset.UtcNow,
                TestCatalog.Create("route add 198.51.100.9 mask 255.255.255.255 0.0.0.0").Profiles.ToArray());
            await window.CheckUpdatesAsync();
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Address.Authority;
            Find<TextBox>("Password").Text = "example-only";
            Find<Button>("ConnectButton").Press();
            while (!Find<Button>("InstallFirmware").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("UpdatesPageButton").Press();
            window.UpdateLayout();
            window.AssertUpdateIndicator("Обновления", lists: 3, app: true, firmware: Available);
            Assert.Contains(release.ToString(), Find<TextBlock>("AppUpdateHint").Text);
            Assert.Contains("3", Find<TextBlock>("ListUpdateHint").Text);
            foreach (var name in new[] { "FirmwareUpdateHint", "AppUpdateHint", "ListUpdateHint", "FirmwareBadge", "AppUpdateBadge", "ListUpdateBadge" })
                Assert.True(Find<Control>(name).IsEffectivelyVisible, name);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "all-updates-ru");
            window.Width = window.MinWidth;
            Find<ComboBox>("ThemePicker").SelectedIndex = 1;
            window.UpdateLayout();
            await DocumentationTests.CaptureAfterLayoutAsync(window, "all-updates-narrow-ru");
            var page = Find<ScrollViewer>("UpdatesPage");
            Assert.True(page.Extent.Width <= page.Viewport.Width + 1);
            Assert.DoesNotContain(Find<TextBlock>("ListUpdateHint").TextLayout.TextLines, line => line.HasOverflowed);
            Assert.DoesNotContain(Find<TextBlock>("AppUpdateHint").TextLayout.TextLines, line => line.HasOverflowed);

            Find<Button>("AcceptUpdates").Press();
            window.AssertUpdateIndicator("Обновления", app: true, firmware: Available);
            Assert.False(Find<TextBlock>("ListUpdateHint").IsVisible);
            Assert.False(Find<Border>("ListUpdateBadge").IsVisible);
            Assert.True(Find<Border>("AppUpdateBadge").IsVisible);

            release = AppRelease.Current;
            await window.CheckAppReleaseAsync();
            window.AssertUpdateIndicator("Обновления", firmware: Available);
            Assert.False(Find<TextBlock>("AppUpdateHint").IsVisible);
            Assert.False(Find<Border>("AppUpdateBadge").IsVisible);

            device.Issue = "latest";
            var check = Find<Button>("CheckFirmware");
            check.Press();
            while (!check.IsEnabled) await Task.Delay(10, limit.Token);
            Assert.Contains("актуальная версия", Find<SelectableTextBlock>("FirmwareStatus").Text);
            window.AssertUpdateIndicator("Обновления");
            Assert.DoesNotContain(Commit, device.Calls);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Login_checks_firmware_in_the_background_and_discards_results_after_disconnect(bool disconnect)
    {
        var folder = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(settings + ".language", "ru");
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new Device { BeforeCatalog = token =>
        {
            entered.TrySetResult(token);
            return release.Task;
        }};
        var window = new MainWindow(settings, uri => new RouterClient(uri, device), checkFirmwareOnConnect: true);
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Assert.Empty(device.Calls);
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Address.Authority;
            Find<TextBox>("Password").Text = "example-only";
            Find<Button>("ConnectButton").Press();
            var catalogToken = await entered.Task.WaitAsync(limit.Token);
            Assert.True(Find<Grid>("RoutesPage").IsVisible);
            var updates = Find<Button>("UpdatesPageButton");
            Assert.True(updates.IsEnabled);
            updates.Press();
            var check = Find<Button>("CheckFirmware");
            Assert.False(check.IsEnabled);
            Assert.Contains("Проверяем", Find<SelectableTextBlock>("FirmwareStatus").Text);
            window.AssertUpdateIndicator("Обновления");
            Assert.False(Find<Button>("InstallFirmware").IsVisible);
            Find<Button>("RouterPageButton").Press();
            var exit = Find<Button>("DisconnectButton");
            Assert.True(exit.IsEnabled);
            if (disconnect)
            {
                exit.Press();
                Assert.True(catalogToken.IsCancellationRequested);
                release.SetResult();
                updates.Press();
                Assert.False(Find<SelectableTextBlock>("FirmwareStatus").IsVisible);
                Assert.False(Find<Button>("InstallFirmware").IsVisible);
                window.AssertUpdateIndicator("Обновления");
            }
            else
            {
                release.SetResult();
                while (!check.IsEnabled) await Task.Delay(10, limit.Token);
                window.AssertUpdateIndicator("Обновления", firmware: Available);
                await DocumentationTests.CaptureAfterLayoutAsync(window, "firmware-sidebar-ru");
                updates.Press();
                Assert.Contains(Available, Find<SelectableTextBlock>("FirmwareStatus").Text);
                Assert.True(Find<Button>("InstallFirmware").IsEnabled);
                Assert.False(Find<StackPanel>("FirmwareConfirmation").IsVisible);
            }
            Assert.Single(device.Calls, c => c == "POST /rci/components/list");
            if (!disconnect)
            {
                device.Issue = "latest";
                Find<Button>("RouterPageButton").Press();
                Find<Button>("RefreshRouter").Press();
                var status = Find<SelectableTextBlock>("FirmwareStatus");
                while (status.Text?.Contains("актуальная версия") != true) await Task.Delay(10, limit.Token);
                Assert.Equal(2, device.Calls.Count(c => c == "POST /rci/components/list"));
                window.AssertUpdateIndicator("Обновления");
                Assert.False(Find<Button>("InstallFirmware").IsVisible);
            }
            Assert.DoesNotContain(Commit, device.Calls);
            Assert.False(Directory.Exists(settings + ".backups"));
        }
        finally { release.TrySetResult(); window.Close(); folder.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Check_errors_stay_with_the_router_and_a_retry_does_not_install_anything()
    {
        var folder = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(settings + ".language", "ru");
        var device = new Device { Issue = "list-denied" };
        var window = new MainWindow(settings, uri => new RouterClient(uri, device),
            getLatestRelease: _ => Task.FromResult(AppRelease.Current), checkFirmwareOnConnect: true);
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            var updates = Find<Button>("UpdatesPageButton");
            updates.Press();
            window.UpdateLayout();
            Assert.False(Find<Button>("CheckFirmware").IsVisible);
            Find<Button>("FirmwareConnect").Press();
            Assert.True(Find<ScrollViewer>("RouterPage").IsVisible);
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Address.Authority;
            Find<TextBox>("Password").Text = "example-only";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            updates.Press();
            var check = Find<Button>("CheckFirmware");
            while (!check.IsEnabled) await Task.Delay(10, limit.Token);
            var status = Find<SelectableTextBlock>("FirmwareStatus");
            Assert.Contains("Каталог обновлений", status.Text);
            Assert.Contains("HTTP 403", status.Text);
            window.AssertUpdateIndicator("Обновления");
            Assert.Single(device.Calls, c => c == "POST /rci/components/list");
            Assert.DoesNotContain("private", status.Text);
            Assert.False(Find<SelectableTextBlock>("MaintenanceNotice").IsVisible);
            Assert.False(Find<Button>("InstallFirmware").IsVisible);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "updates-error-ru");
            Find<Button>("RouterPageButton").Press();
            Assert.False(status.IsEffectivelyVisible);
            Assert.False(Find<SelectableTextBlock>("MaintenanceNotice").IsVisible);
            updates.Press();
            device.Issue = "";
            check.Press();
            while (!check.IsEnabled) await Task.Delay(10, limit.Token);
            Assert.DoesNotContain("HTTP", status.Text);
            Assert.Contains(Available, status.Text);
            Assert.True(Find<Button>("InstallFirmware").IsVisible);
            window.AssertUpdateIndicator("Обновления", firmware: Available);
            Assert.Equal(2, device.Calls.Count(c => c == "POST /rci/components/list"));
            window.Width = window.MinWidth;
            window.UpdateLayout();
            await DocumentationTests.CaptureAfterLayoutAsync(window, "updates-narrow-ru");
            Assert.True(Find<ScrollViewer>("UpdatesPage").Extent.Width <= Find<ScrollViewer>("UpdatesPage").Viewport.Width + 1);
            Assert.DoesNotContain(Commit, device.Calls);
            Assert.False(Directory.Exists(settings + ".backups"));
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Theory]
    [InlineData("bad-release", nameof(PlanRead.FirmwareVersion))]
    [InlineData("bad-state", nameof(PlanRead.ComponentStatus))]
    [InlineData("bad-catalog", nameof(PlanRead.ComponentList))]
    [InlineData("list-error", nameof(PlanRead.ComponentList))]
    [InlineData("list-warning", nameof(PlanRead.ComponentList))]
    [InlineData("list-empty", nameof(PlanRead.ComponentList))]
    public async Task Check_reports_the_failing_stage_and_never_uses_an_old_offer(string issue, string stage)
    {
        var device = new Device();
        using var client = new RouterClient(Address, device);
        var offer = await client.CheckFirmwareAsync(default);
        device.Issue = issue;
        var error = await Assert.ThrowsAsync<RouterException>(() => client.CheckFirmwareAsync(default));
        Assert.Equal(stage, error.ReadStep.ToString());
        Assert.DoesNotContain("private", error.ToString());
        await Assert.ThrowsAsync<RouterException>(() => client.InstallFirmwareAsync(offer, new(Address, Configuration),
            default, () => Assert.Fail()));
        Assert.DoesNotContain("GET /rci/components/list", device.Calls);
        Assert.DoesNotContain(Commit, device.Calls);
    }

    [Fact]
    public async Task Informational_status_during_catalog_load_is_followed_by_get_only()
    {
        var device = new Device { Issue = "list-message", Continued = true };
        using var client = new RouterClient(Address, device);
        var offer = await client.CheckFirmwareAsync(default);
        Assert.True(offer.CanInstall);
        Assert.Equal(["GET /rci/show/version", "GET /rci/show/components/status", "POST /rci/components/list",
            "GET /rci/components/list"], device.Calls);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Desktop_backs_up_only_after_confirmation_and_verifies_the_installed_version_on_reconnect(bool lostReply)
    {
        var folder = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(settings + ".language", "en");
        var journal = ApplyJournal.FileFor(settings, Address);
        var backupFolder = settings + ".backups";
        var first = new Device
        {
            Issue = lostReply ? "lost" : "",
            BeforeCommit = () => Assert.Equal(Configuration, File.ReadAllText(Assert.Single(Directory.GetFiles(backupFolder))))
        };
        var restarted = new Device { Installed = Available };
        string Label(string key) => MainWindow.Strings.GetString(key, System.Globalization.CultureInfo.GetCultureInfo("en"))!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        MainWindow Open(Device device) => new(settings, uri => new RouterClient(uri, device), checkFirmwareOnConnect: true);
        var window = Open(first);
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        async Task Connect()
        {
            window.Show();
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Address.Authority;
            Find<TextBox>("Password").Text = "example-only";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
        }
        try
        {
            await Connect();
            Find<Button>("RouterPageButton").Press();
            var check = Find<Button>("CheckFirmware");
            Assert.False(check.IsAttachedToVisualTree() && check.IsEffectivelyVisible);
            Find<Button>("UpdatesPageButton").Press();
            window.UpdateLayout();
            Assert.True(check.IsAttachedToVisualTree());
            Assert.Contains(Address.Host, Find<TextBlock>("FirmwareRouter").Text);
            Assert.True(Find<Button>("CheckFirmware").IsEffectivelyVisible);
            while (!Find<Button>("InstallFirmware").IsVisible) await Task.Delay(10, limit.Token);
            Assert.Contains(Current, Find<TextBlock>("FirmwareStatus").Text);
            Find<Button>("InstallFirmware").Press();
            Assert.Contains(Address.Host, Find<TextBlock>("FirmwareWarning").Text);
            Assert.Contains(Available, Find<TextBlock>("FirmwareWarning").Text);
            Find<Button>("RouterPageButton").Press();
            Find<Button>("UpdatesPageButton").Press();
            Assert.False(Find<StackPanel>("FirmwareConfirmation").IsVisible);
            Find<Button>("InstallFirmware").Press();
            Find<Button>("CancelFirmware").Press();
            Assert.False(Find<StackPanel>("FirmwareConfirmation").IsVisible);
            Assert.DoesNotContain(Commit, first.Calls);
            Assert.False(Directory.Exists(backupFolder));
            Assert.False(ApplyJournal.HasPending(journal));

            Find<Button>("InstallFirmware").Press();
            Find<Button>("ConfirmFirmware").Press();
            while (!Find<Button>("ConnectButton").IsEffectivelyVisible) await Task.Delay(10, limit.Token);
            Assert.Single(first.Calls, call => call == Commit);
            Assert.True(ApplyJournal.HasPending(journal));
            var backup = Assert.Single(Directory.GetFiles(backupFolder));
            Assert.Equal(Configuration, File.ReadAllText(backup));
            var notice = Find<SelectableTextBlock>("MaintenanceNotice").Text;
            Assert.Contains(backup, notice);
            Assert.Contains(Label(lostReply ? "FirmwareUnconfirmed" : "FirmwareSubmitted"), notice);
            var pending = Find<TextBlock>("JournalPendingNotice");
            while (!pending.IsVisible) await Task.Delay(10, limit.Token);
            Assert.Equal(Label("JournalFirmwareCheck"), pending.Text);
            Assert.DoesNotContain("warning", pending.Classes);
            Assert.True(Find<SelectableTextBlock>("MaintenanceNotice").IsVisible);
            Find<ComboBox>("Language").SelectedIndex = 2;
            Assert.Contains("без повторной установки", pending.Text);
            Assert.DoesNotContain("незавершённая операция", pending.Text);
            if (!lostReply) await DocumentationTests.CaptureAfterLayoutAsync(window, "firmware-reconnect-ru");
            Find<TextBox>("Address").Text = "another.example.test";
            while (pending.IsVisible) await Task.Delay(10, limit.Token);
            Assert.False(Find<SelectableTextBlock>("MaintenanceNotice").IsVisible);
            Find<TextBox>("Address").Text = Address.Authority;
            while (!pending.IsVisible) await Task.Delay(10, limit.Token);
            Assert.True(Find<SelectableTextBlock>("MaintenanceNotice").IsVisible);
            Assert.Contains("KeeneticOS", pending.Text);
            Assert.Single(first.Calls, call => call == Commit);
            Find<ComboBox>("Language").SelectedIndex = 1;
            window.Close();

            window = Open(restarted);
            await Connect();
            Assert.Contains("GET /rci/show/version", restarted.Calls);
            Assert.DoesNotContain(restarted.Calls, call => call.StartsWith("POST ", StringComparison.Ordinal));
            Assert.False(ApplyJournal.HasPending(journal));
            Assert.False(Find<TextBlock>("JournalPendingNotice").IsVisible);
            Assert.Equal(Label("JournalFirmwareInstalled"), Find<TextBlock>("JournalNotice").Text);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [AvaloniaTheory]
    [InlineData("GET /auth", 502)]
    [InlineData("GET /ci/startup-config.txt", 404)]
    [InlineData("GET /ci/startup-config.txt", 504)]
    [InlineData("GET /ci/startup-config.txt", 200)]
    public async Task Failed_reconnect_reports_the_read_and_keeps_firmware_pending_until_manual_retry(string request, int status)
    {
        var folder = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(settings + ".language", "ru");
        var path = ApplyJournal.FileFor(settings, Address);
        using (var journal = new ApplyJournal(path))
            journal.BeginMaintenance(Configuration, null, new(Current, Available, "preview", false, "base,wireguard"));
        var failed = new Device { LoginFailure = (request, status) };
        var restarted = new Device { Installed = Available };
        int connections = 0;
        var window = new MainWindow(settings, uri => new RouterClient(uri, ++connections == 1 ? failed : restarted),
            checkFirmwareOnConnect: true);
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Address.Authority;
            var pending = Find<TextBlock>("JournalPendingNotice");
            while (!pending.IsVisible) await Task.Delay(10, limit.Token);
            Assert.Contains("KeeneticOS", pending.Text);
            Assert.Equal(0, connections);

            var connect = Find<Button>("ConnectButton");
            Find<TextBox>("Password").Text = "example-only";
            connect.Press();
            while (!connect.IsEnabled || !pending.IsVisible) await Task.Delay(10, limit.Token);
            var error = Find<TextBlock>("RouterStatus");
            Assert.True(error.IsEffectivelyVisible);
            Assert.DoesNotContain(request, error.Text);
            var details = Find<Expander>("ConnectionDetails");
            Assert.True(details.IsVisible);
            Assert.False(details.IsExpanded);
            var diagnostic = Find<SelectableTextBlock>("ConnectionDetailsText").Text;
            Assert.Equal($"{request} · HTTP {status}", diagnostic);
            if (status == 200) Assert.Contains("HTML", error.Text);
            Assert.DoesNotContain("private-response", error.Text + pending.Text + diagnostic);
            details.IsExpanded = true;
            Assert.Contains("KeeneticOS", pending.Text);
            Assert.Equal(ApplyJournal.PendingKind.FirmwareUpdate, ApplyJournal.ReadPendingKind(path));
            Assert.Equal(1, connections);
            Assert.Equal(request == "GET /auth" ? new[] { request } : ["GET /auth", request], failed.Calls);
            Assert.Empty(restarted.Calls);

            Find<TextBox>("Password").Text = "example-only";
            connect.Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Assert.False(details.IsVisible);
            Assert.False(details.IsExpanded);
            Assert.Equal(2, connections);
            Assert.Single(restarted.Calls, call => call == "GET /rci/show/version");
            Assert.Single(restarted.Calls, call => call == "GET /rci/show/running-config");
            Assert.Equal(2, restarted.Calls.Count(call => call == "GET /ci/startup-config.txt"));
            Assert.DoesNotContain(restarted.Calls, call => call.StartsWith("POST ", StringComparison.Ordinal));
            Assert.False(ApplyJournal.HasPending(path));
            Assert.False(pending.IsVisible);
            Assert.False(error.IsVisible);
            Assert.Contains("KeeneticOS", Find<TextBlock>("JournalNotice").Text);
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Fact]
    public async Task A_newly_active_update_blocks_journal_dismissal_even_with_previous_approval()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "firmware.db");
        try
        {
            var device = new Device();
            using var client = new RouterClient(Address, device);
            using var journal = new ApplyJournal(path);
            journal.BeginMaintenance(Configuration, null, new(Current, Available, "preview", false, "base,wireguard"));
            var review = await journal.InspectAsync(client, Configuration, default);
            Assert.NotNull(review!.Id);
            device.Issue = "busy";
            var pending = await journal.InspectAsync(client, Configuration, default, review);
            Assert.Equal("JournalFirmwareBusy", pending!.Message);
            Assert.True(pending.Blocks);
            Assert.Null(pending.Id);
            Assert.Throws<RouterException>(journal.EnsureNoPending);
            device.Installed = Available;
            device.Issue = "";
            Assert.Equal("JournalFirmwareInstalled", (await journal.InspectAsync(client, Configuration, default))!.Message);
            journal.EnsureNoPending();
            Assert.DoesNotContain(device.Calls, call => call.StartsWith("POST ", StringComparison.Ordinal));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task Only_the_approved_update_is_submitted_once_and_the_reboot_check_only_reads_the_version()
    {
        var device = new Device { Continued = true };
        using var client = new RouterClient(Address, device);
        var offer = await client.CheckFirmwareAsync(default);
        Assert.True(offer.CanInstall);
        Assert.True(offer.UpdateAvailable);
        Assert.False(offer.Busy);
        Assert.Equal("preview", offer.Channel);
        Assert.Equal(Current, offer.Current);
        Assert.Equal(Available, offer.Available);
        Assert.Equal(["GET /rci/show/version", "GET /rci/show/components/status", "POST /rci/components/list",
            "GET /rci/components/list"], device.Calls);
        var draft = new RouteDraft(Address, Configuration);
        await client.InstallFirmwareAsync(offer, draft, default, () => device.Calls.Add("approved"));
        Assert.Equal(["GET /ci/startup-config.txt", "GET /rci/show/running-config", "GET /rci/show/last-change",
            "GET /rci/show/version", "GET /rci/show/components/status", "POST /rci/components/list", "approved", Commit],
            device.Calls.Skip(4));
        await Assert.ThrowsAsync<RouterException>(() => client.InstallFirmwareAsync(offer, draft, default, () => Assert.Fail()));
        Assert.Single(device.Calls, call => call == Commit);
        var count = device.Calls.Count;
        device.Installed = Available;
        Assert.Equal(Available, await client.ReadFirmwareVersionAsync(default));
        Assert.Equal("GET /rci/show/version", Assert.Single(device.Calls.Skip(count)));
    }

    [Theory]
    [InlineData("latest")]
    [InlineData("downgrade")]
    [InlineData("busy")]
    [InlineData("channel")]
    [InlineData("remove")]
    [InlineData("add")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("other-installed")]
    public async Task No_commit_when_the_update_or_installed_components_cannot_be_confirmed(string issue)
    {
        var device = new Device { Issue = issue };
        using var client = new RouterClient(Address, device);
        var offer = await client.CheckFirmwareAsync(default);
        Assert.False(offer.CanInstall);
        Assert.Equal(issue == "busy", offer.Busy);
        Assert.Equal(issue is not ("busy" or "latest"), offer.UpdateAvailable);
        await Assert.ThrowsAsync<RouterException>(() =>
            client.InstallFirmwareAsync(offer, new(Address, Configuration), default, () => Assert.Fail()));
        Assert.DoesNotContain(Commit, device.Calls);
    }

    [Theory]
    [InlineData("local-channel-only")]
    [InlineData("version-channel-only")]
    public async Task Current_version_and_component_list_can_come_from_separate_status_resources(string issue)
    {
        var device = new Device { Issue = issue };
        using var client = new RouterClient(Address, device);
        var offer = await client.CheckFirmwareAsync(default);
        Assert.True(offer.CanInstall);
        Assert.Equal("base,wireguard", offer.Components);
        Assert.DoesNotContain(Commit, device.Calls);
    }

    [Theory]
    [InlineData("other-release")]
    [InlineData("different-channel")]
    [InlineData("different-set")]
    [InlineData("busy")]
    [InlineData("timer")]
    [InlineData("saved")]
    [InlineData("running")]
    [InlineData("old-offer")]
    [InlineData("different-client")]
    [InlineData("wrong-address")]
    public async Task Changing_the_offer_router_or_configuration_invalidates_consent(string issue)
    {
        var device = new Device();
        using var client = new RouterClient(Address, device);
        using var other = new RouterClient(Address, new Device());
        var offer = await (issue == "different-client" ? other : client).CheckFirmwareAsync(default);
        if (issue is "old-offer" or "different-client") await client.CheckFirmwareAsync(default);
        device.Issue = issue;
        var draft = new RouteDraft(issue == "wrong-address" ? new Uri("https://elsewhere.test") : Address, Configuration);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            client.InstallFirmwareAsync(offer, draft, default, () => Assert.Fail()));
        Assert.Equal(issue == "timer" ? RouterError.FailSafePending : RouterError.StateMismatch, error.Kind);
        Assert.DoesNotContain(Commit, device.Calls);
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("unauthorized")]
    [InlineData("continued")]
    [InlineData("empty")]
    [InlineData("duplicate-status")]
    [InlineData("warning")]
    [InlineData("rejected")]
    public async Task Unconfirmed_update_never_retries_the_commit(string issue)
    {
        var device = new Device { Issue = issue };
        using var client = new RouterClient(Address, device);
        var draft = new RouteDraft(Address, Configuration);
        var offer = await client.CheckFirmwareAsync(default);
        int sent = 0;
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            client.InstallFirmwareAsync(offer, draft, default, () => sent++));
        Assert.Equal(issue switch
        {
            "lost" => RouterError.Unreachable,
            "unauthorized" => RouterError.AuthenticationFailed,
            "duplicate-status" => RouterError.InvalidResponse,
            _ => RouterError.CommandFailed
        }, error.Kind);
        Assert.DoesNotContain("private", error.Message);
        await Assert.ThrowsAsync<RouterException>(() => client.InstallFirmwareAsync(offer, draft, default, () => sent++));
        Assert.Equal(1, sent);
        Assert.Single(device.Calls, call => call == Commit);
    }

    private sealed class Device : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        public string Installed = Current;
        public string Issue = "";
        public bool Continued;
        public (string Request, int Status)? LoginFailure { get; init; }
        public Func<CancellationToken, Task>? BeforeCatalog { get; init; }
        public Action? BeforeCommit { get; init; }
        private static HttpResponseMessage Reply(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(Address.Host, request.RequestUri!.Host);
            var call = request.Method + " " + request.RequestUri.PathAndQuery;
            Calls.Add(call);
            if (LoginFailure is { } failure && call == failure.Request)
                return new((HttpStatusCode)failure.Status)
                {
                    Content = new StringContent("<html>private-response</html>", System.Text.Encoding.UTF8, "text/html")
                };
            switch (call)
            {
                case "GET /auth": return new(HttpStatusCode.OK);
                case "GET /rci/show/version":
                    if (Issue == "bad-release") return Reply(new { release = "private data" });
                    if (Issue == "local-channel-only") return Reply(new { release = Installed });
                    if (Issue == "version-channel-only") return Reply(new { release = Installed, sandbox = "preview" });
                    return Reply(new { release = Installed, ndw = new { components = Issue == "different-set" ? "base" : "base,wireguard" } });
                case "GET /rci/show/components/status":
                    if (Issue == "bad-state") return Reply(new { update = new { state = 0 } });
                    return Reply(new { update = new { state = Issue == "busy" ? "running" : "idle" } });
                case "POST /rci/components/list":
                    if (BeforeCatalog != null) await BeforeCatalog(token);
                    Assert.Equal(2, request.Content!.Headers.ContentLength);
                    Assert.Equal("{}", await request.Content!.ReadAsStringAsync(token));
                    if (Issue == "list-denied") return new(HttpStatusCode.Forbidden) { Content = new StringContent("private") };
                    if (Issue == "bad-catalog") return Reply(new { component = "private" });
                    if (Issue == "list-empty") return Reply(new { continued = true, status = Array.Empty<object>() });
                    if (Issue is "list-message" or "list-error" or "list-warning")
                        return Reply(new { continued = true, status = new[] { new { status = Issue[5..], message = "private" } } });
                    if (Continued) return Reply(new { continued = true });
                    return Catalog();
                case "GET /rci/components/list":
                    Assert.True(Continued);
                    Continued = false;
                    return Catalog();
                case "GET /ci/startup-config.txt":
                    return new(HttpStatusCode.OK) { Content = new StringContent(Issue == "saved" ? "interface LAN" : Configuration) };
                case "GET /rci/show/running-config":
                    return Reply(new { message = (Issue == "running" ? "interface LAN" : Configuration).Split('\n') });
                case "GET /rci/show/last-change":
                    return Reply(new Dictionary<string, object> { ["fail-safe"] = new Dictionary<string, object>
                    {
                        ["action"] = "reboot", ["time-left"] = Issue == "timer" ? 60 : 0,
                        ["unsaved"] = Issue == "timer", ["rollback"] = false, ["blocked"] = false
                    } });
                case Commit:
                    BeforeCommit?.Invoke();
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)))
                    {
                        var mode = Assert.Single(body.RootElement.EnumerateObject());
                        Assert.Equal("reason", mode.Name);
                        Assert.Equal("manual", mode.Value.GetString());
                    }
                    var started = new { status = "message", ident = "Components::Manager", code = "24249020" };
                    return Issue switch
                    {
                        "lost" => throw new HttpRequestException(),
                        "unauthorized" => new(HttpStatusCode.Unauthorized),
                        "empty" => Reply(new { status = Array.Empty<object>() }),
                        "continued" => Reply(new { continued = true, status = new[] { new { status = "message" } } }),
                        "duplicate-status" => new(HttpStatusCode.OK) { Content = new StringContent(
                            """{"status":[{"status":"error","status":"message"}]}""") },
                        "warning" or "rejected" => Reply(new { status = new object[] { started,
                            new { status = Issue == "warning" ? "warning" : "error", message = "private" } } }),
                        _ => Reply(new { continued = true, status = new[] { started } })
                    };
                default: throw new InvalidOperationException(call);
            }
        }

        private HttpResponseMessage Catalog()
        {
            if (Issue is "other-installed" or "local-channel-only" or "version-channel-only")
            {
                var packages = new
                {
                    @base = new { installed = Current, queued = true },
                    wireguard = new { installed = Current, queued = true },
                    optional = Issue == "other-installed" ? (object)new { installed = "1", queued = false } : new { version = "1" }
                };
                var data = new Dictionary<string, object>
                {
                    ["sandbox"] = "preview", ["firmware"] = new { version = Available }, ["component"] = packages
                };
                if (Issue != "version-channel-only") data["local"] = new { sandbox = "preview" };
                return Reply(data);
            }
            var channel = Issue == "different-channel" ? "stable" : "preview";
            var version = Issue switch
            {
                "latest" => Current,
                "downgrade" => "5.02.C.8.0-0",
                "other-release" => "5.02.C.11.0-0",
                _ => Available
            };
            return Reply(new
            {
                sandbox = channel,
                local = new { version = Current, sandbox = Issue == "channel" ? "stable" : channel },
                firmware = new { version },
                component = Issue == "" ? (object)new
                {
                    @base = new { queued = true, installed = Current },
                    wireguard = new { queued = true, installed = Current },
                    optional = new { version = "1" }
                } : new object[]
                {
                    new { name = "base", queued = true },
                    new { name = "wireguard", queued = Issue is not ("remove" or "different-set") },
                    Issue == "unknown" ? new { name = "unknown", installed = "1" } :
                        (object)new { name = Issue == "duplicate" ? "base" : "optional", queued = Issue == "add" }
                }
            });
        }
    }
}
