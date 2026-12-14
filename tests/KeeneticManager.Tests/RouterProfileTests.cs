using System.Net;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class RouterProfileTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
    private readonly List<string> requests = [];
    private MainWindow window = null!;
    private const string Home = "http://192.0.2.1";
    private const string Office = "https://office.example.org:8443";
    private RouterProfile[] Read() => new RouterProfilesFile(path + ".routers.json").Read();
    private T Control<T>(string name) where T : Control => window.FindControl<T>(name)!;
    private void Click(string name) => Control<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private void Open()
    {
        window = new MainWindow(path, uri => new RouterClient(uri, new Device(requests)));
        window.Show();
    }

    private void Save(string name, string endpoint, bool primary = false, bool remember = false)
    {
        Control<CheckBox>("RemoteMode").IsChecked = endpoint.StartsWith("https://");
        Control<TextBox>("Address").Text = endpoint;
        Control<TextBox>("UserName").Text = "operator";
        Control<TextBox>("RouterName").Text = name;
        Control<CheckBox>("PrimaryRouter").IsChecked = primary;
        Control<CheckBox>("RememberRouter").IsChecked = remember;
        Click("SaveRouter");
    }

    private async Task WaitForSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!Control<Grid>("RoutesPage").IsVisible || !Control<Button>("ConnectButton").IsEnabled)
            await Task.Delay(10, timeout.Token);
    }

    private async Task Connect()
    {
        Control<TextBox>("Password").Text = "example-only";
        Click("ConnectButton");
        await WaitForSnapshot();
    }

    [AvaloniaFact]
    public async Task Named_routers_separate_services_and_keep_one_default_without_implicit_password_storage()
    {
        Open();
        Save("Home", Home, primary: true);
        await Connect();
        Click("ServicesPageButton");
        Control<TextBox>("CustomName").Text = "Work";
        Control<TextBox>("CustomNetworks").Text = "192.0.2.0/24";
        Click("SaveCustomService");
        Assert.Equal("Work", Control<ListBox>("CatalogService").SelectedItem);
        Click("RouterPageButton");
        Click("SwitchRouter");
        Click("ManualRouter");
        Save("Office", Office, primary: true);
        Assert.Equal("Office", Assert.Single(Read(), p => p.Primary).Name);
        await Connect();
        Click("ServicesPageButton");
        Assert.DoesNotContain("Work", Control<ListBox>("CatalogService").Items.Cast<string>());
        Click("RouterPageButton");
        Click("SwitchRouter");
        Control<ComboBox>("RouterProfiles").SelectedIndex = 0;
        Assert.Equal(Home, Control<TextBox>("Address").Text);
        await Connect();
        Click("ServicesPageButton");
        Assert.Contains("Work", Control<ListBox>("CatalogService").Items.Cast<string>());
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".remote"));
        Assert.DoesNotContain("example-only", File.ReadAllText(path + ".routers.json"));
        window.Close();
        requests.Clear();
        Open();
        Assert.Equal(Office, Control<TextBox>("Address").Text);
        Assert.True(Control<CheckBox>("RemoteMode").IsChecked);
        Assert.Empty(requests);
        Assert.Empty(Control<TextBox>("Password").Text!);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Long_profile_keeps_session_identity_and_switch_controls_in_view()
    {
        Open();
        window.Width = 720;
        window.Height = 440;
        var name = new string('W', 64);
        Save(name, Office);
        await Connect();
        Click("RouterPageButton");
        window.UpdateLayout();

        Assert.Equal(name, Control<TextBlock>("SessionTitle").Text);
        Assert.Equal(0, Control<ScrollViewer>("RouterPage").ScrollBarMaximum.Y);
        Assert.Contains(Office, Control<TextBlock>("SessionAddress").Text);
        Assert.Equal("operator", Control<TextBlock>("SessionUser").Text);
        Click("SwitchRouter");
        window.UpdateLayout();

        Assert.True(Control<Grid>("RouterPicker").IsVisible);
        Assert.True(Control<Button>("ManualRouter").IsVisible);
        Assert.False(Control<Button>("FindButton").IsVisible);
        Assert.Equal(0, Control<ScrollViewer>("RouterPage").ScrollBarMaximum.X);
        window.Close();
    }

    [AvaloniaFact]
    public void Renaming_keeps_identity_and_duplicate_names_and_unsaved_edits_do_not_connect()
    {
        Open();
        Save("Home", Home);
        var id = Assert.Single(Read()).Id;
        Save("House", Home);
        Assert.Equal(id, Assert.Single(Read()).Id);
        Assert.Equal("House", Read()[0].Name);
        Control<TextBox>("Address").Text = "http://192.0.2.2";
        Control<TextBox>("Password").Text = "example-only";
        Click("ConnectButton");
        Assert.Empty(requests);
        Click("ManualRouter");
        Save("house", Office);
        Assert.Single(Read());
        Control<ComboBox>("RouterProfiles").SelectedIndex = 0;
        Click("DeleteRouter");
        Assert.Single(Read());
        Click("DeleteRouter");
        Assert.Empty(Read());
        window.Close();
    }

    [AvaloniaFact]
    public async Task Saved_remote_profile_reconnects_only_to_its_own_origin_and_forgets_on_opt_out()
    {
        if (!OperatingSystem.IsWindows()) return;
        Open();
        Save("Office", Office, primary: true, remember: true);
        var item = Assert.Single(Read());
        var marker = path + "." + item.Id.ToString("N") + ".resume";
        var store = new ReconnectStore(marker);
        try
        {
            await Connect();
            Assert.True(store.Exists);
            Assert.DoesNotContain("example-only", File.ReadAllText(marker));
            Assert.DoesNotContain("example-only", File.ReadAllText(path + ".routers.json"));
            window.Close();
            requests.Clear();
            Open();
            await WaitForSnapshot();
            Assert.Equal(new[] { Office + "/auth", Office + "/ci/startup-config.txt" }, requests);
            window.Close();
            var file = new RouterProfilesFile(path + ".routers.json");
            var profile = Assert.Single(file.Read());
            file.Write([profile with { Address = "https://other.example.org" }]);
            requests.Clear();
            Open();
            Assert.Empty(requests);
            Save("Office", Office, primary: true, remember: false);
            Assert.False(store.Exists);
            window.Close();
        }
        finally { await store.ForgetProfileAsync(); }
    }

    [AvaloniaFact]
    public async Task Pending_plan_prevents_switching_and_identifies_the_connected_router()
    {
        Open();
        Save("Home", Home);
        await Connect();
        Click("ServicesPageButton");
        Control<TextBox>("CustomName").Text = "Work";
        Control<TextBox>("CustomNetworks").Text = "192.0.2.0/24";
        Click("SaveCustomService");
        Click("RouteViaTunnel");
        Assert.Single(Control<ListBox>("PlanList").Items);
        Assert.Contains("Home", Control<TextBlock>("PlanTarget").Text);
        Assert.Contains(Home, Control<TextBlock>("PlanTarget").Text);
        Click("RouterPageButton");
        Assert.True(Control<TextBlock>("SessionPlanHint").IsVisible);
        Assert.False(Control<Button>("RefreshRouter").IsEnabled);
        Assert.False(Control<Button>("SwitchRouter").IsEnabled);
        Assert.False(Control<Button>("DisconnectButton").IsEnabled);
        Assert.False(Control<Grid>("RouterPicker").IsEnabled);
        Assert.False(Control<Expander>("RouterEditor").IsEnabled);
        Assert.False(Control<Button>("ConnectButton").IsEnabled);
        window.Close();
    }

    [Fact]
    public async Task Router_profiles_keep_literal_user_text_and_reject_corrupt_utf8_before_replacement()
    {
        var file = new RouterProfilesFile(path);
        var item = new RouterProfile(Guid.NewGuid(), @"Дача \x41", Home, "operator", false, false, true);
        file.Write([item]);
        Assert.Equal(item, Assert.Single(file.Read()));
        byte[] damaged = [.. "\uFEFF["u8, 0xff, .. "]"u8];
        File.WriteAllBytes(path, damaged);
        Assert.Throws<IOException>(() => file.Read());
        await Assert.ThrowsAsync<IOException>(() => LocalTextFile.ReadAsync(path, default));
        Assert.Throws<IOException>(() => file.Write([]));
        Assert.Equal(damaged, File.ReadAllBytes(path));
    }

    [Fact]
    public void Invalid_profile_and_stale_edits_are_not_written_over()
    {
        var file = new RouterProfilesFile(path + ".routers.json");
        file.Write([new(Guid.NewGuid(), "Home", Home, "operator", false, false, true)]);
        var other = new RouterProfilesFile(path + ".routers.json");
        var item = Assert.Single(other.Read());
        other.Write([item with { Remote = true }]);
        Assert.Throws<IOException>(() => file.Write([]));
        Assert.Throws<InvalidDataException>(() => other.Read());
    }

    public void Dispose()
    {
        File.Delete(path);
        File.Delete(path + ".remote");
        if (File.Exists(path + ".routers.json"))
        {
            foreach (var id in System.Text.Json.JsonSerializer.Deserialize<RouterProfile[]>(File.ReadAllText(path + ".routers.json"))!.Select(p => p.Id))
            {
                var dir = Path.Combine(path + ".profiles", id.ToString("N"));
                if (!Directory.Exists(dir)) continue;
                File.Delete(Path.Combine(dir, "profile-Work.txt"));
                Directory.Delete(dir);
            }
            File.Delete(path + ".routers.json");
        }
        if (Directory.Exists(path + ".profiles")) Directory.Delete(path + ".profiles");
    }

    private sealed class Device(List<string> requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            var content = request.RequestUri.AbsolutePath switch
            {
                "/auth" => "",
                "/rci/show/ip/route" => "[]",
                "/ci/startup-config.txt" => "interface VPN\nexit\nip route 203.0.113.0/24 VPN",
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }
    }
}
