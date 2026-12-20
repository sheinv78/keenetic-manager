using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class DocumentationTests
{
    private static readonly string? Output = Environment.GetEnvironmentVariable("KEENETIC_SCREENSHOTS");
    internal static bool CaptureEnabled => !string.IsNullOrWhiteSpace(Output);

    internal static void CaptureWindow(Window window, string name)
    {
        if (!CaptureEnabled) return;
        Directory.CreateDirectory(Output!);
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Missing frame.");
        frame.Save(Path.Combine(Output!, $"{name}.png"));
    }

    internal static async Task CaptureAfterLayoutAsync(Window window, string name)
    {
        if (!CaptureEnabled) return;
        // Даём окну отрисовать новую страницу и завершить анимацию раскрытия или прокрутки.
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        await Task.Delay(300);
        CaptureWindow(window, name);
    }

    [AvaloniaTheory]
    [InlineData("ru", false)]
    [InlineData("en", false)]
    [InlineData("ru", true)]
    public async Task Configured_routes_service_paths_and_preview_agree(string language, bool dark)
    {
        // Во всех трёх разделах один набор демонстрационных адресов. Обработчик допускает только чтение.
        string[] names = ["Apple", "Cloudflare", "Discord", "Dropbox", "GitHub", "Google",
            "Instagram", "LinkedIn", "Microsoft", "Netflix", "OpenAI", "Reddit",
            "Signal", "Spotify", "Steam", "Telegram", "Wikipedia", "YouTube"];
        var configuration = """
            interface ISP
                description Ethernet
                ip global 1000
            interface Wireguard0
                description Amsterdam
                ip global 900
                no ip name-servers
                up
            ip route default ISP
            """;
        var profiles = new List<ServiceProfile>();
        for (int i = 0; i < names.Length; i++)
        {
            var name = ServiceProfile.CatalogId(names[i]);
            var address = i < 16 ? $"192.0.2.{i * 16}" : $"198.51.100.{(i - 15) * 16}";
            var list = $"route add {address} mask 255.255.255.248 0.0.0.0";
            if (name == "Google")
                list += "\nroute add 198.51.100.0 mask 255.255.255.248 0.0.0.0" +
                        "\nroute add 203.0.113.0 mask 255.255.255.248 0.0.0.0";
            profiles.Add(ServiceProfile.Parse(name, list));
            if (names[i] is "Discord" or "GitHub" or "Google" or "Netflix" or "Telegram" or "YouTube")
                configuration += $"\nip route {address}/29 Wireguard0 !KM:{name}";
            if (names[i] is "Cloudflare" or "Microsoft")
                configuration += $"\nip route {address}/29 ISP !KM:{name}";
        }
        var catalog = new RockBlackCatalog("0123456789abcdef0123456789abcdef01234567",
            new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero), profiles.ToArray());
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var window = new MainWindow(path, address => new RouterClient(address, new ServiceTests.SnapshotHandler(configuration)),
            downloadCatalog: _ => Task.FromResult(catalog)) { Width = 1320, Height = 890 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        async Task WaitFor(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, timeout.Token);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        Task CaptureAsync(string page) => CaptureAfterLayoutAsync(window, dark ? $"{page}-dark-{language}" : $"{page}-{language}");
        window.Show();
        try
        {
            Find<ComboBox>("ThemePicker").SelectedIndex = dark ? 2 : 1;
            Find<TextBox>("Address").Text = "http://192.0.2.1";
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            await WaitFor(() => Find<Grid>("RoutesPage").IsVisible && Find<ItemsControl>("RouteGroupList").ItemCount > 0);
            var google = Assert.Single(Find<ItemsControl>("RouteGroupList").Items.Cast<RouteGroupRow>(),
                row => row.Title == "Google");
            Assert.Equal("192.0.2.80/29", Assert.Single(google.Group.Routes).Network);
            Assert.Contains("Amsterdam (Wireguard0)", google.Current);
            Assert.Equal(1, google.Count);
            Assert.Equal("192.0.2.80/29", google.Preview);
            await CaptureAsync("routes");
            Click("VpnPageButton");
            await WaitFor(() => window.TunnelCard("Wireguard0").Toggle.IsVisible);
            await CaptureAsync("vpn");
            Click("RoutesPageButton");
            window.Height = 740;
            Click("ServicesPageButton");
            Click("RefreshCatalog");
            Find<ListBox>("CatalogService").SelectedItem = "Google";
            await WaitFor(() => Find<ComboBox>("CoverageFilter").IsEnabled &&
                Find<ListBox>("DirectNetworks").ItemCount == 2 && Find<Button>("RouteViaTunnel").IsEnabled);
            var tunnel = Find<ListBox>("TunnelNetworks");
            var direct = Find<ListBox>("DirectNetworks");
            Assert.Contains(language == "ru" ? "Сохранённых сетей — 1" : "Saved networks — 1", Find<TextBlock>("ServiceSetting").Text);
            Assert.Equal(language == "ru" ? "Все сети сервиса из каталога (3)" : "All networks in this catalog profile (3)",
                Find<TextBlock>("ServiceScope").Text);
            Assert.True(tunnel.IsEffectivelyVisible && direct.IsEffectivelyVisible);
            Assert.Equal("192.0.2.80/29", Assert.Single(tunnel.Items.Cast<ServiceNetworkRow>()).Network);
            Assert.Equal(["198.51.100.0/29", "203.0.113.0/29"], direct.Items.Cast<ServiceNetworkRow>().Select(r => r.Network));
            await CaptureAsync("services");
            Click("RouteViaTunnel");
            var plan = Find<ListBox>("PlanList");
            await WaitFor(() => plan.ItemCount == 1 && Find<Grid>("PlanPage").IsVisible);
            var row = Assert.Single(plan.Items.Cast<PlanRow>());
            Assert.DoesNotContain("192.0.2.80/29", row.Commands);
            Assert.Contains("ip route 198.51.100.0/29 Wireguard0 !KM:Google", row.Commands);
            Assert.Contains("ip route 203.0.113.0/29 Wireguard0 !KM:Google", row.Commands);
            window.Height = 640;
            await WaitFor(() => window.Bounds.Height == 640 && plan.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.IsEffectivelyVisible && text.Text == row.Commands && text.Bounds.Height > 0));
            Assert.Empty(plan.GetVisualDescendants().OfType<Expander>());
            await CaptureAsync("plan");
        }
        finally
        {
            window.Close();
            directory.Delete(true);
        }
    }
}
