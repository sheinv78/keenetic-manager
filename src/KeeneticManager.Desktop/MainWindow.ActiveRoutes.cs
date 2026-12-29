using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? activeRead;
    private IReadOnlyList<ActiveRoute>? activeRows;
    private ActiveRouteRow[]? activeLabels;
    private CancellationTokenSource? labelRead;
    private RockBlackCatalog? activeCatalog;
    private string? activeLanguage;
    private DateTimeOffset? activeReadAt;
    private string? activeError;

    private void InitializeActiveRoutes()
    {
        InitializeActiveRouteOrder();
        InitializeHostCheck();
        RouteTabs.SizeChanged += (_, _) => RouteTabs.Classes.Set("compact", RouteTabs.Bounds.Width < 540);
        RouteTabs.SelectionChanged += async (_, args) =>
        {
            if (args.Source != RouteTabs) return;
            navigationRevision++;
            if (RouteTabs.SelectedItem == DnsRoutesTab || RouteTabs.SelectedItem == HostCheckTab) ExitRouteSelection();
            if (RouteTabs.SelectedItem != HostCheckTab) ResetHostCheck();
            else RenderHostCheck();
            RenderDnsRoutes();
            if (RouteTabs.SelectedItem == DetailedAnalysisTab)
                analysisOrigin = args.RemovedItems.OfType<TabItem>().FirstOrDefault();
            if (RouteTabs.SelectedItem != ConfiguredTab) CancelGroupDestination();
            else UpdateGroupActions();
            if (RouteTabs.SelectedItem != AnalysisTab && RouteTabs.SelectedItem != DetailedAnalysisTab)
            {
                ResetOptimization();
                ResetRanges();
                ResetComments();
            }
            RenderBackButton();
            if (RouteTabs.SelectedIndex == 1)
            {
                ExitRouteSelection();
                if (activeRows == null)
                    await LoadActiveRoutesAsync();
                else
                    RenderActiveRoutes();
            }
            else
            {
                CancelActiveRead();
                if (RouteTabs.SelectedIndex == 2)
                {
                    ExitRouteSelection();
                    RenderAnalysis();
                }
            }
        };
        RefreshActive.Click += async (_, _) => await LoadActiveRoutesAsync();
        LoadActiveCatalog.Click += async (_, _) =>
        {
            if (catalog == null) await CheckUpdatesAsync(catalogOnly: true);
        };
        ActiveSearch.TextChanged += (_, _) => RenderActiveRoutes();
    }

    private void ShowActiveMatches(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ActiveRouteRow row } button) return;
        var details = new StackPanel { Spacing = 10, Width = 320 };
        details.Children.Add(new TextBlock { Text = row.Route.Network, FontWeight = FontWeight.SemiBold });
        details.Children.Add(new ScrollViewer
        {
            MaxHeight = 240,
            Content = new SelectableTextBlock { Text = row.Details, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 12, 0) }
        });
        new Flyout { Content = details }.ShowAt(button);
    }

    private void CancelActiveRead()
    {
        activeRead?.Cancel();
        activeRead = null;
    }

    private void ClearActiveLabels()
    {
        labelRead?.Cancel();
        labelRead = null;
        activeLabels = null;
        activeCatalog = null;
    }

    private void ResetActiveRoutes()
    {
        ResetHostCheck();
        HostInput.Text = "";
        CancelActiveRead();
        ClearActiveLabels();
        activeRows = null;
        activeReadAt = null;
        activeError = null;
        ActiveSearch.Text = "";
        RenderActiveRoutes();
    }

    private async Task LoadActiveRoutesAsync(string page = "routes")
    {
        var client = session;
        if (client == null || !connected || connectionCancellation != null || activeRead != null ||
            (page == "routes" ? RouteTabs.SelectedIndex != 1 : currentPage != page))
        {
            RenderActiveRoutes();
            return;
        }
        using var request = new CancellationTokenSource();
        activeRead = request;
        activeError = null;
        if (page == "services")
        {
            servicePaths.Clear();
            RefreshTileTemplate();
        }
        RenderActiveRoutes();
        try
        {
            var rows = await client.ReadActiveRoutesAsync(request.Token);
            if (activeRead == request && session == client)
            {
                activeRows = rows;
                ClearActiveLabels();
                activeReadAt = DateTimeOffset.Now;
                SaveRouteCache();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (activeRead == request && session == client)
                activeError = ActiveReadIssue(ex);
        }
        finally
        {
            if (activeRead == request)
            {
                activeRead = null;
                if (page == "services") RefreshCoverage();
                if (page == "zones") UpdateZoneButtons();
                RenderActiveRoutes();
            }
        }
    }

    private static string ActiveReadIssue(RouterException ex) => ex.Kind switch
    {
        RouterError.Timeout => "TimeoutError",
        RouterError.NameResolutionFailed => "RouterDnsError",
        RouterError.Unreachable => "NetworkError",
        RouterError.CertificateError => "CertificateError",
        RouterError.AuthenticationFailed => "ActiveLoginRequired",
        RouterError.AccessDenied => "ActiveAccessDenied",
        _ => "ActiveReadError"
    };

    private async void DescribeActiveRoutes(IReadOnlyList<ActiveRoute> rows, RouteReport snapshot)
    {
        labelRead?.Cancel();
        using var request = new CancellationTokenSource();
        labelRead = request;
        var language = culture;
        activeLanguage = language.Name;
        var source = catalog;
        activeCatalog = source;
        try
        {
            var labels = await Task.Run(() => ActiveRouteRow.Build(rows, snapshot, source,
                key => Strings.GetString(key, language) ?? key, request.Token), request.Token);
            if (!request.IsCancellationRequested) activeLabels = labels;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (labelRead == request)
            {
                labelRead = null;
                if (!request.IsCancellationRequested) RenderActiveRoutes();
            }
        }
    }

    private void RenderActiveRoutes()
    {
        ConfiguredTab.Header = T("ConfiguredRoutes");
        ActiveTab.Header = T("ActiveRoutesTitle");
        if (RouteTabs.SelectedIndex != 1)
        {
            ActiveRoutes.ItemsSource = null;
            return;
        }
        bool available = connected && session != null && connectionCancellation == null;
        if (activeRows != null && report != null &&
            (activeLabels == null && labelRead == null || activeCatalog != catalog || activeLanguage != culture.Name))
            DescribeActiveRoutes(activeRows, report);
        ActivePurposeTitle.Text = T("ActivePurpose");
        ActiveNetworkTitle.Text = T("Network");
        ActiveExitTitle.Text = T("OutboundInterface");
        ActiveGatewayTitle.Text = T("Gateway");
        ActiveMetricTitle.Text = T("Metric");
        ActiveSearch.Watermark = T("ActiveSearchHint");
        ActiveSource.Text = available || ViewingCache ? $"{T(ViewingCache ? "FromRouteCache" : "Router")} · {fileName}" +
            (activeReadAt.HasValue ? " · " + activeReadAt.Value.ToString("g", culture) : "") : "";
        ActiveReadProgress.IsVisible = activeRead != null || labelRead != null;
        LoadActiveCatalog.IsVisible = (available || ViewingCache) && catalog == null;
        LoadActiveCatalog.IsEnabled = CanCheck;
        LoadActiveCatalog.Content = T(updateRequest == null ? "ActiveLoadCatalog" : "ServiceLoading");
        RefreshActive.IsEnabled = available && activeRead == null;
        RefreshActive.Content = T("Refresh");
        var term = ActiveSearch.Text?.Trim() ?? "";
        var visible = term.Length == 0 ? activeLabels : activeLabels?.Where(row => row.Matches(term)).ToArray();
        SetActiveRouteRows(visible);
        ActiveStatus.Text = ViewingCache && activeRows == null ? T("NoCachedActive") :
            !available && !ViewingCache ? T("ActiveNeedsRouter") : activeRead != null ? T("ReadingActive")
            : activeError != null ? T(activeError)
            : labelRead != null ? T("ActiveMatching")
            : string.Format(culture, T("ActiveCount"), visible?.Length ?? 0, activeRows?.Count ?? 0);
    }
}
