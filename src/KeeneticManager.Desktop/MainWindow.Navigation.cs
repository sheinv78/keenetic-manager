using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private sealed record BackStep(string Label, Action Navigate, bool Enabled = true);
    private string? planOrigin;
    private TabItem? analysisOrigin;
    private int navigationRevision;

    private void InitializeNavigation()
    {
        NavigateBack.Click += (_, _) => GoBack();
        KeyDown += (_, args) =>
        {
            if (args.Handled || args.Key != Key.Escape || (!NavigateBack.IsEffectivelyVisible && !DnsClose.IsEffectivelyVisible) ||
                !NavigateBack.IsEnabled || this.GetVisualDescendants().OfType<ComboBox>().Any(box => box.IsDropDownOpen))
                return;
            args.Handled = GoBack();
        };
        ToolTip.SetTip(NavigateBack, "Esc");
    }

    private bool CanReturnToSession => !profileBusy && connectionCancellation == null && discoveryCancellation == null;

    private bool HasRouterSession => connected && session != null && draft != null;

    // Снимок из файла или кэша доступен для просмотра без сеанса. Старый отчёт,
    // сохранившийся в памяти после отключения, сам по себе не открывает маршруты.
    private bool CanOpenPage(string page) => HasRouterSession || page switch
    {
        "vpn" or "zones" => false,
        "routes" => fileCommentPlan != null || PlanAwaitingLogin != null ||
            offlineCachePath != null && offlineCachePath == SelectedCachePath(),
        "plan" => VisiblePlan?.PlanCount > 0 || duplicatePreviews.Count > 0 || planMessage != null,
        _ => true
    };

    private void RenderNavigation()
    {
        bool busy = applyCancellation != null || Observing;
        RouterPageButton.IsEnabled = ServicesPageButton.IsEnabled = ResolverPageButton.IsEnabled =
            ConfigurationPageButton.IsEnabled = UpdatesPageButton.IsEnabled = !busy;
        VpnPageButton.IsEnabled = !busy && CanOpenPage("vpn");
        ZonesPageButton.IsEnabled = !busy && CanOpenPage("zones");
        RoutesPageButton.IsEnabled = !busy && CanOpenPage("routes");
        PlanPageButton.IsEnabled = !Observing && CanOpenPage("plan");
        if (trayPlan != null) trayPlan.IsEnabled = PlanPageButton.IsEnabled;
    }

    // Derive the destination from the current screen. Returning must not replay commands or reopen old sessions.
    private BackStep? CurrentBackStep()
    {
        switch (currentPage)
        {
            case "router" when editingConnection && connected && !editingProfile && draft?.Address != null:
                return new(T("BackToSession"), () => ShowConnectionForm(false), CanReturnToSession);
            case "services" when CustomServiceEditor.IsVisible:
                return new(T("CustomService"), () => ShowServiceEditor(false));
            case "vpn" when vpnWizardOpen:
                return new(T("VpnBack"), ReturnToVpnOverview);
            case "plan" when draft?.Transfer != null:
                return new(T("VpnBackToDirection"), ReturnToVpnDirection,
                    connected && session != null && !JournalBlocked && !openingFile && connectionCancellation == null &&
                    !Observing && !recoveryPending && duplicatePreviews.Count == 0);
            case "plan" when planOrigin is { } page && CanOpenPage(page):
                var title = page == "routes" && RouteTabs.SelectedItem is TabItem tab
                    ? ReturnToTabLabel(tab) : string.Format(culture, T("BackToPage"), PageTitle(page));
                return new(title, () => ShowPage(page), !Observing);
            case "routes" when RouteTabs.SelectedItem == DnsRoutesTab && DnsListEditor.IsVisible:
                return new(ReturnToTabLabel(DnsRoutesTab), RequestDnsClose);
            case "routes" when RouteTabs.SelectedItem == DetailedAnalysisTab:
                var target = analysisOrigin ?? ConfiguredTab;
                return new(ReturnToTabLabel(target), () => RouteTabs.SelectedItem = target);
            case "routes" when RouteTabs.SelectedItem == AnalysisTab && RouteDiagnostics.IsVisible:
                if (CommentEditor.IsVisible) return new(T("BackToSuggestions"), CloseCommentEditor);
                if (nestedReport != null || adjacentReport != null || comments != null ||
                    rangeRead != null || commentRead != null)
                    return new(T("BackToDiagnostics"), () => ReturnFromDiagnostics(false));
                return new(T("BackToOptimization"), () => ReturnFromDiagnostics(true));
            case "routes" when RouteTabs.SelectedItem == ConfiguredTab && showRouteTable &&
                connected && draft != null && session != null:
                return new(T("BackToGroups"), ReturnToRouteGroups);
            default:
                return null;
        }
    }

    private string ReturnToTabLabel(TabItem tab)
    {
        if (tab == AnalysisTab && RouteDiagnostics.IsVisible)
        {
            if (comments != null) return T("BackToSuggestions");
            if (nestedReport != null) return string.Format(culture, T("BackToPage"), T("NestedCheck"));
            if (adjacentReport != null) return string.Format(culture, T("BackToPage"), T("AdjacentCheck"));
            return T("BackToDiagnostics");
        }
        return string.Format(culture, T("BackToPage"), tab.Header);
    }

    private void RenderBackButton()
    {
        var step = CurrentBackStep();
        NavigateBack.IsVisible = step != null && !OnDnsTab;
        NavigateBack.Content = step?.Label;
        NavigateBack.IsEnabled = step?.Enabled == true && applyCancellation == null;
    }

    private bool GoBack()
    {
        if (applyCancellation != null || CurrentBackStep() is not { Enabled: true } step) return false;
        navigationRevision++;
        step.Navigate();
        RenderBackButton();
        return true;
    }
}
