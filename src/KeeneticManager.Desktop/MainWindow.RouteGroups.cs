using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

internal sealed record RouteGroupRow(ConfiguredRouteGroup Group, string Title, string Current, int Count,
    string Preview, string[] Providers, string[] Tunnels, string ExitHint, string DetailsHint, string DnsLabel)
{
    public bool CanConvert => !Group.Managed;
    public bool CanChangeExit => Providers.Length + Tunnels.Length > 0;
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
    }

    private void ReturnToRouteGroups()
    {
        showRouteTable = false;
        ExitRouteSelection();
        RefreshRows();
        ShowRouteTable.Focus();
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
        RouteTableScroll.IsVisible = RouteTableView.IsVisible = !GroupView.IsVisible;
        RenderBackButton();
        if (!GroupView.IsVisible || draft == null)
        {
            RouteGroupList.ItemsSource = null;
            return;
        }

        GroupSearch.Watermark = T("GroupSearch");
        ShowRouteTable.Content = T("ShowRouteTable");
        GroupScope.Text = T("SavedGroupScope");
        GroupNameHeader.Text = T("SavedGroupTitle");
        GroupCountHeader.Text = T("SavedNetworkCount");
        GroupExitHeader.Text = T("Exit");
        var providers = draft.ServiceProviders.ToArray();
        var tunnels = draft.ServiceTunnels.ToArray();
        var query = GroupSearch.Text?.Trim() ?? "";
        var groups = draft.ConfiguredGroups;
        GroupView.Classes.Set("hasDnsAction", groups.Any(group => !group.Managed));
        var duplicateNames = groups.GroupBy(g => g.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var rows = new List<RouteGroupRow>();
        foreach (var group in groups)
        {
            var title = group.Name;
            if (duplicateNames.Contains(title)) title += " · " + T(group.Managed ? "NamedService" : "NamedGroup");
            var exits = group.Routes.Select(r => r.Fields.Exit).Distinct().ToArray();
            var current = string.Join(", ", exits.Select(ExitLabel));
            var networks = group.Members.Select(m => m.Network).Distinct().ToArray();
            var match = query.Length == 0 ? null : networks.FirstOrDefault(n => n.Contains(query, StringComparison.Ordinal));
            if (match == null && !title.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !current.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            var direct = providers.Except(exits.Length == 1 ? exits : []).ToArray();
            var via = tunnels.Except(exits.Length == 1 ? exits : []).ToArray();
            var preview = match ?? string.Join(", ", networks.Take(2)) + (networks.Length > 2 ? "…" : "");
            var hint = direct.Length + via.Length == 0 ? "GroupNoExit" : "GroupChangeExit";
            rows.Add(new(group, title, current, networks.Length, preview, direct, via,
                current + "\n" + T(hint), T("GroupDetails") + " · " + title, T("RoutesToDns")));
        }
        RouteGroupList.ItemsSource = rows;
        GroupTable.IsVisible = rows.Count > 0;
        UpdateGroupActions();
    }

    private bool CanMoveGroup => currentPage == "routes" && RouteTabs.SelectedItem == ConfiguredTab &&
        CanEditServices && draft is { PlanCount: 0, Report.Skipped: 0 } &&
        duplicatePreviews.Count == 0 && groupDestinationRead == null && GroupView.IsVisible;

    private void UpdateGroupActions()
    {
        if (!GroupView.IsVisible) return;
        RouteGroupList.Classes.Set("readOnly", !CanMoveGroup);
        var message = groupDestinationRead != null ? "ServiceLoading" :
            draft?.PlanCount > 0 || duplicatePreviews.Count > 0 ? "ServicePendingPlan" :
            draft?.Report.Skipped > 0 ? "ServiceIncomplete" :
            RouteGroupList.ItemCount == 0 ? (draft?.ConfiguredGroups.Count == 0 ? "NoNamedGroups" : "NoMatchingGroups") :
            groupMessage;
        GroupStatus.IsVisible = message != null;
        GroupStatus.Text = message == null ? "" : T(message);
    }

    private void ShowGroupNetworks(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: RouteGroupRow row } button) return;
        var details = new StackPanel { Spacing = 8, Width = 330 };
        details.Children.Add(new TextBlock
        {
            Text = string.Format(culture, T("GroupExitScope"), row.Title, row.Count), FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        details.Children.Add(new ScrollViewer
        {
            MaxHeight = 270, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new SelectableTextBlock
            {
                Text = string.Join('\n', row.Group.Members.Select(m => $"{m.Network}  →  {ExitLabel(m.Exit)}")),
                TextWrapping = TextWrapping.Wrap, LineHeight = 23
            }
        });
        var flyout = new Flyout { Content = details };
        FlyoutBase.SetAttachedFlyout(button, flyout);
        flyout.ShowAt(button);
    }

    private void ChooseGroupExit(object? sender, RoutedEventArgs args)
    {
        if (!CanMoveGroup || sender is not Button { DataContext: RouteGroupRow { CanChangeExit: true } row } button) return;
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuItem { Header = string.Format(culture, T("GroupExitScope"), row.Title, row.Count), IsEnabled = false });
        foreach (var target in row.Providers.Concat(row.Tunnels))
        {
            var kind = T(row.Providers.Contains(target) ? "RouteDirect" : "PathTunnel");
            var item = new MenuItem { Header = $"{kind} · {ExitLabel(target)}" };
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
