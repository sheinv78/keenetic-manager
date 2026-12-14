using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? activeRead;
    private IReadOnlyList<ActiveRoute>? activeRows;
    private DateTimeOffset? activeReadAt;
    private string? activeError;

    private void InitializeActiveRoutes()
    {
        InitializeActiveRouteOrder();
        RouteTabs.SelectionChanged += async (_, args) =>
        {
            if (args.Source != RouteTabs) return;
            if (RouteTabs.SelectedIndex != 2)
            {
                ResetRanges();
                ResetComments();
            }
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
        ActiveSearch.TextChanged += (_, _) => RenderActiveRoutes();
    }

    private void CancelActiveRead()
    {
        activeRead?.Cancel();
        activeRead = null;
    }

    private void ResetActiveRoutes()
    {
        CancelActiveRead();
        activeRows = null;
        activeReadAt = null;
        activeError = null;
        ActiveSearch.Text = "";
        RenderActiveRoutes();
    }

    private async Task LoadActiveRoutesAsync()
    {
        var client = session;
        if (client == null || !connected || connectionCancellation != null || activeRead != null || RouteTabs.SelectedIndex != 1)
        {
            RenderActiveRoutes();
            return;
        }
        using var request = new CancellationTokenSource();
        activeRead = request;
        activeError = null;
        RenderActiveRoutes();
        try
        {
            var rows = await client.ReadActiveRoutesAsync(request.Token);
            if (activeRead == request && session == client)
            {
                activeRows = rows;
                activeReadAt = DateTimeOffset.Now;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (activeRead == request && session == client)
                activeError = ex.Kind switch
                {
                    RouterError.Timeout => "TimeoutError",
                    RouterError.Unreachable => "NetworkError",
                    RouterError.CertificateError => "CertificateError",
                    RouterError.AuthenticationFailed => "ActiveLoginRequired",
                    RouterError.AccessDenied => "ActiveAccessDenied",
                    _ => "ActiveReadError"
                };
        }
        finally
        {
            if (activeRead == request)
            {
                activeRead = null;
                RenderActiveRoutes();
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
        ActiveNetworkTitle.Text = T("Network");
        ActiveExitTitle.Text = T("OutboundInterface");
        ActiveGatewayTitle.Text = T("Gateway");
        ActiveMetricTitle.Text = T("Metric");
        TranslateActiveRouteOrder();
        ActiveSearch.Watermark = T("ActiveSearchHint");
        ActiveSource.Text = available ? $"{T("Router")} · {fileName}" +
            (activeReadAt.HasValue ? " · " + activeReadAt.Value.ToString("g", culture) : "") : "";
        ActiveReadProgress.IsVisible = activeRead != null;
        RefreshActive.IsEnabled = available && activeRead == null;
        RefreshActive.Content = T("Refresh");
        var term = ActiveSearch.Text?.Trim() ?? "";
        var visible = term.Length == 0 ? activeRows : activeRows?.Where(row =>
            row.Network.Contains(term, StringComparison.OrdinalIgnoreCase) || row.Exit.Contains(term, StringComparison.OrdinalIgnoreCase)
            || row.Gateway.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
        SetActiveRouteRows(visible);
        ActiveStatus.Text = !available ? T("ActiveNeedsRouter") : activeRead != null ? T("ReadingActive")
            : activeError != null ? T(activeError)
            : string.Format(culture, T("ActiveCount"), visible?.Count ?? 0, activeRows?.Count ?? 0);
    }
}
