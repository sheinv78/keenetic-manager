using Avalonia.Controls;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public sealed record ServiceNetworkRow(string Network, string Exit);

public partial class MainWindow
{
    private const string ServiceIpv4Prefix = "IPv4 · ";
    private Dictionary<string, ServicePaths> servicePaths = [];
    private bool ReadingPaths => currentPage == "services" && activeRead != null;

    private readonly record struct PathShares(ulong Vpn, ulong Direct, ulong Unknown)
    {
        public ulong Total => Vpn + Direct + Unknown;
        public RoutingMode Mode => Total == 0 || Unknown > 0 ? RoutingMode.Unknown :
            Direct == 0 ? RoutingMode.Tunnel : Vpn == 0 ? RoutingMode.Direct : RoutingMode.Mixed;
    }

    private RoutingMode ExitMode(string exit)
    {
        if (RouteDraft.IsTunnelInterface(exit)) return RoutingMode.Tunnel;
        if ((draft ?? fileCommentPlan)?.ServiceProviders.Contains(exit) == true ||
            RouteDraft.IsDialUpInterface(exit) || exit == "ISP") return RoutingMode.Direct;
        return RoutingMode.Unknown;
    }

    private PathShares PathFor(string name)
    {
        if (!servicePaths.TryGetValue(name, out var paths)) return default;
        ulong vpn = 0, direct = 0;
        foreach (var (exit, count) in paths.ByExit)
        {
            switch (ExitMode(exit))
            {
                case RoutingMode.Tunnel: vpn += count; break;
                case RoutingMode.Direct: direct += count; break;
            }
        }
        // An unrecognised exit or a local interface is not proof of a direct Internet connection.
        return new(vpn, direct, paths.Total - vpn - direct);
    }

    private ServicePaths? displayedPaths;

    private void RenderPathLists(string? name)
    {
        var loading = ReadingPaths || coverageRead != null;
        if (loading || name == null || coverageReport == null ||
            !servicePaths.TryGetValue(name, out var paths))
        {
            displayedPaths = null;
            TunnelNetworks.ItemsSource = DirectNetworks.ItemsSource = null;
            ServiceNetworkLists.IsVisible = false;
            ServiceNetworksStatus.IsVisible = true;
            ServiceNetworksStatus.Text = T(loading ? "ServiceLoading" : coverageReport == null ? "CoverageNoSnapshot" :
                connected && activeError != null ? activeError : "PathUnknown");
            return;
        }

        if (!ReferenceEquals(displayedPaths, paths))
        {
            var exits = paths.ByExit.Keys.ToDictionary(exit => exit, exit => (Mode: ExitMode(exit), Label: ExitLabel(exit)));
            var tunnels = new List<ServiceNetworkRow>();
            var direct = new List<ServiceNetworkRow>();
            foreach (var (network, exit) in paths.Networks())
            {
                var (mode, label) = exits[exit];
                if (mode == RoutingMode.Tunnel) tunnels.Add(new(network.ToString(), label));
                if (mode == RoutingMode.Direct) direct.Add(new(network.ToString(), label));
            }
            TunnelNetworks.ItemsSource = tunnels;
            DirectNetworks.ItemsSource = direct;
            displayedPaths = paths;
        }
        ServiceNetworkLists.IsVisible = TunnelNetworks.ItemCount + DirectNetworks.ItemCount > 0;
        SetNetworkList(TunnelNetworks, TunnelNetworksTitle, TunnelNetworksEmpty, "PathTunnel");
        SetNetworkList(DirectNetworks, DirectNetworksTitle, DirectNetworksEmpty, "RouteDirect");
        ServiceNetworksStatus.IsVisible = !ServiceNetworkLists.IsVisible || PathFor(name).Unknown > 0;
        ServiceNetworksStatus.Text = T(ServiceNetworkLists.IsVisible ? "ServiceNetworksUnknown" : "PathUnknown");
        ArrangeServiceNetworks();
    }

