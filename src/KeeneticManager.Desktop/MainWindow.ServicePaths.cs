using Avalonia.Controls;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private Dictionary<string, ServicePaths> servicePaths = [];
    private bool ReadingPaths => currentPage == "services" && activeRead != null;

    private readonly record struct PathShares(ulong Vpn, ulong Direct, ulong Unknown)
    {
        public ulong Total => Vpn + Direct + Unknown;
        public RoutingMode Mode => Total == 0 || Unknown > 0 ? RoutingMode.Unknown :
            Direct == 0 ? RoutingMode.Tunnel : Vpn == 0 ? RoutingMode.Direct : RoutingMode.Mixed;
    }

    private PathShares PathFor(string name)
    {
        if (!servicePaths.TryGetValue(name, out var paths)) return default;
        ulong vpn = 0, direct = 0;
        foreach (var (exit, count) in paths.ByExit)
        {
            if (RouteDraft.IsTunnelInterface(exit)) vpn += count;
            else if ((draft ?? fileCommentPlan)?.ServiceProviders.Contains(exit) == true ||
                RouteDraft.IsDialUpInterface(exit) || exit == "ISP") direct += count;
        }
        // An unrecognised exit or a local interface is not proof of a direct Internet connection.
        return new(vpn, direct, paths.Total - vpn - direct);
    }

    private bool MatchesServiceFilter(string name) => CoverageFilter.SelectedIndex switch
    {
        <= 0 => true,
        (int)RoutingMode.Automatic => SelectedExits(name).Length == 0,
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
        ServiceSetting.Text = DestinationLabel(name);
        ServicePathBar.IsVisible = !ReadingPaths && (path.Mode == RoutingMode.Mixed ||
            path.Unknown > 0 && path.Unknown < path.Total);
        if (ReadingPaths || path.Total == 0)
        {
            ServiceCurrent.Text = ReadingPaths || coverageRead != null ? T("ServiceLoading") : T("PathUnknown");
            return;
        }

        var lines = new List<string>();
        if (path.Vpn > 0) lines.Add(T("PathTunnel") + " · " + Share(path.Vpn, path.Total));
        if (path.Direct > 0) lines.Add(T("RouteDirect") + " · " + Share(path.Direct, path.Total));
        if (path.Unknown > 0) lines.Add(T("PathUnknown") + " · " + Share(path.Unknown, path.Total));
        ServiceCurrent.Text = string.Join("\n", lines.Select(line => string.Format(culture, T("PathAddresses"), line)));
        if (!catalogProfiles.ContainsKey(name) && !customProfiles.ContainsKey(name))
            ServiceCurrent.Text += "\n" + T("PathFromRule");
        if (!connected) ServiceCurrent.Text += "\n" + PathSource();
        var widths = ServicePathBar.ColumnDefinitions;
        widths[0].Width = new GridLength(path.Vpn, GridUnitType.Star);
        widths[1].Width = new GridLength(path.Direct, GridUnitType.Star);
        widths[2].Width = new GridLength(path.Unknown, GridUnitType.Star);
    }
}
