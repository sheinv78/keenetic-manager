using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class VpnTunnelCard : UserControl
{
    internal static void SetStateColor(Control control, bool? enabled)
    {
        control.Classes.Set("positive", enabled == true);
        control.Classes.Set("negative", enabled == false);
        control.Classes.Set("neutral", enabled == null);
    }

    internal static string StateLabel(bool? enabled) =>
        enabled switch { true => "VpnEnabled", false => "VpnDisabled", null => "VpnUnknownState" };

    internal WireGuardTunnel Tunnel => (WireGuardTunnel)DataContext!;
    internal int RouteCount { get; init; }
    internal int DnsRouteCount { get; init; }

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

    internal void Render(Func<string, string> text, CultureInfo culture, bool editable)
    {
        var tunnel = Tunnel;
        TunnelTitle.Text = string.IsNullOrWhiteSpace(tunnel.DisplayName) ? tunnel.Name : tunnel.DisplayName;
        InterfaceId.Text = tunnel.Name;
        InterfaceId.IsVisible = TunnelTitle.Text != tunnel.Name;
        State.Text = text(StateLabel(tunnel.Enabled));
        SetStateColor(State, tunnel.Enabled);
        SetStateColor(Badge, tunnel.Enabled);
        Internet.Text = text(tunnel.InternetAccess ? "VpnInternetOn" : "VpnInternetOff");
        Dns.IsVisible = tunnel.IgnoresDns;
        Dns.Text = text("VpnDnsOff");
        Routes.Text = DnsRouteCount > 0
            ? string.Format(culture, text("VpnRouteTypes"), RouteCount - DnsRouteCount, DnsRouteCount)
            : string.Format(culture, text("VpnRouteCount"), RouteCount);
        Actions.IsVisible = !NameEditor.IsVisible;
        Toggle.IsVisible = tunnel.Enabled.HasValue;
        Toggle.IsEnabled = editable && tunnel.Enabled.HasValue;
        Rename.IsEnabled = editable && tunnel.CanRename;
        Delete.IsEnabled = editable;
        Label(Toggle, tunnel.Enabled == true ? "VpnDisable" : "VpnEnable");
        Label(Rename, string.IsNullOrWhiteSpace(tunnel.DisplayName) ? "VpnSetName" : "VpnRename");
        Label(Delete, "VpnDelete");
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
