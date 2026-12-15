using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private enum RoutingMode { Tunnel = 1, Direct, Automatic, Mixed, Unknown }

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
        return exits.Length == 0 ? label : T("ServiceRule") + " · " + label;
    }

    private RouteReport? coverageReport;
    private ServiceRoutingIndex? routingIndex;
    private Dictionary<string, Core.Router.ServiceCoverage> coverage = [];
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
                return (routes, results, paths, local);
            }, request.Token);
            if (request.IsCancellationRequested || snapshot != ServiceReport) return;
            (routingIndex, coverage, servicePaths, localProfiles) = result;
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
        if (bound.Length == 0) parts.Add(T("AutomaticHint"));
        return string.Join('\n', parts);
    }

    private string ExitLabel(string exit) =>
        draft?.InterfaceLabels.GetValueOrDefault(exit) ?? RouterText.ForDisplay(exit);

    private void RenderCoverage(string? name)
    {
        CoverageFilter.IsVisible = coverageReport != null && (catalog != null || customProfiles.Count > 0 || boundServices.Count > 0);
        CoverageFilter.IsEnabled = !Observing && serviceRead == null && coverageRead == null && !ReadingPaths;
        CoverageAll.Content = T("CoverageAll");
        FilterTunnel.Content = T("PathTunnel");
        FilterDirect.Content = T("RouteDirect");
        FilterAutomatic.Content = T("RouteAutomatic");
        FilterMixed.Content = T("PathMixed");
        FilterUnknown.Content = T("PathUnknown");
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
                Foreground = Brush.Parse("#52666B"), Text = source };
            var background = "#F1F5F4";
            var tip = $"{title} · {source}";
            if (routingIndex != null)
            {
                var state = ReadingPaths ? RoutingMode.Unknown : PathFor(name).Mode;
                label.Text = ReadingPaths ? T("ServiceLoading") : "● " + PathLabel(state);
                (background, label.Foreground) = state switch
                {
                    RoutingMode.Tunnel => ("#CBECE4", Brush.Parse("#00664C")),
                    RoutingMode.Direct => ("#DFEDFC", Brush.Parse("#285C9A")),
                    RoutingMode.Mixed => ("#FFE9CE", Brush.Parse("#924300")),
                    _ => (background, label.Foreground)
                };
                tip += "\n" + DestinationLabel(name) + "\n" + CoverageSummary(name);
            }
            tile.Children.Add(label);
            var frame = new Border
            {
                Classes = { "serviceTile" }, Background = Brush.Parse(background),
                CornerRadius = new(8), BorderThickness = new(2), Padding = new(12, 4), Child = tile
            };
            ToolTip.SetTip(frame, tip);
            return frame;
        });
    }
}