    private void ArrangeServiceNetworks()
    {
        if (!ServiceNetworkLists.IsVisible) return;

        // Reserve the measured header, actions and any notices. A short list gives its spare room to the other.
        var height = ServicesPage.Bounds.Size.Deflate(ServicePane.BorderThickness).Deflate(ServicePane.Padding).Height;
        var vpn = TunnelNetworks.IsVisible ? TunnelNetworks.Bounds.Height : 0;
        var direct = DirectNetworks.IsVisible ? DirectNetworks.Bounds.Height : 0;
        var available = Math.Floor(height - ServiceDetailsContent.Bounds.Height + vpn + direct);
        const double minimum = 104; // Keep four rows usable when the pane itself needs to scroll.
        TunnelNetworks.MaxHeight = Math.Max(minimum, available - Math.Min(direct, Math.Ceiling(available / 2)));
        DirectNetworks.MaxHeight = Math.Max(minimum, available - Math.Min(vpn, Math.Floor(available / 2)));
    }

    private void SetNetworkList(ListBox list, TextBlock title, TextBlock empty, string key)
    {
        title.Text = $"{T(key)} · {list.ItemCount}";
        list.IsVisible = list.ItemCount > 0;
        empty.IsVisible = !list.IsVisible;
        empty.Text = T("NoServiceNetworks");
    }

    private bool MatchesServiceFilter(string name) => CoverageFilter.SelectedIndex switch
    {
        <= 0 => true,
        (int)RoutingMode.Automatic => SelectedExits(name).Length == 0 && !serviceDns.ContainsKey(name),
        (int)RoutingMode.Dns => serviceDns.ContainsKey(name),
        var index => index == (int)PathFor(name).Mode
    };

    private string PathLabel(RoutingMode mode) => T(mode switch
    {
        RoutingMode.Tunnel => "PathTunnel",
        RoutingMode.Direct => "RouteDirect",
        RoutingMode.Mixed => "PathMixed",
        _ => "PathUnknown"
    });

    private string PathSource() => fileCommentPlan != null ? T("PathFromFile") :
        T(ViewingCache ? "PathFromCache" : "ActiveRoutesTitle") +
        (activeReadAt is { } time ? " · " + time.ToString("g", culture) : "");

    private string Share(ulong count, ulong total)
    {
        var percent = 100m * count / total;
        return (percent switch
        {
            > 0 and < 0.01m => "<" + 0.01m.ToString(culture),
            > 99.99m and < 100 => ">" + 99.99m.ToString(culture),
            _ => percent.ToString("0.##", culture)
        }) + "%";
    }

    private void RenderServicePath(string? name)
    {
        ServicePathSummary.IsVisible = name != null && coverageReport != null;
        if (name == null || coverageReport == null) return;
        var path = PathFor(name);
        ServiceDns.IsVisible = serviceDns.TryGetValue(name, out var rules);
        ServiceDns.Text = rules == null ? "" : ServiceDnsSummary(rules);
        ServiceSetting.Text = ServiceIpv4Prefix + DestinationLabel(name);
        ServicePathBar.IsVisible = !ReadingPaths && (path.Mode == RoutingMode.Mixed ||
            path.Unknown > 0 && path.Unknown < path.Total);
        if (ReadingPaths || path.Total == 0)
        {
            ToolTip.SetTip(ServiceCurrent, null);
            ServiceCurrent.Text = ServiceIpv4Prefix + (ReadingPaths || coverageRead != null ? T("ServiceLoading") : T("PathUnknown"));
            return;
        }

        ToolTip.SetTip(ServiceCurrent, PathSource() + "\n" + T("PathScope"));
        var lines = new List<string>();
        if (path.Vpn > 0) lines.Add(T("PathTunnel") + " · " + Share(path.Vpn, path.Total));
        if (path.Direct > 0) lines.Add(T("RouteDirect") + " · " + Share(path.Direct, path.Total));
        if (path.Unknown > 0) lines.Add(T("PathUnknown") + " · " + Share(path.Unknown, path.Total));
        ServiceCurrent.Text = string.Join("\n", lines.Select(line => ServiceIpv4Prefix + string.Format(culture, T("PathAddresses"), line)));
        if (!catalogProfiles.ContainsKey(name) && !customProfiles.ContainsKey(name))
            ServiceCurrent.Text += "\n" + T("PathFromRule");
        if (!connected) ServiceCurrent.Text += "\n" + PathSource();
        var widths = ServicePathBar.ColumnDefinitions;
        widths[0].Width = new GridLength(path.Vpn, GridUnitType.Star);
        widths[1].Width = new GridLength(path.Direct, GridUnitType.Star);
        widths[2].Width = new GridLength(path.Unknown, GridUnitType.Star);
    }
}
