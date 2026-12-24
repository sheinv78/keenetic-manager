using System.Net;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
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
    private void TileAction(string name, string action)
    {
        window.UpdateLayout();
        var button = Control<ItemsControl>("RouterProfiles").GetVisualDescendants().OfType<Button>()
            .Single(b => b.Name == action && b.DataContext is RouterTile tile && tile.Profile.Name == name);
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private void Open()
    {
        window = new MainWindow(path, uri => new RouterClient(uri, new Device(requests)));
        window.Show();
    }

    private void Save(string name, string endpoint, bool primary = false, bool remember = false)
    {
        if (!Control<StackPanel>("RouterEditor").IsVisible) Click("AddRouter");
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
        Save("Office", Office, primary: true);
        Assert.Equal("Office", Assert.Single(Read(), p => p.Primary).Name);
        await Connect();
        Click("ServicesPageButton");
        Assert.DoesNotContain("Work", Control<ListBox>("CatalogService").Items.Cast<string>());
        Click("RouterPageButton");
        TileAction("Home", "ChooseRouter");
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
    public async Task Switching_tiles_keeps_one_session_and_deleting_profiles_does_not_disconnect_it()
    {
        var clients = new List<Device>();
        window = new MainWindow(path, uri =>
        {
            Assert.All(clients, previous => Assert.True(previous.Closed));
            var device = new Device(requests);
            clients.Add(device);
            return new RouterClient(uri, device);
        });
        window.Show();
        Save("Офис", Office);
        Save("Дача", "http://192.0.2.2");
        Save("Дом", Home, primary: true);
        await Connect();
        Click("RouterPageButton");
        window.UpdateLayout();
        var tiles = Control<ItemsControl>("RouterProfiles");
        RouterTile Active() => Assert.Single(tiles.Items.Cast<RouterTile>(), t => t.Active);
        Assert.Equal("Дом", Active().Profile.Name);
        Assert.True(Active().Profile.Primary);
        Assert.Equal(0, Grid.GetRow(Control<Grid>("RouterPicker")));
        TileAction("Офис", "EditRouter");
        Assert.Equal("Офис", Control<TextBox>("RouterName").Text);
        Assert.False(Control<Grid>("PasswordInput").IsVisible);
        Click("CancelRouterEdit");
        Assert.Equal("Дом", Control<TextBlock>("SessionTitle").Text);
        TileAction("Офис", "SelectRouterTile");
        Assert.Equal("Дом", Active().Profile.Name);
        Assert.Equal("Офис", Assert.Single(tiles.Items.Cast<RouterTile>(), t => t.Selected).Profile.Name);
        Assert.False(Assert.Single(clients).Closed);
        Assert.Equal(Office, Control<TextBox>("Address").Text);
        await Connect();
        Click("RouterPageButton");
        Assert.Equal(2, clients.Count);
        Assert.True(clients[0].Closed);
        Assert.False(clients[1].Closed);
        Assert.Equal("Офис", Active().Profile.Name);
        TileAction("Дача", "DeleteRouter");
        Assert.Equal(3, Read().Length);
        TileAction("Дача", "ConfirmDeleteRouter");
        Assert.Equal(2, Read().Length);
        Assert.Equal("Офис", Active().Profile.Name);
        Assert.False(clients[1].Closed);
        TileAction("Офис", "DeleteRouter");
        TileAction("Офис", "ConfirmDeleteRouter");
        Assert.Equal("Дом", Assert.Single(Read()).Name);
        Assert.DoesNotContain(tiles.Items.Cast<RouterTile>(), t => t.Active);
        Assert.Equal("Офис", Control<TextBlock>("SessionTitle").Text);
        Assert.True(Control<StackPanel>("RouterSummary").IsVisible);
        Assert.False(clients[1].Closed);
        Assert.Equal([Home + "/auth", Home + "/ci/startup-config.txt", Home + "/rci/show/running-config",
            Office + "/auth", Office + "/ci/startup-config.txt", Office + "/rci/show/running-config"], requests);
        window.Close();
    }

    [AvaloniaFact]
    public void Canceling_add_restores_the_manual_connection_form_without_reusing_a_password()
    {
        Open();
        Control<CheckBox>("RemoteMode").IsChecked = true;
        Control<TextBox>("Address").Text = Office;
        Control<TextBox>("UserName").Text = "operator";
        Control<TextBox>("Password").Text = "example-only";
        Click("AddRouter");
        Assert.Equal(Office, Control<TextBox>("Address").Text);
        Control<TextBox>("Address").Text = "https://other.example.org";
        Click("CancelRouterEdit");
        Assert.True(Control<CheckBox>("RemoteMode").IsChecked);
        Assert.Equal(Office, Control<TextBox>("Address").Text);
        Assert.Equal("operator", Control<TextBox>("UserName").Text);
        Assert.Empty(Control<TextBox>("Password").Text!);
        Assert.Empty(Read());
        Assert.Empty(requests);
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
        Assert.True(Control<StackPanel>("RouterSummary").Bounds.Height <= Control<ScrollViewer>("RouterPage").Bounds.Height);
        Assert.Equal(1, Grid.GetRow(Control<Grid>("RouterPicker")));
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
        TileAction("Home", "EditRouter");
        Save("House", Home);
        Assert.Equal(id, Assert.Single(Read()).Id);
        Assert.Equal("House", Read()[0].Name);
        Control<TextBox>("Address").Text = "http://192.0.2.2";
        Control<TextBox>("Password").Text = "example-only";
        Click("ConnectButton");
        Assert.Empty(requests);
        Click("CancelRouterEdit");
        Save("house", Office);
        Assert.Single(Read());
        Click("CancelRouterEdit");
        TileAction("House", "DeleteRouter");
        Assert.Single(Read());
        TileAction("House", "CancelDeleteRouter");
        Assert.Single(Read());
        TileAction("House", "DeleteRouter");
        TileAction("House", "ConfirmDeleteRouter");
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
            Assert.Equal([Office + "/auth", Office + "/ci/startup-config.txt", Office + "/rci/show/running-config"], requests);
            window.Close();
            var file = new RouterProfilesFile(path + ".routers.json");
            var profile = Assert.Single(file.Read());
            file.Write([profile with { Address = "https://other.example.org" }]);
            requests.Clear();
            Open();
            Assert.Empty(requests);
            TileAction("Office", "EditRouter");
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
        Assert.False(Control<StackPanel>("RouterEditor").IsEnabled);
        Assert.False(Control<Button>("AddRouter").IsEnabled);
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
        public bool Closed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            const string configuration = "interface VPN\nexit\nip route 203.0.113.0/24 VPN";
            Assert.Equal(HttpMethod.Get, request.Method);
            requests.Add(request.RequestUri!.AbsoluteUri);
            HttpContent content = request.RequestUri.AbsolutePath switch
            {
                "/auth" => new StringContent(""),
                "/rci/show/ip/route" => new StringContent("[]"),
                "/ci/startup-config.txt" => new StringContent(configuration),
                "/rci/show/running-config" => JsonContent.Create(new { message = configuration.Split('\n') }),
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
