using Avalonia.Controls;
using Avalonia.Interactivity;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

internal static class VpnTestControls
{
    internal static VpnTunnelCard[] TunnelCards(this MainWindow window) =>
        window.FindControl<Grid>("VpnCards")!.Children.Cast<VpnTunnelCard>().ToArray();

    internal static VpnTunnelCard TunnelCard(this MainWindow window, string name) =>
        Assert.Single(window.TunnelCards(), card => card.Tunnel.Name == name);

    internal static void Press(this Button button)
    {
        Assert.True(button.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
