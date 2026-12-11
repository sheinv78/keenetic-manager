using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public sealed record RouteGroupHeading(string Title, IReadOnlyList<SelectableRoute> Choices, string SelectLabel)
{
    public bool CanSelect => Choices.Count > 0;
}
public sealed record PlanRow(int Line, string Description, string Commands, string UndoLabel, bool IsDuplicatePreview = false);

public partial class MainWindow
{
    private RouterClient? session;
    private RouteDraft? draft;
    private RouteDraft? fileCommentPlan;
    private readonly Dictionary<int, (RouteAnalysisEntry Keep, RouteAnalysisEntry Duplicate)> duplicatePreviews = [];
    private RouteDraft? VisiblePlan => draft ?? fileCommentPlan;
    private CancellationTokenSource? applyCancellation;
    private string? planMessage;
    private string? lastCommand;
    private bool openingFile;
    private bool selectingRoutes;
    private bool markingMany;
    private readonly HashSet<StaticRoute> markedRoutes = [];

    private void InitializeRouteActions()
    {
        PlanPageButton.Click += (_, _) => ShowPage("plan");
        RouteGroup.SelectionChanged += (_, _) => RefreshRows();
        RouteOrder.SelectionChanged += (_, _) => RefreshRows();
        Descending.IsCheckedChanged += (_, _) => RefreshRows();
        ChooseRoutes.Click += (_, _) =>
        {
            if (selectingRoutes)
                ExitRouteSelection();
            else if (draft != null && connected)
            {
                selectingRoutes = true;
                RefreshRows();
            }
        };
        SelectVisible.Click += (_, _) => MarkRoutes(Routes.Items.OfType<SelectableRoute>());
        TargetExit.SelectionChanged += (_, _) => UpdateRouteButtons();
        StageRemoval.Click += (_, _) => Stage(null);
        StageMove.Click += (_, _) => { if (TargetExit.SelectedItem is string target) Stage(target); };
        NewNetwork.TextChanged += (_, _) => UpdateRouteButtons();
        StageAddition.Click += (_, _) =>
        {
            if (session == null || draft == null || applyCancellation != null || TargetExit.SelectedItem is not string target)
                return;
            if (!draft.StageAddition(NewNetwork.Text ?? "", target))
            {
                Status.Text = T("InvalidAddition");
                return;
            }
            NewNetwork.Text = "";
            OpenDraft();
        };
        ApplyPlanButton.Click += async (_, _) => await ApplyPlanAsync();
    }

    private string PageTitle(string page) => T(page switch
    {
        "router" => "Router", "configuration" => "Configuration", "plan" => "Plan", "services" => "Services",
        "vpn" => "VpnTitle", _ => "Heading"
    });

    private void TranslateRouteActions()
    {
        GroupTitle.Text = T("Group");
        SortTitle.Text = T("Sort");
        GroupNone.Content = T("None");
        GroupExit.Content = OrderExit.Content = ExitTitle.Text = T("Exit");
        GroupComment.Content = CommentTitle.Text = T("Comment");
        OrderLine.Content = T("Line");
        OrderNetwork.Content = T("Network");
        OrderPrefix.Content = T("Prefix");
        Descending.Content = T("Descending");
        StageRemoval.Content = T("StageRemoval");
        SelectVisible.Content = T("SelectVisible");
        StageMove.Content = T("StageMove");
        NewNetwork.Watermark = T("NewNetwork");
        StageAddition.Content = T("StageAddition");
        TargetExit.PlaceholderText = T("NewExit");
        ApplyPlanButton.Content = T("ApplyPlan");
        UpdatePlanView();
    }

    private void SetRouteRows(IReadOnlyList<StaticRoute>? rows)
    {
        Routes.ItemsSource = rows == null ? null : ArrangeRows(rows);
        UpdateRouteButtons();
    }

    private IReadOnlyList<object> ArrangeRows(IReadOnlyList<StaticRoute> rows)
    {
        var ordered = OrderRouteRows(rows, RouteOrder.SelectedIndex, Descending.IsChecked == true,
            row => row.Network, row => row.Fields.Exit);
        if (RouteGroup.SelectedIndex <= 0)
            return selectingRoutes ? ordered.Select(MakeSelectable).ToArray() : ordered as IReadOnlyList<StaticRoute> ?? ordered.ToArray();
        var groups = ordered.GroupBy(r => RouteGroup.SelectedIndex == 1 ? r.Fields.Exit : r.Fields.Comment);
        var result = new List<object>();
        foreach (var group in groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var label = group.Key.Length == 0 ? T("Unlabelled") : group.Key;
            var choices = selectingRoutes ? group.Select(MakeSelectable).ToArray() : [];
            result.Add(new RouteGroupHeading($"{label} · {group.Count()}", choices, T("SelectGroup")));
            if (selectingRoutes)
                result.AddRange(choices);
            else
                result.AddRange(group);
        }
        return result;
    }

    private SelectableRoute MakeSelectable(StaticRoute route) => new(route, markedRoutes.Contains(route), SetRouteMark);

