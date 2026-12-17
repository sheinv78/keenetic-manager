using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class VpnTunnelCard : UserControl
{
    private static readonly IBrush OnBrush = Brush.Parse("#08743F");
    private static readonly IBrush OffBrush = Brush.Parse("#B42318");
    private static readonly IBrush UnknownBrush = Brush.Parse("#52666B");

    internal static IBrush StateBrush(bool? enabled) =>
        enabled switch { true => OnBrush, false => OffBrush, null => UnknownBrush };

    internal static string StateLabel(bool? enabled) =>
        enabled switch { true => "VpnEnabled", false => "VpnDisabled", null => "VpnUnknownState" };

    internal WireGuardTunnel Tunnel => (WireGuardTunnel)DataContext!;
    internal int RouteCount { get; init; }

    public VpnTunnelCard()
    {
        InitializeComponent();
        NewName.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty && NameEditor.IsVisible) ValidateName();
        };
    }

    private void ValidateName()
    {
        var title = NewName.Text?.Trim() ?? "";
        var valid = TunnelRename.Valid(title);
        NameError.IsVisible = title.Length > 0 && !valid;
        StageName.IsEnabled = NameEditor.IsVisible && Rename.IsEnabled && valid && title != Tunnel.DisplayName;
    }

    internal void Render(Func<string, string> text, CultureInfo culture, bool editable, bool multiple)
    {
        var tunnel = Tunnel;
        TunnelTitle.Text = string.IsNullOrWhiteSpace(tunnel.DisplayName) ? tunnel.Name : tunnel.DisplayName;
        InterfaceId.Text = tunnel.Name;
        InterfaceId.IsVisible = TunnelTitle.Text != tunnel.Name;
        State.Text = text(StateLabel(tunnel.Enabled));
        State.Foreground = Dot.Fill = StateBrush(tunnel.Enabled);
        Badge.Background ??= Brush.Parse(tunnel.Enabled switch { true => "#E4F5EF", false => "#FCECEB", null => "#EDF2F3" });
        Internet.Text = text(tunnel.InternetAccess ? "VpnInternetOn" : "VpnInternetOff");
        Dns.IsVisible = tunnel.IgnoresDns;
        Dns.Text = text("VpnDnsOff");
        Routes.Text = string.Format(culture, text("VpnRouteCount"), RouteCount);
        Actions.IsVisible = !NameEditor.IsVisible;
        Toggle.IsVisible = tunnel.Enabled.HasValue;
        Toggle.IsEnabled = editable && tunnel.Enabled.HasValue;
        Rename.IsEnabled = editable && tunnel.CanRename;
        Delete.IsEnabled = editable;
        Transfer.IsVisible = multiple;
        Transfer.IsEnabled = editable && !NameEditor.IsVisible && RouteCount > 0;
        Label(Toggle, tunnel.Enabled == true ? "VpnDisable" : "VpnEnable");
        Label(Rename, string.IsNullOrWhiteSpace(tunnel.DisplayName) ? "VpnSetName" : "VpnRename");
        Label(Delete, "VpnDelete");
        Label(Transfer, "VpnStartTransfer");
        NameLabel.Text = text("WgDescription");
        AutomationProperties.SetName(NewName, NameLabel.Text);
        StageName.Content = text("VpnStageName");
        CancelName.Content = text("Cancel");
        NameError.Text = text("VpnNameError");
        ValidateName();

        void Label(Button button, string key)
        {
            button.Content = text(key);
            AutomationProperties.SetName(button, $"{button.Content} · {tunnel.Label}");
        }
    }
}
