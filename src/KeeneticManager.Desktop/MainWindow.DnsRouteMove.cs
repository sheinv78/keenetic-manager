using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private void ChooseDnsList(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button button || !CanChangeDnsList || draft is not { } source ||
            currentPage != "routes" || RouteTabs.SelectedItem != ConfiguredTab) return;

        var group = (button.DataContext as RouteGroupRow)?.Group;
        if (group != null ? !CanMoveGroup || !source.ConfiguredGroups.Contains(group) :
            button != SelectedToDns || !selectingRoutes || markedRoutes.Count == 0) return;
        var routes = group?.Routes ?? markedRoutes.OrderBy(r => r.Line).ToArray();
        var issue = source.CheckDnsSource(routes, out var binding);
        if (originalDnsFields != null && CurrentDnsFields() != originalDnsFields) issue = "DnsMovePending";
        if (issue != null)
        {
            if (group == null) Status.Text = T(issue);
            else { groupMessage = issue; UpdateGroupActions(); }
            return;
        }

        var lists = source.DnsLists.Lists.ToArray();
        var matching = lists.Where(l => l.Unsupported == null && l.Route == binding)
            .OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var common = routes[0].Fields.DisplayComment;
        var title = TunnelRename.Valid(common) && routes.All(r => r.Fields.DisplayComment == common)
            ? common : "IPv4 " + binding!.Interface;
        var suggested = title;
        for (int n = 2; lists.Any(l => string.Equals(l.Name, suggested, StringComparison.OrdinalIgnoreCase)); n++)
            suggested = $"{title} ({n})";

        var target = new ComboBox
        {
            ItemsSource = matching.Select(l => l.Name).Prepend(T("DnsNewList")).ToArray(), SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch, IsVisible = matching.Length > 0
        };
        var name = new TextBox { Text = suggested, Watermark = T("DnsListTitle") };
        AutomationProperties.SetName(target, T("RoutesToDns"));
        AutomationProperties.SetName(name, T("DnsListTitle"));
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false, Classes = { "warning" } };
        var cancel = new Button { Content = T("Cancel") };
        var stage = new Button { Content = T("StageAddition"), Classes = { "primary" } };
        var panel = new StackPanel
        {
            Width = 316, Spacing = 10,
            Children =
            {
                new TextBlock { Text = T("RoutesToDns"), FontSize = 17, FontWeight = FontWeight.SemiBold },
                new TextBlock
                {
                    Text = $"IPv4 × {routes.Count} · {ExitLabel(binding!.Interface)}", TextWrapping = TextWrapping.Wrap
                },
                target, name,
                new TextBlock
                {
                    Text = T(matching.Length == 0 ? "DnsMoveNewOnly" : "DnsMoveDestination"),
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { "neutral" }, FontSize = 12
                },
                error,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8, Children = { cancel, stage }
                }
            }
        };
        var flyout = new Flyout { Content = panel };
        void StageConversion()
        {
            if (!flyout.IsOpen || source != draft || !CanChangeDnsList || currentPage != "routes" ||
                RouteTabs.SelectedItem != ConfiguredTab || target.SelectedIndex < 0 ||
                (group == null ? !selectingRoutes || !markedRoutes.SetEquals(routes) : !CanMoveGroup)) return;
            var id = target.SelectedIndex == 0 ? null : matching[target.SelectedIndex - 1].Id;
            var problem = source.StageRoutesToDns(routes, name.Text ?? "", id);
            if (problem != null)
            {
                error.Text = T(problem);
                error.IsVisible = true;
                if (name.IsVisible) name.Focus();
                return;
            }
            flyout.Hide();
            OpenDraft();
        }
        target.SelectionChanged += (_, _) =>
        {
            error.IsVisible = false;
            name.IsVisible = target.SelectedIndex == 0;
        };
        name.TextChanged += (_, _) => error.IsVisible = false;
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; StageConversion(); } };
        cancel.Click += (_, _) => flyout.Hide();
        stage.Click += (_, _) => StageConversion();
        flyout.Closed += (_, _) => FlyoutBase.SetAttachedFlyout(button, null);
        FlyoutBase.SetAttachedFlyout(button, flyout);
        flyout.ShowAt(button);
        name.Focus();
        name.SelectAll();
    }

    private void MoveDnsToRoutes(object? sender, RoutedEventArgs args)
    {
        if (!OnDnsTab || draft == null || !CanChangeDnsList || editingList == null ||
            !DnsListActions.IsVisible || !DnsToRoutes.IsVisible || CurrentDnsFields() != originalDnsFields) return;
        var issue = draft.StageDnsToRoutes(editingList.Id);
        if (issue == null) { OpenDraft(); return; }
        dnsListIssue = T(issue);
        RenderDnsActions();
    }

    private void ReturnToStaticRoutes(DnsRoutePlan plan)
    {
        showRouteTable = true;
        RouteTabs.SelectedItem = ConfiguredTab;
        Duplicates.IsChecked = false;
        Search.Text = plan.Move!.Steps[0].Route.Fields.Comment;
        if (ServiceAddress() != null) Search.Text = "";
        ShowPage("routes");
        RefreshRows();
    }
}
