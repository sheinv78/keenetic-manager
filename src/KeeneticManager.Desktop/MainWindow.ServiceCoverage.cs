using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private enum RoutingMode { Tunnel = 1, Direct, Automatic, Mixed, Unknown, Dns }

    private IReadOnlyList<ServiceSelection> PendingServices =>
        draft?.Rebuild is { GroupName: null } plan ? plan.Selections : [];

    private string[] SavedExits(string name) => routingIndex?.BoundExits(name) ??
        snapshotServices.Where(s => s.HasBinding && s.Name == name).Select(s => s.Exit).Distinct().ToArray();

    private string[] SelectedExits(string name) => PendingServices.FirstOrDefault(s => s.Name == name) switch
    {
        null => SavedExits(name),
        { Assignment: { } a } => [a.Exit],
        _ => []
    };

    private string DestinationLabel(string name)
    {
        var exits = SelectedExits(name);
        var label = exits.Length == 0 ? T("RouteAutomatic") : string.Join(", ", exits.Select(ExitLabel));
        if (PendingServices.Any(s => s.Name == name)) return T("ServicePlanned") + " · " + label;
        if (exits.Length == 0) return label;
        var count = routingIndex?.BoundNetworkCount(name);
        var saved = count > 0 && (catalogProfiles.ContainsKey(name) || customProfiles.ContainsKey(name))
            ? string.Format(culture, T("ServiceSavedNetworks"), count) : T("ServiceSavedExit");
        return saved + " · " + label;
    }

    private RouteReport? coverageReport;
    private ServiceRoutingIndex? routingIndex;
    private Dictionary<string, Core.Router.ServiceCoverage> coverage = [];
    private Dictionary<string, ServiceDnsMatch[]> serviceDns = [];
    private CancellationTokenSource? coverageRead;

    private RouteReport? ServiceReport => connected || snapshotMessage == "FromFile" && serviceWorkspace == null ||
        ViewingCache && offlineCachePath != null && offlineCachePath == SelectedCachePath()
        ? report : null;

    private void ResetCatalogFilters()
    {
        CatalogSearch.Text = "";
        CoverageFilter.SelectedIndex = 0;
    }

    private async void RefreshCoverage()
    {
        coverageRead?.Cancel();
        coverageRead = null;
        var snapshot = ServiceReport;
        if (coverageReport != snapshot)
        {
            coverageReport = snapshot;
            routingIndex = null;
            coverage.Clear();
            servicePaths.Clear();
            serviceDns.Clear();
            localProfiles.Clear();
            CoverageFilter.SelectedIndex = 0;
            RefreshTileTemplate();
        }
        if (snapshot == null)
        {
            RenderCoverage(CatalogService.SelectedItem as string);
            return;
        }

        using var request = new CancellationTokenSource();
        coverageRead = request;
        var profiles = catalogProfiles;
        var files = new Dictionary<string, string>(customProfiles);
        var index = routingIndex;
        var source = connected ? draft : fileCommentPlan;
        var names = AllServiceNames.ToArray();
        var active = activeError == null && activeRead == null ? activeRows : null;
        var file = fileCommentPlan != null && snapshot.Skipped == 0;
        RenderCoverage(CatalogService.SelectedItem as string);
        try
        {
            var result = await Task.Run(() =>
            {
                var routes = index ?? new ServiceRoutingIndex(snapshot);
                var results = new Dictionary<string, Core.Router.ServiceCoverage>();
                var paths = new Dictionary<string, ServicePaths>();
                var local = new Dictionary<string, ServiceProfile>();
                var table = active != null ? new ServicePathIndex(active) :
                    file ? new ServicePathIndex(snapshot.Routes.Select(r => new ActiveRoute(r.Network,
                        r.Fields.Options is "" or "auto" ? r.Fields.Exit : "", "", null))) : null;
                void Measure(ServiceProfile profile)
                {
                    results[profile.Name] = routes.Measure(profile);
                    if (table != null) paths[profile.Name] = table.Measure(profile);
                }
                foreach (var profile in profiles.Values)
                {
                    request.Token.ThrowIfCancellationRequested();
                    Measure(profile);
                }
                foreach (var (name, path) in files)
                {
                    request.Token.ThrowIfCancellationRequested();
                    try
                    {
                        var profile = ServiceProfile.FromSavedProfile(name, LocalTextFile.Read(path));
                        local[name] = profile;
                        Measure(profile);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        // Недоступный профиль не означает отсутствие маршрутов.
                    }
                }
                foreach (var owner in routes.Owners)
                {
                    request.Token.ThrowIfCancellationRequested();
                    if (!profiles.ContainsKey(owner) && !files.ContainsKey(owner))
                        Measure(routes.AssignedProfile(owner));
                }
                var dns = new Dictionary<string, ServiceDnsMatch[]>();
                if (source?.Report == snapshot && source.DnsLists.Lists.Any(list => list.Route != null))
                {
                    var domainIndex = new ServiceDnsIndex(source.DnsLists);
                    foreach (var name in names)
                    {
                        request.Token.ThrowIfCancellationRequested();
                        var profile = profiles.GetValueOrDefault(name) ?? local.GetValueOrDefault(name);
                        var matches = domainIndex.Match(name, profile?.Domains ?? []);
                        if (matches.Length > 0) dns[name] = matches;
                    }
                }
                return (routes, results, paths, local, dns);
            }, request.Token);
            if (request.IsCancellationRequested || snapshot != ServiceReport) return;
            (routingIndex, coverage, servicePaths, localProfiles, serviceDns) = result;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        finally
        {
            if (coverageRead == request) coverageRead = null;
        }
        RefreshTileTemplate();
        FilterServiceNames();
        RenderServices();
    }

    private string CoverageSummary(string name)
    {
        var bound = SavedExits(name);
        var parts = new List<string>();
        if (serviceDns.TryGetValue(name, out var rules)) parts.Add(ServiceDnsSummary(rules));
        if (servicePaths.TryGetValue(name, out var distribution))
        {
            parts.Add(PathSource());
            foreach (var (exit, count) in distribution.ByExit.OrderByDescending(p => p.Value))
                parts.Add($"{ExitLabel(exit)} · {Share(count, distribution.Total)}");
            if (distribution.Unknown != 0) parts.Add(T("PathUnknown") + " · " + Share(distribution.Unknown, distribution.Total));
            parts.Add(T("PathScope"));
        }
        else if (connected && activeError != null) parts.Add(T(activeError));
        if (coverage.TryGetValue(name, out var match))
        {
            parts.Add(T(connected ? "SnapshotRoutes" : "FileRoutes"));
            parts.Add(string.Format(culture, T("CoveredAddresses"), match.Covered, match.Total) +
                " · " + Share(match.Covered, match.Total));
            if (match.Exits.Count > 0 && !match.Exits.SequenceEqual(bound))
                parts.Add(string.Join(", ", match.Exits.Select(ExitLabel)));
        }
        if (ServiceProfile.IsCatalogId(name))
        {
            var label = ServiceProfile.DisplayLabel(name);
            foreach (var row in snapshotServices.Where(row => row.CommentCount > 0 && row.Name.Equals(label, StringComparison.OrdinalIgnoreCase)))
                parts.Add(string.Format(culture, T("MatchingComments"), row.CommentCount, ExitLabel(row.Exit), label));
            if (catalog == null) parts.Add(T("CatalogCoverageHint"));
        }
        if (bound.Length > 0)
            parts.Add(string.Format(culture, T("BoundExits"), string.Join(", ", bound.Select(ExitLabel))));
        else if (match?.Covered > 0) parts.Add(T("CoverageUnbound"));
        if (bound.Length == 0 && rules == null) parts.Add(T("AutomaticHint"));
        return string.Join('\n', parts);
    }

    private string ServiceDnsSummary(ServiceDnsMatch[] rules) => string.Join('\n', rules.Select(match =>
    {
        var via = ExitLabel(match.List.Route!.Interface);
        var scope = match.Total == 0 ? T("ServiceDnsName") :
            string.Format(culture, T("ServiceDnsDomains"), match.Matched, match.Total);
        return $"DNS · {match.List.Name} → {via} · {scope}";
    }));

    private string ExitLabel(string exit) =>
        VisiblePlan?.InterfaceLabels.GetValueOrDefault(exit) ?? RouterText.ForDisplay(exit);

    private void RenderCoverage(string? name)
    {
        CoverageFilter.IsVisible = coverageReport != null && (catalog != null || customProfiles.Count > 0 || boundServices.Count > 0);
        CoverageFilter.IsEnabled = !Observing && serviceRead == null && coverageRead == null && !ReadingPaths;
        CoverageAll.Content = T("CoverageAll");
        FilterTunnel.Content = ServiceIpv4Prefix + T("PathTunnel");
        FilterDirect.Content = ServiceIpv4Prefix + T("RouteDirect");
        FilterAutomatic.Content = T("RouteAutomatic");
        FilterMixed.Content = ServiceIpv4Prefix + T("PathMixed");
        FilterUnknown.Content = ServiceIpv4Prefix + T("PathUnknown");
        FilterDns.Content = T("ServiceDnsFilter");
        RenderPathLists(name);
        RenderComparisonInputs();
    }

    private void RenderComparisonInputs()
    {
        var name = ComparisonService.SelectedItem as string;
        var profile = ComparisonProfile;
        RenderCoverage();
        CatalogSummary.IsVisible = profile != null;
        CatalogSummary.Text = profile == null ? "" :
            string.Format(culture, T("ServiceSnapshot"), profile.Networks.Count, profile.Fingerprint[..12]) +
            (profile.Domains.Count > 0 && profile.IsCatalog ? string.Format(culture, T("DomainCount"), profile.Domains.Count) : "");
        ExitPicker.IsVisible = name != null && (profile != null || boundServices.Contains(name)) &&
            (connected && draft != null || fileCommentPlan != null);
        RenderProfileComparison();
        CoverageDetails.IsVisible = name != null;
        CoverageDetails.Text = name == null ? "" : coverageReport == null ? T("CoverageNoSnapshot") :
            coverageRead != null ? T("ServiceLoading") : CoverageSummary(name);
    }

    private void RefreshTileTemplate()
    {
        CatalogService.Classes.Set("withDns", serviceDns.Count > 0);
        ArrangeServices();
        CatalogService.ItemTemplate = new FuncDataTemplate<string>((name, _) =>
        {
            if (name == null) return null;
            var title = ServiceProfile.DisplayLabel(name);
            var local = customProfiles.ContainsKey(name);
            var source = local ? T("LocalProfile") : ServiceProfile.IsCatalogId(name) ? "RockBlack" :
                T(connected ? "RouterBinding" : "FileBinding");
            var tile = new StackPanel { Spacing = 2 };
            var caption = PendingServices.Any(s => s.Name == name) ? title + " · " + T("ServicePlanned") :
                routingIndex != null && local ? title + " · " + source : title;
            tile.Children.Add(new TextBlock { Text = caption, FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis });
            var label = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                Classes = { "serviceState" }, Text = source };
            var state = RoutingMode.Unknown;
            var tip = $"{title} · {source}";
            if (routingIndex != null)
            {
                state = ReadingPaths ? RoutingMode.Unknown : PathFor(name).Mode;
                label.Text = ServiceIpv4Prefix + (ReadingPaths ? T("ServiceLoading") : PathLabel(state));
                if (serviceDns.TryGetValue(name, out var rules))
                {
                    var modes = rules.Select(match => ExitMode(match.List.Route!.Interface)).Distinct().ToArray();
                    var mode = modes.Length == 1 ? modes[0] : modes.Contains(RoutingMode.Unknown) ? RoutingMode.Unknown : RoutingMode.Mixed;
                    var dns = rules[0].Total == 0 ? string.Join(", ", rules.Select(r => ExitLabel(r.List.Route!.Interface)).Distinct()) : PathLabel(mode);
                    tile.Children.Add(new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                        Classes = { "serviceState" }, Text = "DNS · " + dns });
                    if (mode == RoutingMode.Unknown || rules[0].Total == 0) state = RoutingMode.Unknown;
                    else if (mode != state && state != RoutingMode.Unknown) state = RoutingMode.Mixed;
                }
                tip += "\n" + ServiceIpv4Prefix + DestinationLabel(name) + "\n" + CoverageSummary(name);
            }
            tile.Children.Add(label);
            var frame = new Border
            {
                Classes = { "serviceTile", state.ToString().ToLowerInvariant() },
                CornerRadius = new(8), BorderThickness = new(2), Padding = new(12, 4), Child = tile
            };
            ToolTip.SetTip(frame, tip);
            return frame;
        });
    }
}
