using System.Net;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class RouterFirmwareCatalogTests
{
    private static readonly Uri Address = new("https://router.example.test");
    private const string Configuration = "interface ISP\n    up\n!";
    private const string Current = "5.02.B.4.0-0";
    private const string Available = "5.02.C.3.0-0";
    private const string Catalog = "POST /rci/components/list";
    private const string Commit = "POST /rci/components/commit";

    [AvaloniaTheory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Desktop_shows_catalog_coverage_before_confirmation_and_blocks_a_deselection(string language)
    {
        var folder = Directory.CreateTempSubdirectory();
        var settings = Path.Combine(folder.FullName, "address.txt");
        File.WriteAllText(settings + ".language", language);
        var device = new Device();
        var window = new MainWindow(settings, uri => new RouterClient(uri, device),
            getLatestRelease: _ => Task.FromResult(AppRelease.Current));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        window.Show();
        try
        {
            Find<ComboBox>("ThemePicker").SelectedIndex = 2;
            Find<CheckBox>("RemoteMode").IsChecked = true;
            Find<TextBox>("Address").Text = Address.Authority;
            Find<TextBox>("Password").Text = "example-only";
            Find<Button>("ConnectButton").Press();
            while (!Find<Grid>("RoutesPage").IsVisible) await Task.Delay(10, limit.Token);
            Find<Button>("UpdatesPageButton").Press();
            var check = Find<Button>("CheckFirmware");
            check.Press();
            while (!check.IsEnabled) await Task.Delay(10, limit.Token);
            var status = Find<SelectableTextBlock>("FirmwareStatus");
            Assert.Contains("43", status.Text);
            Assert.Contains(language == "ru" ? "Вне каталога — 2" : "outside the catalog — 2", status.Text);
            Assert.DoesNotContain("outside-a", status.Text);
            var install = Find<Button>("InstallFirmware");
            Assert.True(install.IsVisible && install.IsEnabled);
            var title = language == "ru" ? "Обновления" : "Updates";
            window.AssertUpdateIndicator(title, firmware: Available);
            Assert.Equal(language == "ru" ? "Доступно обновление" : "Update available", Find<TextBlock>("FirmwareBadgeLabel").Text);
            await DocumentationTests.CaptureAfterLayoutAsync(window, "firmware-offer-" + language);
            install.Press();
            Assert.True(Find<StackPanel>("FirmwareConfirmation").IsVisible);
            Assert.Contains(language == "ru" ? "сохранятся" : "retained", Find<TextBlock>("FirmwareWarning").Text);
            Find<Button>("CancelFirmware").Press();
            device.Packages["pkg1"]["queued"] = false;
            check.Press();
            while (!check.IsEnabled) await Task.Delay(10, limit.Token);
            Assert.False(install.IsVisible);
            window.AssertUpdateIndicator(title);
            Assert.Contains(language == "ru" ? "добавление или удаление" : "addition or removal", status.Text);
            Assert.DoesNotContain(Commit, device.Calls);
            Assert.False(Directory.Exists(settings + ".backups"));
        }
        finally { window.Close(); folder.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unchanged_catalog_selection_allows_one_approved_install_after_rechecking(bool reorder)
    {
        var device = new Device();
        using var client = new RouterClient(Address, device);
        var offer = await client.CheckFirmwareAsync(default);
        Assert.Equal(Current, offer.Current);
        Assert.Equal(Available, offer.Available);
        Assert.Equal("preview", offer.Channel);
        Assert.Equal(43, offer.SelectedCount);
        Assert.Equal(2, offer.OutsideCatalogCount);
        Assert.True(offer.CanInstall);
        Assert.Equal(["GET /rci/show/version", "GET /rci/show/components/status", Catalog], device.Calls);

        if (reorder)
        {
            device.Reported.Reverse();
            device.Packages = device.Packages.Reverse().ToDictionary();
        }
        var draft = new RouteDraft(Address, Configuration);
        await client.InstallFirmwareAsync(offer, draft, default, () => device.Calls.Add("approved"));
        Assert.Equal(["GET /ci/startup-config.txt", "GET /rci/show/running-config", "GET /rci/show/last-change",
            "GET /rci/show/version", "GET /rci/show/components/status", Catalog, "approved", Commit], device.Calls.Skip(3));
        await Assert.ThrowsAsync<RouterException>(() => client.InstallFirmwareAsync(offer, draft, default, () => Assert.Fail()));
        Assert.Single(device.Calls, call => call == Commit);
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("selected")]
    public async Task Same_counts_with_different_component_names_require_new_approval(string change)
    {
        var device = new Device();
        using var client = new RouterClient(Address, device);
        var offer = await client.CheckFirmwareAsync(default);
        Assert.True(offer.CanInstall);
        if (change == "outside") device.Reported[^1] = "outside-replacement";
        else
        {
            // Состав полностью согласован между тремя источниками, но изменился с момента подтверждения.
            device.Reported[1] = "pkg43";
            (device.Packages["pkg1"], device.Packages["pkg43"]) = (device.Packages["pkg43"], device.Packages["pkg1"]);
        }

        var error = await Assert.ThrowsAsync<RouterException>(() =>
            client.InstallFirmwareAsync(offer, new(Address, Configuration), default, () => Assert.Fail()));
        Assert.Equal(RouterError.StateMismatch, error.Kind);
        Assert.Equal([Catalog, Catalog], device.Calls.Where(call => call == Catalog));
        Assert.DoesNotContain(Commit, device.Calls);
        var fresh = await client.CheckFirmwareAsync(default);
        Assert.True(fresh.CanInstall);
        Assert.Equal(offer.SelectedCount, fresh.SelectedCount);
        Assert.Equal(offer.OutsideCatalogCount, fresh.OutsideCatalogCount);
        Assert.NotEqual(offer, fresh);
    }

    [Theory]
    [InlineData("no-installed")]
    [InlineData("missing-installed")]
    [InlineData("missing-queued")]
    [InlineData("missing-optional-queued")]
    [InlineData("invalid-queued")]
    [InlineData("deselected")]
    [InlineData("added")]
    [InlineData("reported-unselected")]
    [InlineData("unreported-installed")]
    [InlineData("duplicate-report")]
    [InlineData("empty-name")]
    [InlineData("missing-base")]
    public async Task Outside_catalog_names_do_not_hide_an_incomplete_or_changed_selection(string issue)
    {
        var device = new Device();
        switch (issue)
        {
            case "no-installed":
                foreach (var package in device.Packages.Values) package.Remove("installed");
                break;
            case "missing-installed": device.Packages["pkg1"].Remove("installed"); break;
            case "missing-queued": device.Packages["pkg1"].Remove("queued"); break;
            case "missing-optional-queued": device.Packages["pkg43"].Remove("queued"); break;
            case "invalid-queued": device.Packages["pkg1"]["queued"] = "true"; break;
            case "deselected": device.Packages["pkg1"]["queued"] = false; break;
            case "added": device.Packages["pkg43"]["queued"] = true; break;
            case "reported-unselected": device.Reported[^1] = "pkg43"; break;
            case "unreported-installed": device.Reported[1] = "outside-another"; break;
            case "duplicate-report": device.Reported.Add("outside-a"); break;
            case "empty-name": device.Reported.Add(""); break;
            case "missing-base": device.Packages.Remove("base"); break;
            default: throw new ArgumentOutOfRangeException(nameof(issue));
        }
        using var client = new RouterClient(Address, device);
        var offer = await client.CheckFirmwareAsync(default);
        Assert.True(offer.UpdateAvailable);
        Assert.False(offer.CanInstall);
        await Assert.ThrowsAsync<RouterException>(() =>
            client.InstallFirmwareAsync(offer, new(Address, Configuration), default, () => Assert.Fail()));
        Assert.DoesNotContain(Commit, device.Calls);
    }

    private sealed class Device : HttpMessageHandler
    {
        internal readonly List<string> Calls = [];
        internal readonly List<string> Reported = [];
        internal Dictionary<string, Dictionary<string, object>> Packages = [];

        internal Device()
        {
            for (int i = 0; i < 108; i++)
            {
                var name = i == 0 ? "base" : $"pkg{i}";
                Packages[name] = new() { ["queued"] = i < 43 };
                if (i >= 43) continue;
                Packages[name]["installed"] = Current;
                Reported.Add(name);
            }
            Reported.AddRange(["outside-a", "outside-b"]);
        }

        private static HttpResponseMessage Reply(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var call = request.Method + " " + request.RequestUri!.PathAndQuery;
            Calls.Add(call);
            return Task.FromResult(call switch
            {
                "GET /auth" => new HttpResponseMessage(HttpStatusCode.OK),
                "GET /rci/show/version" => Reply(new { release = Current, sandbox = "preview", ndw = new { components = string.Join(',', Reported) } }),
                "GET /rci/show/components/status" => Reply(new { update = new { state = "idle" } }),
                Catalog => Reply(new
                {
                    sandbox = "preview", local = new { sandbox = "preview" },
                    firmware = new { version = Available }, component = Packages
                }),
                "GET /ci/startup-config.txt" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Configuration) },
                "GET /rci/show/running-config" => Reply(new { message = Configuration.Split('\n') }),
                "GET /rci/show/last-change" => Reply(new Dictionary<string, object> { ["fail-safe"] = new Dictionary<string, object>
                {
                    ["action"] = "reboot", ["time-left"] = 0, ["unsaved"] = false, ["rollback"] = false, ["blocked"] = false
                } }),
                Commit => Reply(new { status = new[] { new { status = "message", ident = "Components::Manager", code = "24249020" } } }),
                _ => throw new InvalidOperationException(call)
            });
        }
    }
}
