using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private enum Coverage { Full = 1, Partial, None, Unknown }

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
        var files = customProfiles.ToArray();
        var index = routingIndex;
        RenderCoverage(CatalogService.SelectedItem as string);
        try
        {
            var result = await Task.Run(() =>
            {
                var routes = index ?? new ServiceRoutingIndex(snapshot);
                var results = new Dictionary<string, Core.Router.ServiceCoverage>();
                foreach (var profile in profiles.Values)
                {
                    request.Token.ThrowIfCancellationRequested();
                    results[profile.Name] = routes.Measure(profile);
                }
                foreach (var (name, path) in files)
                {
                    request.Token.ThrowIfCancellationRequested();
                    try
                    {
                        var profile = ServiceProfile.FromSavedProfile(name, LocalTextFile.Read(path));
                        results[name] = routes.Measure(profile);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        // Недоступный профиль не означает отсутствие маршрутов.
                    }
                }
                return (routes, results);
            }, request.Token);
            if (request.IsCancellationRequested || snapshot != ServiceReport) return;
            (routingIndex, coverage) = result;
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

    private Coverage CoverageOf(string name) => coverage.GetValueOrDefault(name) switch
    {
        null => Coverage.Unknown,
        { Covered: 0 } => Coverage.None,
        var match when match.Covered == match.Total => Coverage.Full,
        _ => Coverage.Partial
    };

    private string CoverageSummary(string name)
    {
        var bound = routingIndex?.BoundExits(name) ?? [];
        var parts = new List<string>();
        if (coverage.TryGetValue(name, out var match))
        {
            parts.Add(T(connected ? "SnapshotRoutes" : "FileRoutes"));
            parts.Add(string.Format(culture, T("CoveredAddresses"), match.Covered, match.Total));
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
        return parts.Count == 0 ? T("CoverageUnknown") : string.Join('\n', parts);
    }

    private string ExitLabel(string exit) =>
        draft?.InterfaceLabels.GetValueOrDefault(exit) ?? RouterText.ForDisplay(exit);

    private void RenderCoverage(string? name)
    {
        CoverageFilter.IsVisible = coverageReport != null && (catalog != null || customProfiles.Count > 0);
        CoverageFilter.IsEnabled = !Observing && serviceRead == null && coverageRead == null;
        CoverageAll.Content = T("CoverageAll");
        CoverageFull.Content = T("CoverageFull");
        CoveragePartial.Content = T("CoveragePartial");
        CoverageNone.Content = T("CoverageNone");
        CoverageUnknown.Content = T("CoverageUnknown");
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
            tile.Children.Add(new TextBlock { Text = routingIndex != null && local
                    ? title + " · " + source : title, FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis });
            var label = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Brush.Parse("#52666B"), Text = source };
            var tip = $"{title} · {source}";
            if (routingIndex != null)
            {
                var state = CoverageOf(name);
                var exits = coverage.GetValueOrDefault(name)?.Exits ?? routingIndex.BoundExits(name);
                var status = state == Coverage.Unknown && exits.Count > 0 ? T("CoverageBound") : T("Coverage" + state);
                var needsCatalog = state == Coverage.Unknown && exits.Count == 0 && !local && catalog == null;
                label.Text = needsCatalog ? source : "● " + status + (exits.Count switch
                {
                    0 => "",
                    1 => " · " + RouterText.ForDisplay(exits[0]),
                    _ => " · " + string.Format(culture, T("MultipleExits"), exits.Count)
                });
                label.Foreground = state switch
                {
                    Coverage.Full => Brush.Parse("#00664C"),
                    Coverage.Partial => Brush.Parse("#924300"),
                    _ => label.Foreground
                };
                tip += "\n" + CoverageSummary(name);
            }
            tile.Children.Add(label);
            ToolTip.SetTip(tile, tip);
            return tile;
        });
    }
}