    private void SetRouteMark(StaticRoute route, bool isMarked)
    {
        if (isMarked)
            markedRoutes.Add(route);
        else
            markedRoutes.Remove(route);
        if (!markingMany)
            UpdateRouteButtons();
    }

    private void MarkRoutes(IEnumerable<SelectableRoute> routes)
    {
        markingMany = true;
        try
        {
            foreach (var route in routes)
                route.IsMarked = true;
        }
        finally
        {
            markingMany = false;
            UpdateRouteButtons();
        }
    }

    private void MarkRouteGroup(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RouteGroupHeading group })
            MarkRoutes(group.Choices);
    }

    private void ExitRouteSelection()
    {
        if (!selectingRoutes)
            return;
        selectingRoutes = false;
        markedRoutes.Clear();
        RefreshRows();
    }

    private void ResetRouteSession()
    {
        ExitRouteSelection();
        ResetActiveRoutes();
        RouteTabs.SelectedIndex = 0;
        session?.Dispose();
        session = null;
        draft = null;
        fileCommentPlan = null;
        duplicatePreviews.Clear();
        TargetExit.ItemsSource = null;
        planMessage = null;
        lastCommand = null;
    }

    private void Stage(string? target)
    {
        if (session == null || draft == null || !selectingRoutes || markedRoutes.Count == 0 || applyCancellation != null)
            return;
        var selected = markedRoutes.OrderBy(r => r.Line).ToArray();
        if (!draft.Stage(selected, target))
        {
            Status.Text = T("UnsupportedSelection");
            return;
        }
        OpenDraft();
    }

    private void OpenDraft()
    {
        comparisonLanguage = null;
        planMessage = null;
        lastCommand = null;
        UpdatePlanView();
        ShowPage("plan");
    }

    private void UndoPlanRow(object? sender, RoutedEventArgs args)
    {
        if (applyCancellation == null && sender is Button { DataContext: PlanRow row })
        {
            comparisonLanguage = null;
            if (row.IsDuplicatePreview) duplicatePreviews.Remove(row.Line);
            else VisiblePlan?.Undo(row.Line);
            RenderRouteAnalysis();
            UpdatePlanView();
        }
    }

    private void UpdateRouteButtons()
    {
        var editable = draft is { Import: null } && session != null && connected && !openingFile && connectionCancellation == null;
        EditActions.IsVisible = editable;
        ChooseRoutes.Content = T(selectingRoutes ? "FinishRouteSelection" : "ChooseRoutes");
        MarkedCount.Text = string.Format(culture, T("MarkedCount"), markedRoutes.Count);
        MarkColumnHeader.IsVisible = selectingRoutes;
        SelectVisible.IsVisible = MarkedCount.IsVisible = StageRemoval.IsVisible = StageMove.IsVisible = selectingRoutes;
        SelectVisible.IsEnabled = Routes.ItemCount > 0;
        StageRemoval.IsEnabled = editable && selectingRoutes && markedRoutes.Count > 0;
        StageMove.IsEnabled = StageRemoval.IsEnabled && TargetExit.SelectedItem is string;
        StageAddition.IsEnabled = editable && TargetExit.SelectedItem is string && !string.IsNullOrWhiteSpace(NewNetwork.Text);
    }

    private void UpdatePlanView()
    {
        var plan = VisiblePlan;
        int count = (plan?.PlanCount ?? 0) + duplicatePreviews.Count;
        PlanPageButton.Content = count == 0 ? T("Plan") : $"{T("Plan")} · {count}";
        PlanTarget.IsVisible = plan != null;
        PlanTarget.Text = draft?.Address is { } address ? $"{T("Router")} · {address.GetLeftPart(UriPartial.Authority)}" :
            fileCommentPlan != null ? $"{T("FromFile")} · {fileName}" : "";
        if (draft != null)
        {
            foreach (var source in draft.Changes.Where(c => c.Sources != null).SelectMany(c => c.Sources!).Distinct())
                PlanTarget.Text += $"\n{source.Key} · SHA-256 {source.Value[..12]}…";
            foreach (var probe in draft.Changes.Where(c => c.ProbeHost != null).Select(c => (c.Target, c.ProbeHost)).Distinct())
                PlanTarget.Text += "\n" + string.Format(culture, T("VpnRecheck"), probe.Target, probe.ProbeHost);
        }
        var plannedRows = draft?.Import is { } import ? new[] { FormatImportRow(import) } : plan?.Changes.Select(change => new PlanRow(change.Route.Line,
            $"{T(change.SplitAdditions.Count > 0 ? "PlanSplit" : "Planned")} · {change.Route.Network} · {change.Route.Fields.Exit}" +
            (change.Comment == null ? "" : $" · {T("Comment")}: {change.Comment}") +
            (change.Target == null || change.Target == change.Route.Fields.Exit ? "" : $" → {change.Target}") +
            (change.Route.Fields.Comment.Length == 0 ? "" : $" · {change.Route.Fields.Comment}") +
            (change.Sources != null && !change.IsAddition && change.AddCommand != null ? $" → {change.AddCommand.Split('!')[^1]}" : ""),
            string.Join('\n', change.Steps().SelectMany(step => new[] {
                step.RemoveCommand is { } remove ? $"{T("RemoveRoute")}\n{remove}" : null,
                step.AddCommand is { } add ? $"{T("AddRoute")}\n{add}" : null
            }).OfType<string>()), T("Undo"))).ToArray();
        PlanList.ItemsSource = (plannedRows ?? []).Concat(duplicatePreviews.Values.Select(pair =>
            new PlanRow(pair.Duplicate.Line,
                $"{T("DuplicatePreviewTitle")} · {pair.Duplicate.Network} · " +
                (pair.Duplicate.Policy.Length == 0 ? T("AnalysisGlobal") : pair.Duplicate.Policy),
                string.Format(culture, T("DuplicateKeepLine"), pair.Keep.Line, pair.Keep.Command) + "\n" +
                string.Format(culture, T("DuplicateRemoveLine"), pair.Duplicate.Line, pair.Duplicate.Command),
                T("Undo"), IsDuplicatePreview: true))).ToArray();
        var result = planMessage == null ? "" : T(planMessage);
        if (lastCommand != null)
            result += $"\n{T("LastCommand")} · {lastCommand}";
        PlanSummary.Text = duplicatePreviews.Count > 0 ? T("DuplicatePreviewHint") : count > 0 && planMessage == null ? T(fileCommentPlan == null ? "SaveSummary" : "FileCommentPreview") : result.Length > 0 ? result : T("NoPlan");
        bool busy = applyCancellation != null;
        PlanList.IsEnabled = !busy;
        ApplyPlanButton.IsEnabled = duplicatePreviews.Count == 0 && count > 0 && draft != null && session != null && !busy;
        VpnPageButton.IsEnabled = ServicesPageButton.IsEnabled = RoutesPageButton.IsEnabled = RouterPageButton.IsEnabled = ConfigurationPageButton.IsEnabled = !busy;
        bool replaceable = !busy && !openingFile && (count == 0 || session == null && fileCommentPlan == null);
        OpenFile.IsEnabled = replaceable && connectionCancellation == null;
        ConnectButton.IsEnabled = FindButton.IsEnabled = replaceable && connectionCancellation == null && discoveryCancellation == null;
        DisconnectButton.IsEnabled = replaceable;
        UpdateRouteButtons();
    }

    private async Task ApplyPlanAsync()
    {
        if (session == null || draft == null || draft.PlanCount == 0 || duplicatePreviews.Count > 0 || applyCancellation != null)
            return;
        using var cancellation = new CancellationTokenSource();
        applyCancellation = cancellation;
        planMessage = "Applying";
        lastCommand = null;
        UpdatePlanView();
        string? command = null;
        try
        {
            var device = session;
            var approved = draft;
            var saved = await Task.Run(() => device.ApplyRoutesAsync(approved, step =>
            {
                command = step;
                Dispatcher.UIThread.Post(() =>
                {
                    if (applyCancellation == cancellation)
                        PlanSummary.Text = $"{T("Applying")}\n{step}";
                });
            }, cancellation.Token));
            var address = draft.Address;
            var newDraft = await Task.Run(() => new RouteDraft(address, saved));
            var loaded = newDraft.Report;
            ExitRouteSelection();
            ResetActiveRoutes();
            configurationText = saved;
            configurationVisible = false;
            ConfigurationText.Text = "";
            snapshotTime = DateTimeOffset.Now;
            report = loaded;
            repeatCount = loaded.Routes.Count(r => r.FirstOccurrence.HasValue);
            draft = newDraft;
            TargetExit.ItemsSource = draft.Interfaces;
            planMessage = "PlanApplied";
            lastCommand = null;
            if (approved.Import is { } created)
            {
                ShowPage("vpn");
                VpnTo.SelectedItem = newDraft.Tunnels.Single(t => t.Name == created.Name);
                vpnMessage = created.Enable ? "WgCreated" : "WgCreatedDown";
                vpnDetail = created.Name;
            }
        }
        catch (RouterException ex) when (ex.Kind == RouterError.TunnelUnavailable)
        {
            planMessage = "VpnUnavailable";
        }
        catch (RouterException ex)
        {
            var importedName = draft.Import?.Name;
            lastCommand = importedName != null && command != null ? $"{importedName} · {command}" : command;
            planMessage = ex.Kind == RouterError.StateMismatch && command == null ? "PlanStale" :
                command != null ? "PlanInterrupted" : "PlanPreflightFailed";
            session.Dispose();
            session = null;
            draft.Undo(0);
            connected = false;
            ResetActiveRoutes();
            if (importedName == null || ex.Kind == RouterError.AuthenticationFailed) await ForgetConnectionAsync();
            connectionMessage = planMessage;
            DisconnectButton.IsVisible = false;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Запрос отменяется при закрытии окна. Повторно команды не отправляем.
        }
        finally
        {
            applyCancellation = null;
            if (cancellation.IsCancellationRequested)
            {
                session?.Dispose();
                session = null;
            }
            Translate();
        }
    }
}
