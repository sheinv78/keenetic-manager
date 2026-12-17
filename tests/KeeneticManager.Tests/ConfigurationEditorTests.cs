using System.Globalization;
using System.Resources;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class ConfigurationEditorTests
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private const string Source = """
        system
            hostname Keenetic
        !
        interface ISP
            description "Ethernet"
            ip global 1000
            up
        !
        interface Wireguard0
            description "Amsterdam"
            ip address 10.0.0.1 255.255.255.0
            wireguard private-key demo-key
            up
        !
        ip route default ISP
        ip route 192.0.2.0/24 ISP !Office
        ip route 198.51.100.0/24 Wireguard0
        """;

    [Fact]
    public void Suggestions_use_real_names_and_scopes()
    {
        var language = new ConfigurationLanguage(Source, key => key);
        Assert.Empty(language.Errors);
        Assert.Equal("Amsterdam (Wireguard0)", Assert.Single(language.Suggest("ip route 192.0.2.0 255.255.255.0 Wir")).Label);
        Assert.Equal(2, language.Suggest("ip route default ").Count());
        Assert.Equal("route", Assert.Single(language.Suggest("ip ro")).Text);
        Assert.Equal("address", Assert.Single(language.Suggest("    ip ad")).Text);
        Assert.Empty(language.Suggest("    ip ad", "system"));
        Assert.Equal("hostname", Assert.Single(language.Suggest("    ", "system")).Text);
        Assert.Empty(language.Suggest("    wireguard private-key "));
        Assert.Contains("EdHelpAddress", language.Help("    ip address 192.0.2.1/24"));
        Assert.Contains(new ConfigFold(9, 13), language.Folds);
        Assert.Contains(new ConfigFold(15, 17), language.Folds);
        Assert.Equal(2, language.Sections.Single(s => s.Name == "EdInterfaces").Children.Count);
    }

    [Fact]
    public void Diagnostics_are_limited_to_recognized_commands()
    {
        var source = "interface\n    ip address 10.0.0.3 255.256.0.0\nip route 1.2.3.4/64 ISP\ncustom command";
        Assert.Equal(new[] { 1, 2, 3 }, new ConfigurationLanguage(source, key => key).Errors.Keys);
        var raw = "  password nt test-pass\r\nwireguard private-key abc\r\n  preshared-key example\r\nup";
        Assert.Equal("  password ••••••••\r\nwireguard private-key ••••••••\r\n  preshared-key ••••••••\r\nup", ConfigurationLanguage.Mask(raw));
    }

    [Fact]
    public void Only_recognized_edits_are_reconstructed_in_a_fresh_plan()
    {
        var changed = Source.Replace("ISP !Office", "Wireguard0 !Office")
            .Replace("198.51.100.0/24 Wireguard0", "203.0.113.0/24 ISP");
        var diff = new ConfigurationChanges(Source, changed);
        Assert.Contains("- ip route 192.0.2.0/24 ISP !Office", diff.Preview());
        Assert.Contains("+ ip route 192.0.2.0/24 Wireguard0 !Office", diff.Preview());
        Assert.DoesNotContain("demo-key", diff.Preview());
        var plan = diff.Plan(Address)!;
        Assert.Equal(3, plan.PlanCount);
        Assert.Contains(plan.Changes, c => c.AddCommand == "ip route 192.0.2.0/24 Wireguard0 !Office");
        Assert.Contains(plan.Changes, c => c.RemoveCommand == "no ip route 198.51.100.0/24 Wireguard0" && c.AddCommand == null);
        Assert.Contains(plan.Changes, c => c.AddCommand == "ip route 203.0.113.0/24 ISP" && c.IsAddition);
    }

    [Theory]
    [InlineData("hostname Keenetic", "hostname Other")]
    [InlineData("default ISP", "default Wireguard0")]
    [InlineData("ISP !Office", "Wireguard0 !Changed")]
    [InlineData("ISP !Office", "Wireguard0; reboot")]
    [InlineData("ISP !Office", "Unknown !Office")]
    [InlineData("    up", "    ip route 10.0.0.0/8 ISP")]
    public void Mixed_unsupported_edits_cannot_be_partially_staged(string old, string replacement)
    {
        var changed = Source.Replace(old, replacement) + "\nip route 203.0.113.0/24 ISP";
        Assert.Null(new ConfigurationChanges(Source, changed).Plan(Address));
    }

    [AvaloniaTheory]
    [InlineData("ru")]
    [InlineData("en")]
    public async Task Editor_keeps_raw_draft_separate_from_mask_and_comparison(string culture)
    {
        var strings = new ResourceManager("KeeneticManager.Desktop.Strings", typeof(MainWindow).Assembly);
        var window = new ConfigurationEditor(Source, Address, key => strings.GetString(key, CultureInfo.GetCultureInfo(culture))!);
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        var code = Find<TextEditor>("Code");
        var preview = Find<TextEditor>("Preview");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        async Task Toggle(string name)
        {
            var toggle = Find<ToggleButton>(name);
            toggle.IsChecked = !toggle.IsChecked;
            while (code.IsReadOnly) await Task.Delay(10, timeout.Token);
            window.UpdateLayout();
        }
        window.Show();
        try
        {
            window.UpdateLayout();
            Assert.True(code.ShowLineNumbers);
            Assert.NotEmpty(Find<TreeView>("Outline").Items);
            await DocumentationTests.CaptureAfterLayoutAsync(window, $"editor-{culture}");
            code.CaretOffset = code.Text.Length;
            code.AppendText("\nip route 203.0.113.0/24 ISP");
            await Toggle("MaskSecrets");
            Assert.False(code.IsVisible);
            Assert.DoesNotContain("demo-key", preview.Text);
            Assert.Contains("demo-key", code.Text);
            using var copy = new MemoryStream();
            copy.SetLength(2048);
            await window.WriteDraftAsync(copy);
            Assert.Equal(code.Text, System.Text.Encoding.UTF8.GetString(copy.ToArray()));
            await Toggle("MaskSecrets");
            await Toggle("Compare");
            Assert.Contains("+ ip route 203.0.113.0/24 ISP", preview.Text);
            Assert.Equal(code.Text, System.Text.Encoding.UTF8.GetString(copy.ToArray()));
            await Toggle("Compare");
            await Toggle("Dark");
            await DocumentationTests.CaptureAfterLayoutAsync(window, $"editor-dark-{culture}");
            Assert.True(code.IsVisible);
            Assert.True(code.CanUndo);
            window.KeyPress(Key.H, RawInputModifiers.Control, PhysicalKey.H, "h");
            Assert.True(code.SearchPanel.IsReplaceMode);
            Assert.True(code.SearchPanel.IsOpened);
            window.Close();
            Assert.True(Find<Border>("ConfirmBar").IsVisible);
        }
        finally
        {
            Find<Button>("Discard").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    }

    [AvaloniaFact]
    public async Task Completion_stages_a_route_in_the_main_window_without_writing_to_the_device()
    {
        var directory = Directory.CreateTempSubdirectory();
        var owner = new MainWindow(Path.Combine(directory.FullName, "router.txt"),
            uri => new RouterClient(uri, new ServiceTests.SnapshotHandler(Source)));
        void Click(string name) => owner.FindControl<Button>(name)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        owner.Show();
        try
        {
            owner.FindControl<TextBox>("Address")!.Text = Address.ToString();
            owner.FindControl<TextBox>("Password")!.Text = "example";
            Click("ConnectButton");
            while (!owner.FindControl<Grid>("RoutesPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            Click("ConfigurationPageButton");
            Assert.DoesNotContain("demo-key", owner.FindControl<TextEditor>("ConfigurationText")!.Text);
            Click("EditConfiguration");
            var window = Assert.IsType<ConfigurationEditor>(Assert.Single(owner.OwnedWindows));
            var code = window.FindControl<TextEditor>("Code")!;
            window.UpdateLayout();
            window.Activate();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            code.TextArea.Focus();
            Assert.True(code.IsKeyboardFocusWithin);
            code.AppendText("\nip route 203.0.113.0/24 ");
            code.CaretOffset = code.Text.Length;
            window.KeyTextInput("W");
            Assert.EndsWith(" W", code.Text);
            window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Assert.EndsWith("203.0.113.0/24 Wireguard0", code.Text);
            Assert.True(window.FindControl<Button>("StageRoutes")!.IsVisible);
            window.FindControl<Button>("StageRoutes")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while (!owner.FindControl<Grid>("PlanPage")!.IsVisible) await Task.Delay(10, timeout.Token);
            var row = Assert.Single(owner.FindControl<ListBox>("PlanList")!.Items.OfType<PlanRow>());
            Assert.Contains("ip route 203.0.113.0/24 Wireguard0", row.Commands);
            Click("ConfigurationPageButton");
            Assert.DoesNotContain("203.0.113.0/24", owner.FindControl<TextEditor>("ConfigurationText")!.Text);
        }
        finally
        {
            owner.Close();
            directory.Delete(true);
        }
    }
}
