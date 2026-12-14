using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

internal sealed record RouteGroupRow(ConfiguredRouteGroup Group, string Title, string Current,
    string DirectLabel, string DirectHint, bool ShowDirect, string[] Providers, string TunnelLabel, string TunnelHint, string[] Tunnels)
{
    public bool CanGoDirect => Providers.Length != 0;
    public bool CanUseTunnel => Tunnels.Length != 0;
}

public partial class MainWindow
{
    private bool showRouteTable;
    private CancellationTokenSource? groupDestinationRead;
    private string? groupMessage;

    private void InitializeRouteGroups()
    {
        GroupSearch.TextChanged += (_, _) =>
        {
            groupMessage = null;
            GroupScroll.ScrollToHome();
            RenderRouteGroups();
        };
        ShowRouteTable.Click += (_, _) =>
        {
            CancelGroupDestination();
            showRouteTable = true;
            RefreshRows();
        };
        BackToGroups.Click += (_, _) =>
        {
            showRouteTable = false;
            ExitRouteSelection();
            RefreshRows();
        };
    }

    private void CancelGroupDestination()
    {
        groupDestinationRead?.Cancel();
        groupDestinationRead = null;
        groupMessage = null;
    }

    private void RenderRouteGroups()
    {
        bool online = connected && draft != null && session != null;
        GroupView.IsVisible = online && !showRouteTable;
        RouteTableView.IsVisible = !GroupView.IsVisible;
        BackToGroups.IsVisible = online && showRouteTable;
        BackToGroups.Content = T("BackToGroups");
        if (!GroupView.IsVisible || draft == null)
        {
            RouteGroupList.ItemsSource = null;
            return;
        }

        GroupSearch.Watermark = T("GroupSearch");
        ShowRouteTable.Content = T("ShowRouteTable");
        var providers = draft.ServiceProviders.ToArray();
        var tunnels = draft.ServiceTunnels.ToArray();
        var query = GroupSearch.Text?.Trim() ?? "";
        var groups = draft.ConfiguredGroups;
        var duplicateNames = groups.GroupBy(g => g.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var rows = new List<RouteGroupRow>();
        foreach (var group in groups)
        {
            var title = group.Name;
            if (duplicateNames.Contains(title)) title += " · " + T(group.Managed ? "NamedService" : "NamedGroup");
            if (!title.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            var exits = group.Routes.Select(r => r.Fields.Exit).Distinct().ToArray();
            var current = string.Join(", ", exits.Select(ExitLabel));
            var direct = providers.Except(exits.Length == 1 ? exits : []).ToArray();
            var via = tunnels.Except(exits.Length == 1 ? exits : []).ToArray();
            var onTunnel = exits.Any(tunnels.Contains);
            var onProvider = exits.All(providers.Contains);
            if (onProvider) current = T("RouteDirect") + " · " + current;
            rows.Add(new(group, title, current,
                T("RouteDirect") + (direct.Length > 1 ? " ▾" : ""), Hint(direct, "NoServiceProvider"),
                !onProvider || direct.Length > 0,
                direct, T(onTunnel ? "SwitchTunnel" : "RouteViaTunnel") + (via.Length > 1 ? " ▾" : ""),
                Hint(via, onTunnel ? "NoOtherTunnel" : "NoServiceTunnel"), via));
        }
        RouteGroupList.ItemsSource = rows;
        UpdateGroupActions();

        string Hint(string[] choices, string empty) => choices.Length == 0 ? T(empty) : string.Join("\n", choices.Select(ExitLabel));
    }

    private bool CanMoveGroup => currentPage == "routes" && RouteTabs.SelectedItem == ConfiguredTab &&
        CanEditServices && draft is { PlanCount: 0, Report.Skipped: 0 } &&
        duplicatePreviews.Count == 0 && groupDestinationRead == null && GroupView.IsVisible;

    private void UpdateGroupActions()
    {
        if (!GroupView.IsVisible) return;
        RouteGroupList.IsEnabled = CanMoveGroup;
        var message = groupDestinationRead != null ? "ServiceLoading" :
            draft?.PlanCount > 0 || duplicatePreviews.Count > 0 ? "ServicePendingPlan" :
            draft?.Report.Skipped > 0 ? "ServiceIncomplete" :
            RouteGroupList.ItemCount == 0 ? (draft?.ConfiguredGroups.Count == 0 ? "NoNamedGroups" : "NoMatchingGroups") :
            groupMessage;
        GroupStatus.IsVisible = message != null;
        GroupStatus.Text = message == null ? "" : T(message);
    }

    private void ChooseGroupProvider(object? sender, RoutedEventArgs args) => ChooseGroupExit(sender, false);
    private void ChooseGroupTunnel(object? sender, RoutedEventArgs args) => ChooseGroupExit(sender, true);

    private void ChooseGroupExit(object? sender, bool tunnel)
    {
        if (!CanMoveGroup || sender is not Button { DataContext: RouteGroupRow row } button) return;
        var choices = tunnel ? row.Tunnels : row.Providers;
        if (choices.Length == 1)
        {
            _ = MoveGroupAsync(row.Group, choices[0]);
            return;
        }
        if (choices.Length == 0) return;
        var menu = new MenuFlyout();
        foreach (var target in choices)
        {
            var item = new MenuItem { Header = ExitLabel(target) };
            item.Click += async (_, _) => await MoveGroupAsync(row.Group, target);
            menu.Items.Add(item);
        }
        FlyoutBase.SetAttachedFlyout(button, menu);
        menu.ShowAt(button);
    }

    private async Task MoveGroupAsync(ConfiguredRouteGroup group, string target)
    {
        if (!CanMoveGroup || draft is not { } source || session is not { } client ||
            !source.ConfiguredGroups.Contains(group)) return;
        using var request = new CancellationTokenSource();
        groupDestinationRead = request;
        groupMessage = null;
        UpdateGroupActions();
        try
        {
            var active = await client.ReadActiveRoutesAsync(request.Token);
            if (request.IsCancellationRequested || draft != source || session != client || !CanEditServices ||
                duplicatePreviews.Count > 0 || source.PlanCount != 0) return;
            var result = source.StageGroupDestination(group, target, active);
            if (result.Added > 0) OpenDraft();
            else groupMessage = result.Conflict == null ? "ServicePresent" : "GroupConflict";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException) { if (!request.IsCancellationRequested) groupMessage = "ActiveReadError"; }
        finally
        {
            if (groupDestinationRead == request)
            {
                groupDestinationRead = null;
                UpdateGroupActions();
            }
        }
    }
}
