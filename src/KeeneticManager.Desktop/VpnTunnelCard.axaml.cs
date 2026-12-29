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

    internal static (string Label, bool? Color) StateDisplay(bool? saved, TunnelStatus live) =>
        (live.Enabled, live.Online) switch
        {
            (false, _) => ("VpnDisabled", false),
            (_, false) when live.Enabled == true || saved != false => ("VpnOfflinePeer", false),
            (_, true) => ("VpnOnlinePeer", true),
            (true, _) => ("VpnEnabled", true),
            _ when saved == true => ("VpnSavedEnabled", null),
            _ when saved == false => ("VpnSavedDisabled", false),
            _ => ("VpnUnknownState", null)
        };

    internal WireGuardTunnel Tunnel => (WireGuardTunnel)DataContext!;
    internal int RouteCount { get; init; }
    internal int DnsRouteCount { get; init; }
    internal bool IsUnbound { get; init; }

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

    internal void Render(Func<string, string> text, CultureInfo culture, bool editable, TunnelStatus live, bool snapshotReady)
    {
        var tunnel = Tunnel;
        TunnelTitle.Text = string.IsNullOrWhiteSpace(tunnel.DisplayName) ? tunnel.Name : tunnel.DisplayName;
        InterfaceId.Text = tunnel.Name;
        InterfaceId.IsVisible = TunnelTitle.Text != tunnel.Name;
        var state = StateDisplay(tunnel.Enabled, live);
        State.Text = text(state.Label);
        SetStateColor(State, state.Color);
        SetStateColor(Badge, state.Color);
        StateMismatch.IsVisible = live.Enabled.HasValue && tunnel.Enabled.HasValue && live.Enabled != tunnel.Enabled;
        StateMismatch.Text = text("VpnStateMismatch");
        Internet.Text = text(tunnel.InternetAccess ? "VpnInternetOn" : "VpnInternetOff");
        Dns.IsVisible = tunnel.IgnoresDns;
        Dns.Text = text("VpnDnsOff");
        Routes.Text = DnsRouteCount > 0
            ? string.Format(culture, text("VpnRouteTypes"), RouteCount - DnsRouteCount, DnsRouteCount)
            : string.Format(culture, text("VpnRouteCount"), RouteCount);
        UnboundBadge.IsVisible = IsUnbound && snapshotReady && !StateMismatch.IsVisible;
        UnboundLabel.Text = text("VpnUnbound");
        ToolTip.SetTip(UnboundBadge, text("VpnUnboundHint"));
        AutomationProperties.SetHelpText(UnboundLabel, text("VpnUnboundHint"));
        Actions.IsVisible = !NameEditor.IsVisible;
        Toggle.IsVisible = tunnel.Enabled.HasValue && !StateMismatch.IsVisible;
        Toggle.IsEnabled = editable && Toggle.IsVisible;
        Rename.IsEnabled = editable && tunnel.CanRename;
        Delete.IsEnabled = editable && !StateMismatch.IsVisible;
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
