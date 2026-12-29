using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public sealed record RouteGroupHeading(string Title, IReadOnlyList<SelectableRoute> Choices, string SelectLabel)
{
    public bool CanSelect => Choices.Count > 0;
}
public sealed record PlanRow(int Line, string Description, string Commands, string UndoLabel, bool IsDuplicatePreview = false)
{
    public bool CanUndo => UndoLabel.Length > 0;
}

public partial class MainWindow
{
    private RouterClient? session;
    private RouteDraft? draft;
    private RouteChange[]? batchPlan;
    private RouteDraft? fileCommentPlan;
    private readonly Dictionary<int, (RouteAnalysisEntry Keep, RouteAnalysisEntry Duplicate)> duplicatePreviews = [];
    private RouteDraft? VisiblePlan => draft ?? fileCommentPlan;
    private CancellationTokenSource? applyCancellation;
    private TransferProgress? transferProgress;
    private TunnelStage? removalStage;
    private readonly System.Diagnostics.Stopwatch removalElapsed = new();
    private (RouterError Reason, PlanRead? Step, int? HttpStatus, bool Saving)? interruptedTransfer;
    private string? planMessage;
    private bool interruptedWithTimer;
    private RouterError? switchFailure;
    private string? switchFailureCode;
    private SnapshotDifference? snapshotDifference;
    private (PlanRead? Step, RouterError Reason, int? HttpStatus, bool Fresh)? preflightFailure;
    private string? lastCommand;
    private bool openingFile;
    private bool selectingRoutes;
    private bool markingMany;
    private readonly HashSet<StaticRoute> markedRoutes = [];

    private void RefreshExits(ComboBox picker, CheckBox showAll)
    {
        var selected = picker.SelectedItem as string;
        var names = VisiblePlan?.GetExitChoices(showAll.IsChecked == true);
        picker.SelectedIndex = -1;
        picker.ItemsSource = names;
        if (selected != null && names?.Contains(selected) == true) picker.SelectedItem = selected;
    }

    private void RefreshExitPickers()
    {
        RefreshExits(TargetExit, ShowAllRouteExits);
        RefreshExits(ServiceExit, ShowAllServiceExits);
        SetServiceDestinations(ServiceTunnel, draft?.ServiceTunnels);
        SetServiceDestinations(ServiceProvider, draft?.ServiceProviders);
    }

    private TextBlock InterfaceItem(string name, string? caption = null)
    {
        var label = ExitLabel(name);
        var item = new TextBlock
        {
            Text = caption ?? label, MaxWidth = 276, TextWrapping = TextWrapping.Wrap,
            MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(item, label);
        return item;
    }

    private void InitializeRouteActions()
    {
        InitializeRouteGroups();
        RouteTableView.SizeChanged += (_, _) => ArrangeRouteSelection();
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
        ServiceTunnel.ItemTemplate = ServiceProvider.ItemTemplate =
            TargetExit.ItemTemplate = ServiceExit.ItemTemplate = ZoneVpn.ItemTemplate = ZoneDirect.ItemTemplate =
            DnsProvider.ItemTemplate = new FuncDataTemplate<string>((name, _) => name == null ? null : InterfaceItem(name));
        RefreshVpnItemTemplate();
        InitializePlanActions();
    }

    private void RefreshVpnItemTemplate()
    {
        VpnFrom.ItemTemplate = VpnTo.ItemTemplate =
            new FuncDataTemplate<WireGuardTunnel>((tunnel, _) =>
            {
                if (tunnel == null) return null;
                var name = InterfaceItem(tunnel.Name, tunnel.ChoiceLabel);
                var dot = new Avalonia.Controls.Shapes.Ellipse
                {
                    Width = 9, Height = 9, Margin = new(0, 0, 8, 0)
                };
                VpnTunnelCard.SetStateColor(dot, TunnelDisplay(tunnel).Color);
                Grid.SetColumn(name, 1);
                return new Grid { ColumnDefinitions = new("Auto,*"), Children = { dot, name } };
            });
    }

    private void InitializePlanActions()
    {
        ShowAllRouteExits.IsCheckedChanged += (_, _) => RefreshExits(TargetExit, ShowAllRouteExits);
        ShowAllServiceExits.IsCheckedChanged += (_, _) => RefreshExits(ServiceExit, ShowAllServiceExits);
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
        CheckPlanButton.Click += async (_, _) => await CheckPlanAsync();
        RouterCheckPlan.Click += async (_, _) => await CheckPlanAsync();
        JournalOpen.Click += (_, _) => ShowPage("plan");
        JournalRefresh.Click += async (_, _) =>
        {
            if (!JournalRefresh.IsEffectivelyVisible || !JournalRefresh.IsEnabled || !RefreshRouter.IsEnabled) return;
            ShowPage("router");
            await RefreshRouterAsync();
        };
        JournalResumeChoice.IsCheckedChanged += (_, _) =>
        {
            if (journalReview?.Resume != null && displayedReview == journalReview) UpdatePlanView();
        };
        PlanReconnect.Click += (_, _) => ShowPage("router");
        JournalConfirm.Click += async (_, _) => await ConfirmJournalAsync();
        CancelTransferButton.Click += (_, _) =>
        {
            if (applyCancellation != null || draft?.Transfer == null) return;
            draft.Undo(0);
            planMessage = null;
            UpdatePlanView();
            ShowPage("vpn");
        };
        CancelCleanupButton.Click += (_, _) =>
        {
            if (applyCancellation != null || draft?.Cleanup == null) return;
            draft.CancelCleanup();
            UpdatePlanView();
        };
    }

    private string PageTitle(string page) => T(page switch
    {
        "plan" when connected && journalReview?.Confirmation != null => "JournalCommitTitle",
        "plan" when connected && journalReview?.Commands != null => "JournalTitle",
        "services" => HasRouterSession ? "Services" : "OfflineServices",
        "resolver" => HasRouterSession ? "ResolverTitle" : "OfflineResolver",
        "router" => "Router", "configuration" => "Configuration", "plan" => "Plan",
        "vpn" => "VpnTitle", "zones" => "Zones", "updates" => "Updates", _ => "Heading"
    });

    private static void SetRouteOptions(ComboBox picker, string[] options, int defaultIndex = 0)
    {
        if (picker.ItemsSource is string[] current && current.SequenceEqual(options)) return;
        int selected = picker.SelectedIndex;
        picker.ItemsSource = options;
        picker.SelectedIndex = selected < 0 ? defaultIndex : selected;
    }

    private void TranslateRouteActions()
    {
        GroupTitle.Text = T("Group");
        CloseAfterPlanText.Text = T("CloseAfterPlan");
        KeepWindowOpen.Content = T("KeepWindowOpen");
        PlanReconnect.Content = T("PlanReconnect");
        SortTitle.Text = T("Sort");
        ExitTitle.Text = T("Exit");
        CommentTitle.Text = T("Comment");
        SetRouteOptions(RouteGroup, [T("None"), T("Exit"), T("Comment"), T("ServiceGroup")], GroupByService);
        SetRouteOptions(RouteOrder, [T("Line"), T("Network"), T("Prefix"), T("Exit")]);
        Descending.Content = T("Descending");
        ToolTip.SetTip(StageRemoval, T("StageRemoval"));
        ToolTip.SetTip(StageMove, T("StageMove"));
        ToolTip.SetTip(SelectVisible, T("SelectVisible"));
        ToolTip.SetTip(RouteExclusivity, T("ExclusiveHint"));
        SelectedToDns.Content = T("RoutesToDns");
        NewNetwork.Watermark = T("NewNetwork");
        StageAddition.Content = T("StageAddition");
        ShowAllServiceExits.Content = T("ShowAllInterfaces");
        TargetExit.PlaceholderText = T("NewExit");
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
            row => row.Network, row => row.Fields.DisplayExit);
        if (RouteGroup.SelectedIndex <= 0)
            return selectingRoutes ? ordered.Select(MakeSelectable).ToArray() : ordered as IReadOnlyList<StaticRoute> ?? ordered.ToArray();
        var query = ServiceAddress() == null ? Search.Text?.Trim() ?? "" : "";
        var groups = RouteGroup.SelectedIndex == GroupByService
            ? ordered.SelectMany(route => ServiceGroups(route).Select(key => (key, route)))
                .Where(item => query.Length == 0 || item.key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    item.route.Network.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    RouterText.MatchesSearch(item.route.Parameters, query))
                .GroupBy(item => item.key, item => item.route)
            : ordered.GroupBy(r => RouteGroup.SelectedIndex == 1 ? r.Fields.Exit : r.Fields.Comment);
        // Общая сеть встречается в нескольких группах, отметка у неё одна.
        var shared = new Dictionary<int, SelectableRoute>();
        var result = new List<object>();
        foreach (var group in groups.OrderBy(g => RouterText.ForDisplay(g.Key), StringComparer.OrdinalIgnoreCase))
        {
            var label = group.Key.Length == 0 ? T("Unlabelled") : RouterText.ForDisplay(group.Key);
            var choices = selectingRoutes ? group.Select(route =>
            {
                if (!shared.TryGetValue(route.Line, out var choice)) shared[route.Line] = choice = MakeSelectable(route);
                return choice;
            }).ToArray() : [];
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
        ResetMaintenance();
        previousTunnel = null;
        planOrigin = null;
        analysisOrigin = null;
        CancelGroupDestination();
        showRouteTable = false;
        GroupSearch.Text = "";
        editingConnection = false;
        sessionUsername = null;
        sessionCachePath = null;
        journalReview = null;
        offlineCachePath = null;
        ExitRouteSelection();
        ResetActiveRoutes();
        RouteTabs.SelectedIndex = 0;
        session?.Dispose();
        session = null;
        draft = null;
        fileCommentPlan = null;
        configurationText = null;
        duplicatePreviews.Clear();
        ShowAllRouteExits.IsChecked = ShowAllServiceExits.IsChecked = false;
        RefreshExitPickers();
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
        if (currentPage != "plan") planOrigin = currentPage;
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
            bool returnToVpn = !row.IsDuplicatePreview && row.Line == 0 &&
                (draft?.Import != null || draft?.DiscardImport != null || draft?.Removal != null ||
                 draft?.TunnelState != null || draft?.Rename != null);
            var dns = !row.IsDuplicatePreview && row.Line == 0 ? draft?.DnsRoutes : null;
            var service = dns == null ? null : draft?.DnsServiceName;
            comparisonLanguage = null;
            if (row.IsDuplicatePreview) duplicatePreviews.Remove(row.Line);
            else VisiblePlan?.Undo(row.Line);
            RenderRouteAnalysis();
            UpdatePlanView();
            if (returnToVpn) ShowPage("vpn");
            if (service != null) ReturnToService(service, false);
            else if (dns != null)
            {
                if (dns.Move is { ToDns: true } move)
                {
                    RouteTabs.SelectedItem = ConfiguredTab;
                    if (showRouteTable)
                    {
                        selectingRoutes = true;
                        markedRoutes.UnionWith(move.Steps.Select(step => step.Route));
                        RefreshRows();
                    }
                }
                else RouteTabs.SelectedItem = DnsRoutesTab;
                ShowPage("routes");
            }
        }
    }

    private void ArrangeRouteSelection()
    {
        var compact = RouteTableView.Bounds.Width < 720 || RouteTableView.Bounds.Height < 460;
        var shortLabels = selectingRoutes && compact;
        RouteTableInfo.IsVisible = !shortLabels;
        NewNetwork.IsVisible = StageAddition.IsVisible = !selectingRoutes;
        ChooseRoutes.Content = T(!selectingRoutes ? "ChooseRoutes" : shortLabels ? "SelectionDone" : "FinishRouteSelection");
        MarkedCount.Text = shortLabels ? $"{T("ServiceRule")} · {markedRoutes.Count}" :
            string.Format(culture, T("MarkedCount"), markedRoutes.Count);
        SelectVisible.Content = T(shortLabels ? "SelectionVisible" : "SelectVisible");
        RouteExclusivity.Content = T(shortLabels ? "ExclusiveShort" : "ExclusiveRoutes");
        StageRemoval.Content = T(shortLabels ? "SelectionDelete" : "StageRemoval");
        StageMove.Content = T(shortLabels ? "SelectionMove" : "StageMove");
        ShowAllRouteExits.Content = T(shortLabels ? "SelectionAllExits" : "ShowAllInterfaces");
    }

    private void UpdateRouteButtons()
    {
        var editable = draft is { HasExclusivePlan: false } && session != null && connected && !JournalBlocked &&
            !openingFile && connectionCancellation == null;
        UpdateGroupActions();
        EditActions.IsVisible = editable && !GroupView.IsVisible;
        ArrangeRouteSelection();
        MarkColumnHeader.IsVisible = selectingRoutes;
        SelectVisible.IsVisible = MarkedCount.IsVisible = StageRemoval.IsVisible = StageMove.IsVisible = selectingRoutes;
        SelectVisible.IsEnabled = Routes.ItemCount > 0;
        StageRemoval.IsEnabled = editable && selectingRoutes && markedRoutes.Count > 0;
        RouteExclusivity.IsVisible = selectingRoutes;
        RouteExclusivity.IsEnabled = CanChangeExclusivity;
        SelectedToDns.IsVisible = selectingRoutes;
        SelectedToDns.IsEnabled = StageRemoval.IsEnabled && CanChangeDnsList;
        StageMove.IsEnabled = StageRemoval.IsEnabled && TargetExit.SelectedItem is string;
        StageAddition.IsEnabled = editable && TargetExit.SelectedItem is string && !string.IsNullOrWhiteSpace(NewNetwork.Text);
    }

    private PlanRow FormatMergeRow(RouteMerge merge, IReadOnlyList<RouteChange> steps)
    {
        var description = string.Format(culture, T("MergePlan"), merge.Sources.Count, merge.Network, merge.Sources[0].Fields.DisplayExit);
        var commands = steps[0].AddCommand + "\n" + T("VerifyMerge") + "\n" +
            string.Join('\n', steps.Skip(1).Select(step => step.RemoveCommand));
        return new PlanRow(0, description, commands, T("Undo"));
    }

    private ServiceRebuild? impactPlan;
    private RockBlackCatalog? impactCatalog;
    private string[] affectedServices = [];

    private PlanRow FormatServiceRebuild(ServiceRebuild plan)
    {
        var title = string.Format(culture, T("ServiceRebuild"), plan.Target, plan.Before, plan.After);
        if (plan.VerifiedIntervals > 0)
            title = OptimizationCounts(plan);
        if (plan.UpdatedService != null)
            title = $"{ServiceProfile.DisplayLabel(plan.UpdatedService)} → {ExitLabel(plan.Target)} · " +
                string.Format(culture, T("ServicePlanCount"), plan.Steps.Count);
        if (plan.GroupName != null)
        {
            var destination = ExitLabel(plan.Target);
            if (draft?.ServiceProviders.Contains(plan.Target) == true) destination = T("RouteDirect") + " · " + destination;
            title = $"{plan.GroupName} → {destination} · " + string.Format(culture, T("ServicePlanCount"), plan.Steps.Count);
        }
        if (plan.GroupName == null && plan.Selections.Count > 0)
        {
            title = string.Join("\n", plan.Selections.Select(s =>
                $"{ServiceProfile.DisplayLabel(s.Name)} → " +
                (s.Assignment is { } a ? ExitLabel(a.Exit) : T("RouteAutomatic"))));
            title += "\n" + string.Format(culture, T("ServicePlanCount"), plan.Steps.Count);
        }
        else if (plan.DisabledService != null) title += " · " + T("DisableService") + " " + ServiceProfile.DisplayLabel(plan.DisabledService);
        var lines = new List<string>();
        if (plan.GroupName == null && plan.Selections.Count > 0)
        {
            var addresses = plan.ChangedNetworks.Sum(n => 1L << (32 - n.PrefixLength));
            title += "\n" + string.Format(culture, T("ServiceChangedAddresses"), addresses);
            if (impactPlan != plan || impactCatalog != catalog)
            {
                impactPlan = plan;
                impactCatalog = catalog;
                var selected = plan.Selections.Select(s => s.Name).ToHashSet();
                affectedServices = catalogProfiles.Values.Where(p => !selected.Contains(p.Name) &&
                    plan.ChangedNetworks.Any(n => p.CoveredAddresses(n) > 0)).Select(p => p.DisplayName).ToArray();
            }
            if (affectedServices.Length > 0)
            {
                var shared = string.Format(culture, T("ServiceAffected"), affectedServices.Length);
                title += "\n" + shared + " · " + string.Join(", ", affectedServices.Take(3)) +
                    (affectedServices.Length > 3 ? "…" : "");
                if (affectedServices.Length > 3) lines.Add(shared + "\n" + string.Join(", ", affectedServices) + "\n");
            }
        }
        foreach (var step in plan.Steps)
        {
            if (step.RemoveCommand is { } remove) lines.Add(remove);
            if (step.AddCommand is not { } add) continue;
            lines.Add(add);
            var result = step.Result!;
            lines.AddRange(ServiceOwnership.Read(result).Select(part =>
                $"    {ServiceProfile.DisplayLabel(part.Owner)} · {part.Network}"));
        }
        return new PlanRow(0, title, string.Join('\n', lines), T("Undo"));
    }

    private PlanRow FormatCleanupRow(CleanupItem item)
    {
        var label = string.Format(culture, T("CleanupItem"), item.Route.Line, item.Route.Network,
            item.RemainingParent.Network, item.RemainingParent.Line);
        var path = string.Format(culture, T("CleanupPath"), item.Path.DisplayExit,
            item.Path.Gateway.Length == 0 ? "—" : item.Path.DisplayGateway, item.Path.Metric);
        if (item.RemainingParent.Fields.Comment.Length != 0) path += " · " + item.RemainingParent.Fields.DisplayComment;
        return new PlanRow(item.Route.Line, label, $"{path}\nno ip route {item.Route.Network} {item.Route.Fields.Exit}", T("Undo"));
    }

    private void UpdatePlanView()
    {
        var plan = VisiblePlan;
        if (plan?.Rebuild == null)
        {
            impactPlan = null;
            impactCatalog = null;
            affectedServices = [];
        }
        int count = (plan?.PlanCount ?? 0) + duplicatePreviews.Count;
        if (count == 0 && planMessage is "PlanSavedChanged" or "PlanUnsavedChanges" or "PlanInitialDifference" or "PlanPreflightFailed" or
            "WgDuplicateAtApply" or "PlanStale" or "CleanupStale" or "PlanSnapshotMatches")
            planMessage = null;
        if (planMessage is not ("PlanSavedChanged" or "PlanUnsavedChanges" or "PlanInitialDifference" or "WgVerificationFailed"))
            snapshotDifference = null;
        RenderSnapshotGroups();
        PlanPageButton.Content = count == 0 ? T("Plan") : $"{T("Plan")} · {count}";
        PlanTarget.IsVisible = plan != null;
        PlanTarget.Text = draft?.Address is { } address ? $"{activeRouter?.Name ?? T("Router")} · {address.GetLeftPart(UriPartial.Authority)}" :
            fileCommentPlan != null ? $"{T("FromFile")} · {fileName}" : "";
        if (draft != null)
        {
            if (draft.Rebuild == null)
                foreach (var source in draft.Changes.Where(c => c.Sources != null).SelectMany(c => c.Sources!).Distinct())
                    PlanTarget.Text += $"\n{source.Key} · SHA-256 {source.Value[..12]}…";
            if (draft.Transfer is { } transfer)
            {
                PlanTarget.Text += "\n" + string.Format(culture, T("VpnTransferPlan"), ExitLabel(transfer.Source),
                    ExitLabel(transfer.Target), draft.PlanCount);
                if (transfer.ReplaceStartup)
                    PlanTarget.Text += "\n" + T("VpnFileStage") + " · " +
                        string.Format(culture, T("VpnRouteTypes"), draft.Changes.Count, transfer.Dns.Count);
                else if (transfer.Dns.Count != 0)
                    PlanTarget.Text += "\n" + string.Format(culture, T("VpnRouteTypes"), draft.Changes.Count, transfer.Dns.Count)
                        + ". " + T(draft.Changes.Count == 0 ? "VpnDnsOnlyNotice" : "VpnDnsNotice");
                if (!transfer.ReplaceStartup && transfer.BatchSize is null)
                    PlanTarget.Text += "\n" + T("VpnBatchAllPlan");
                else if (!transfer.ReplaceStartup && transfer.BatchSize == TunnelTransfer.DefaultBatchSize)
                    PlanTarget.Text += "\n" + T("VpnTransferChecks");
                else if (!transfer.ReplaceStartup && transfer.BatchSize is int size && size > 1)
                    PlanTarget.Text += "\n" + string.Format(culture, T("VpnBatchPlan"),
                        (draft.Changes.Count + size - 1) / size, size);
                if (transfer.ProbeHost is { } host)
                    PlanTarget.Text += "\n" + string.Format(culture, T("VpnRecheck"), ExitLabel(transfer.Target), host);
                if (transfer.TemporaryRoute is { } route)
                    PlanTarget.Text += "\n" + string.Format(culture, T("VpnTemporaryPlan"), route.Network, route.Fields.Exit);
            }
            if (removalStage == null && draft.Transfer?.ReplaceStartup != true &&
                draft.Protection is TransferProtection.Temporary or TransferProtection.Existing)
                PlanTarget.Text += "\n" + T(draft.Protection == TransferProtection.Temporary
                    ? "VpnTemporaryTimer" : "VpnExistingTimer");
            if (CanPrepareClient && maintenanceStatus != "ClientSaving")
                PlanTarget.Text += "\n" + T("ClientPlanNotice");
            else if (ClientOnlyChange && draft.PlanCount > 0 && !JournalBlocked && session?.SupportsClientSave == false)
                PlanTarget.Text += "\n" + T("ClientConnectionHint");
        }
        var plannedRows = draft?.Resolver != null ? new[] { new PlanRow(0,
            draft.ReturningDns ? T(draft.AllowingProviderDns ? "DnsAllowProvider" : "DnsRestore") :
                $"{T("ResolverTitle")} · {string.Join(", ", draft.ResolverLabels)}",
            T("ResolverPrevious") + " · " + string.Join(", ", draft.PreviousResolvers) + "\n" +
            string.Join("\n", draft.ResolverCommands) + "\n" +
            T(draft.ReturningDns ? "DnsReturnWarning" : draft.SecureDnsOnly ? "ResolverStrictWarning" : "ResolverWarning"), T("Undo")) } :
            draft?.Zone is { } zone ? new[] { FormatZone(zone) } :
            draft?.DnsRoutes is { } dnsRoutes ? new[] { FormatDnsList(dnsRoutes) } :
            draft?.Rebuild is { } rebuild ? new[] { FormatServiceRebuild(rebuild) } :
            draft?.Cleanup is { } cleanup ? cleanup.Items.Select(FormatCleanupRow).ToArray() :
            draft?.Merge is { } merge ? new[] { FormatMergeRow(merge, draft.MergeSteps) } :
            draft?.TunnelState is { } toggle ? new[] { FormatTunnelState(toggle) } :
            draft?.Rename is { } rename ? new[] { FormatTunnelRename(rename) } :
            draft?.Removal is { } removal ? new[] { new PlanRow(0,
                $"{T("VpnConfirmDelete")} · {removal.Tunnel.Label}",
                $"{removal.Preview}\n{T("WgSave")}\nsystem configuration save", T("WgKeepTunnel")) } :
            draft?.DiscardImport is { } cancel ? new[] { new PlanRow(0,
                $"{T("WgCancelImport")} · {cancel.Label}", cancel.RemoveCommand, T("WgKeepTunnel")) } :
            draft?.Import is { } import ? new[] { FormatImportRow(import) } : plan?.Changes.Select(change => new PlanRow(change.Route.Line,
            $"{T(change.SplitAdditions.Count > 0 ? "PlanSplit" : "Planned")} · {change.Route.Network} · {change.Route.Fields.DisplayExit}" +
            (change.ExcludedHost == null ? "" : $" · {T("HostExcluded")} {change.ExcludedHost}") +
            (change.Target == null || change.Target == change.Route.Fields.Exit ? "" : $" → {change.Target}") +
            (change.SetExclusive is bool enable ? " · " + T(enable ? "ExclusiveOn" : "ExclusiveOff") : "") +
            (change.Route.Fields.Comment.Length == 0 ? "" : $" · {change.Route.Fields.DisplayComment}") +
            (change.IsCommentOnly ? $" · {T("Comment")} → {change.AddCommand!.Split('!')[^1]}" : "") +
            (change.Sources != null && !change.IsAddition && change.AddCommand != null ? $" → {change.AddCommand.Split('!')[^1]}" : ""),
            plan.Transfer?.ReplaceStartup == true ? change.AddCommand! :
            plan.IsTunnelTransfer ? string.Join('\n', change.AddCommand, change.RemoveCommand) :
            change.SetExclusive.HasValue ? string.Join('\n', change.RemoveCommand, change.AddCommand) :
            string.Join('\n', change.Steps().SelectMany(step => new[] {
                step.RemoveCommand is { } remove ? $"{T("RemoveRoute")}\n{remove}" : null,
                step.AddCommand is { } add ? $"{T("AddRoute")}\n{add}" : null
            }).OfType<string>()), plan.IsTunnelTransfer ? "" : T("Undo"))).ToArray();
        if (draft?.Transfer is { Dns.Count: > 0 } migration)
            plannedRows = [.. plannedRows ?? [], .. migration.Dns.Select(change => new PlanRow(0,
                $"DNS · {change.Name} · {change.Before.Interface} → {change.After.Interface}",
                migration.ReplaceStartup ? change.Add.Command : $"{change.Remove.Command}\n{change.Add.Command}", ""))];
        PlanList.ItemsSource = (plannedRows ?? []).Concat(duplicatePreviews.Values.Select(pair =>
            new PlanRow(pair.Duplicate.Line,
                $"{T("DuplicatePreviewTitle")} · {pair.Duplicate.Network} · " +
                (pair.Duplicate.Policy.Length == 0 ? T("AnalysisGlobal") : pair.Duplicate.Policy),
                string.Format(culture, T("DuplicateKeepLine"), pair.Keep.Line, pair.Keep.Command) + "\n" +
                string.Format(culture, T("DuplicateRemoveLine"), pair.Duplicate.Line, pair.Duplicate.Command),
                T("Undo"), IsDuplicatePreview: true))).ToArray();
        var preparing = transferProgress?.Preparing;
        var result = planMessage switch
        {
            null => "",
            "PlanSnapshotMatches" when CanPrepareClient => T("ClientPlanChecked"),
            "Applying" when removalStage != null => T("VpnRemoveStage" + removalStage),
            "PlanInterrupted" when preparing != null => T("VpnGuardInterrupted"),
            "PlanInterrupted" when interruptedTransfer is { Saving: true } => T("VpnTransferSavePending"),
            "VpnRestored" when preparing is ProtectionStep.CheckTimer or ProtectionStep.CheckOriginal => T("VpnGuardCountdownStopped"),
            "VpnRestored" when preparing != null => T("VpnGuardRestored"),
            "VpnRestored" when draft?.Transfer is { Protection: not TransferProtection.None } => T("RemoteRestored"),
            "ResolverRestored" => DnsRollbackMessage(),
            _ => T(planMessage)
        };
        if (planMessage == "PlanPreflightFailed" && preflightFailure is { } problem)
        {
            var detail = new List<string>();
            if (problem.Fresh) detail.Add(T("PlanNewConnection"));
            if (problem.Step is { } step) detail.Add(PlanReadTitle(step));
            if (problem.HttpStatus is int code) detail.Add($"HTTP {code}");
            detail.Add(T(problem.Reason switch
            {
                RouterError.Timeout => "TimeoutError",
                RouterError.NameResolutionFailed => "RouterDnsError",
                RouterError.Unreachable => "NetworkError",
                RouterError.CertificateError => remoteSession ? "RemoteCertificate" : "CertificateError",
                RouterError.AuthenticationFailed => "SessionExpired",
                RouterError.AccessDenied when problem.Step == PlanRead.Routes => "ActiveAccessDenied",
                RouterError.AccessDenied => "PlanReadDenied",
                RouterError.FailSafeUnavailable => "FailSafeUnavailable",
                RouterError.FailSafePending => "FailSafePending",
                RouterError.TunnelUnavailable => "VpnTransferUnavailable",
                RouterError.RemoteCheckFailed => "RemoteCheckFailed",
                _ => "PlanReadInvalid"
            }));
            result += "\n" + string.Join(" · ", detail);
        }
        if (planMessage == "PlanSnapshotMatches" && remoteSession && draft?.Transfer != null && draft.Changes.Count > 0)
            result += "\n" + T("PlanTransferChecked");
        if (planMessage is "VpnRestored" or "PlanInterrupted" && preparing is { } stage)
            result += "\n" + T(stage switch
            {
                ProtectionStep.Access => "VpnGuardAccess",
                ProtectionStep.Enable => "VpnGuardEnable",
                ProtectionStep.CheckMode => "VpnGuardCheckMode",
                ProtectionStep.Start => "VpnGuardStart",
                ProtectionStep.CheckOriginal => "VpnGuardCheckOriginal",
                _ => transferProgress?.TimerIssue switch
                {
                    FailSafeIssue.Blocked => "VpnGuardBlocked",
                    FailSafeIssue.Rollback => "VpnGuardRollback",
                    FailSafeIssue.Disabled => "VpnGuardDisabled",
                    FailSafeIssue.UnexpectedInterval => "VpnGuardInterval",
                    _ when transferProgress?.Failure == RouterError.Timeout => "VpnGuardWaitTimeout",
                    _ => "VpnGuardCheckTimer"
                }
            });
        if (planMessage is "VpnRestored" or "PlanInterrupted" && transferProgress?.FailedBatch is { } batch)
            result += "\n" + string.Format(culture, T(batch.Adding ? "VpnAddBatchFailure" : "VpnRemoveBatchFailure"),
                batch.Number, batch.Count, batch.Verified);
        if (planMessage is "VpnRestored" or "PlanInterrupted" && transferProgress is { Failure: { } failure } stopped &&
            !(preparing == ProtectionStep.CheckTimer && failure is RouterError.FailSafeUnavailable or RouterError.Timeout))
            result += "\n" + (stopped.FailedCommand is { } failed ? FormatTransferFailure(failed) :
                TransferErrorText(failure, stopped.FailedRead, stopped.HttpStatus, preparing != null));
        if (planMessage == "PlanInterrupted" && interruptedTransfer is { } interruption)
        {
            var detail = TransferErrorText(interruption.Reason, interruption.Step, interruption.HttpStatus);
            result += "\n" + (transferProgress?.Failure != null ? T("VpnRecoveryUnconfirmed") + " · " : "") + detail;
        }
        if (planMessage is "VpnRestored" or "PlanInterrupted" && transferProgress?.FailedDnsList is { } failedList)
            result += "\n" + string.Format(culture, T("VpnDnsFailed"), failedList);
        else if (planMessage == "VpnRestored" && preparing == null && draft?.Transfer?.Batched == true &&
            transferProgress?.FailedCommand is not { Count: 1 } &&
            transferProgress?.Failure is RouterError.CommandFailed or RouterError.UnsupportedProtocol or RouterError.InvalidResponse or RouterError.Timeout)
            result += "\n" + T("VpnBatchRetry");
        if (planMessage == "WgVerificationFailed" && snapshotDifference != null)
            result += $"\n{T("WgOutsideTunnel")} · {lastCommand}";
        else if (lastCommand != null)
            result += $"\n{T(planMessage == "WgVerificationFailed" ? "WgCheckSetting" : "LastCommand")} · {lastCommand}";
        if (snapshotDifference != null) result += "\n" + FormatSnapshotDifference(snapshotDifference);
        bool showSummary = planMessage is null or "PlanSnapshotMatches";
        if (planMessage == "PlanInterrupted" && interruptedWithTimer)
            result += "\n" + T(preparing is ProtectionStep.Enable or ProtectionStep.CheckMode
                ? "VpnGuardBeforeStart" : "RemoteInterrupted");
        if (planMessage is "VpnSwitchUnconfirmed" or "PlanInterrupted" && switchFailure is { } reason)
        {
            result += "\n" + T(reason switch
            {
                RouterError.Timeout => "TimeoutError",
                RouterError.Unreachable => "NetworkError",
                RouterError.NameResolutionFailed => "RouterDnsError",
                RouterError.CertificateError => remoteSession ? "RemoteCertificate" : "CertificateError",
                RouterError.AuthenticationFailed => "SessionExpired",
                RouterError.AccessDenied => "PermissionError",
                RouterError.StateMismatch => "VpnSwitchMismatch",
                RouterError.CommandFailed => "VpnCommandError",
                _ => "RouterError"
            });
            if (switchFailureCode != null)
                result += " · " + string.Format(culture, T("VpnRouterCode"), switchFailureCode);
        }
        PlanSummary.Text = duplicatePreviews.Count > 0 ? T("DuplicatePreviewHint") : count > 0 && showSummary ? T(fileCommentPlan == null ? "SaveSummary" : "FileCommentPreview") : result.Length > 0 ? result : T("NoPlan");
        if (draft?.ReturningDns == true && showSummary) PlanSummary.Text = T("DnsReturnWarning");
        if (draft?.Transfer is { Protection: not TransferProtection.None } remoteTransfer && showSummary)
            PlanSummary.Text = remoteTransfer.ReplaceStartup ? T("VpnFileRisk") + "\n" + BackupExplanation() : T("VpnRemoteConfirm");
        if (draft?.DnsRoutes is { } dns && showSummary)
        {
            PlanSummary.Text = T(dns.Move == null ? "DnsListPlan" : "DnsMoveSummary");
            if (dns.Before?.Route is { } from && dns.After?.Route is { } to && from.Interface != to.Interface)
                PlanSummary.Text += "\n" + T("DnsListSwitch");
        }
        if (draft?.DiscardImport is { } discard && showSummary)
            PlanSummary.Text = string.Format(culture, T("WgCancelSummary"), discard.Label);
        if (draft?.Removal is { } deletion && showSummary)
        {
            PlanSummary.Text = string.Format(culture, T(deletion.Disable == null ? "VpnDeleteWarning" : "VpnDeleteEnabled"),
                deletion.Tunnel.Label);
            if (deletion.PolicyExclusions > 0)
                PlanSummary.Text += "\n" + string.Format(culture, T("VpnDeleteExclusions"), deletion.PolicyExclusions);
            if (remoteSession) PlanSummary.Text += "\n" + T("VpnRemoveRemote");
        }
        if (draft?.Rebuild != null && showSummary && duplicatePreviews.Count == 0)
            PlanSummary.Text = (draft.DnsRoutes == null ? "" : PlanSummary.Text + "\n") +
                (draft.Rebuild.VerifiedIntervals > 0 ? OptimizationHintFor(draft.Rebuild) : T("ServiceRebuildHint"));
        if (draft?.Cleanup is { } simulation && showSummary)
            PlanSummary.Text += "\n" + string.Format(culture, T("CleanupSummary"), draft.Report.Routes.Count,
                draft.Report.Routes.Count - simulation.Items.Count, simulation.Intervals);
        if (draft?.Changes.Any(change => change.IsCommentOnly) == true)
            PlanSummary.Text += "\n" + T("CommentReplaceWarning");
        var exclusiveCount = draft?.Changes.Count(change => change.SetExclusive.HasValue) ?? 0;
        if (exclusiveCount > 0 && showSummary)
            PlanSummary.Text += "\n" + string.Format(culture, T("ExclusivePlan"), exclusiveCount);
        if (planMessage == "PlanSnapshotMatches" && duplicatePreviews.Count == 0)
            PlanSummary.Text = result + "\n" + PlanSummary.Text;
        bool busy = applyCancellation != null || Observing;
        AddServiceToPlan.IsVisible = PendingServices.Count > 0 && draft?.DnsRoutes == null && connected && session != null;
        AddServiceToPlan.IsEnabled = !busy;
        AddServiceToPlan.Content = T("AddServiceToPlan");
        CancelCleanupButton.IsVisible = draft?.Cleanup != null;
        CancelCleanupButton.Content = T("CancelCleanup");
        CancelCleanupButton.IsEnabled = !busy;
        CancelTransferButton.IsVisible = draft?.Transfer != null;
        CancelTransferButton.Content = T("VpnCancelTransfer");
        CancelTransferButton.IsEnabled = !busy;
        CancelExclusivity.IsVisible = exclusiveCount > 1;
        CancelExclusivity.Content = T("CancelExclusivity");
        CancelExclusivity.IsEnabled = !busy;
        RenderBackButton();
        PlanList.IsEnabled = !busy;
        RenderNavigation();
        RenderJournal(busy, count);
        PlanReconnect.IsVisible = !connected && planMessage == "PlanInterrupted";
        DeletePreviousTunnel.IsVisible = connected && !JournalBlocked && count == 0 && previousTunnel != null &&
            draft?.Tunnels.Contains(previousTunnel) == true;
        DeletePreviousTunnel.IsEnabled = CanStartVpnPlan;
        DeletePreviousTunnel.Content = string.Format(culture, T("VpnDeletePrevious"), previousTunnel?.ChoiceLabel);
        ApplyPlanButton.IsVisible = !JournalConfirm.IsVisible && !PlanReconnect.IsVisible && !DeletePreviousTunnel.IsVisible;
        if (connected && draft is { CanBatchRoutes: true } candidate && duplicatePreviews.Count == 0)
        {
            // Обновление представления сохраняет ручной выбор до изменения состава плана.
            if (batchPlan == null || !candidate.Changes.SequenceEqual(batchPlan))
            {
                batchPlan = [.. candidate.Changes];
                RouteBatch.IsChecked = true;
            }
        }
        else
        {
            batchPlan = null;
            RouteBatch.IsChecked = false;
        }
        RouteBatch.IsVisible = batchPlan != null;
        RouteBatch.IsEnabled = !busy;
        RouteBatch.Content = string.Format(culture, T("RouteBatch"), draft?.RoutesPerRequest ?? TunnelTransfer.DefaultBatchSize);
        ApplyPlanButton.Content = T(draft?.Transfer?.ReplaceStartup == true ? "VpnFileConfirm" :
            draft?.DiscardImport != null ? "WgConfirmCancel" :
            draft?.Removal != null ? "VpnConfirmDelete" : "ApplyPlan");
        ApplyPlanButton.IsEnabled = CanApplyPlan && connected && duplicatePreviews.Count == 0 && draft != null && count > 0 && session != null && !busy && !recoveryPending;
        RouterCheckPlan.Content = CheckPlanButton.Content = T("CheckPlanSnapshot");
        RouterCheckPlan.IsVisible = CheckPlanButton.IsVisible = connected && draft is { PlanCount: > 0, PendingImport: null }
            && duplicatePreviews.Count == 0 && (CanApplyPlan || CheckingClientSave) && !recoveryPending;
        RouterCheckPlan.IsEnabled = CheckPlanButton.IsEnabled = CheckPlanButton.IsVisible &&
            (ApplyPlanButton.IsEnabled || CheckingClientSave && !busy) && connectionCancellation == null;
        if (draft?.InitialDifference != null && !CanPrepareClient) ApplyPlanButton.IsEnabled = false;
        RefreshRouter.IsVisible = !RouterCheckPlan.IsVisible;
        bool replaceable = !busy && !openingFile && (count == 0 || VisiblePlan == null);
        OpenFile.IsEnabled = replaceable && connectionCancellation == null;
        bool canConnect = replaceable && !profileBusy && connectionCancellation == null && discoveryCancellation == null;
        SaveRouter.IsEnabled = canConnect && !profileReadError;
        RouterEditor.IsEnabled = SaveRouter.IsEnabled || editingProfile && !profileBusy && discoveryCancellation == null;
        RouterPicker.IsEnabled = AddRouter.IsEnabled = SaveRouter.IsEnabled && !editingProfile;
        ManualRouter.IsEnabled = canConnect;
        RemoteMode.IsEnabled = RemoteHistory.IsEnabled = canConnect;
        ConnectButton.IsEnabled = canConnect || PlanAwaitingLogin != null && !busy && connectionCancellation == null;
        FindButton.IsEnabled = canConnect && !IsRemote;
        SwitchRouter.IsEnabled = RefreshRouter.IsEnabled = canConnect;
        SnapshotRefresh.IsEnabled = RefreshRouter.IsEnabled && count == 0 && !editingConnection && !editingProfile;
        DisconnectButton.IsEnabled = canConnect;
        SessionPlanHint.IsVisible = connected && count > 0;
        SessionPlanHint.Text = T(RouterCheckPlan.IsVisible ? "CheckPlanHint" : "ServicePendingPlan");
        RenderMaintenance();
        RenderCacheButton();
        UpdateRouteButtons();
        if (OnDnsTab) RenderDnsRows();
    }

    private string PlanReadTitle(PlanRead step) => step switch
    {
        PlanRead.Startup => "startup-config",
        PlanRead.Running => "running-config",
        PlanRead.Routes => T("PlanActiveTable"),
        PlanRead.Interfaces => T("PlanTunnelStatus"),
        PlanRead.FirmwareVersion => T("FirmwareVersionRead"),
        PlanRead.ComponentStatus => T("FirmwareComponentStatus"),
        PlanRead.ComponentList => T("FirmwareComponentList"),
        _ => "Fail-safe"
    };

    private string TransferErrorText(RouterError reason, PlanRead? step, int? status, bool preparing = false)
    {
        var stage = step.HasValue ? PlanReadTitle(step.Value) + " · " : "";
        if (status.HasValue) stage += $"HTTP {status} · ";
        return stage + T(reason switch
        {
            RouterError.Timeout => "TimeoutError",
            RouterError.NameResolutionFailed => "RouterDnsError",
            RouterError.Unreachable => "NetworkError",
            RouterError.CertificateError => remoteSession ? "RemoteCertificate" : "CertificateError",
            RouterError.AuthenticationFailed => "SessionExpired",
            RouterError.AccessDenied => "PermissionError",
            RouterError.StateMismatch => "VpnTransferMismatch",
            RouterError.FailSafeUnavailable => "FailSafeUnavailable",
            RouterError.FailSafePending => "FailSafePending",
            RouterError.RemoteCheckFailed => "RemoteCheckFailed",
            RouterError.CommandFailed when preparing => "FailSafeUnavailable",
            RouterError.CommandFailed => "VpnTransferRejected",
            RouterError.TunnelUnavailable => "VpnTransferUnavailable",
            RouterError.JournalUnavailable => "JournalUnavailable",
            _ => "VpnTransferResponse"
        });
    }

    private string FormatTransferFailure(TransferCommandFailure failed)
    {
        var context = T(failed.Adding ? "VpnAddingRule" : "VpnRemovingRule");
        if (failed.Network != null) context += " · " + failed.Network;
        if (failed.Count > 1 && failed.Response.Index is int index)
            context += " · " + string.Format(culture, T("VpnBatchPosition"), index + 1, failed.Count);
        if (failed.Response.Code is { } code)
            context += " · " + string.Format(culture, T("VpnRouterCode"), code);
        var detail = failed.Response.Issue switch
        {
            CommandIssue.Rejected => T("VpnCommandError"),
            CommandIssue.Warning => T("VpnCommandWarning"),
            CommandIssue.BatchCount => string.Format(culture, T("VpnBatchCountMismatch"), failed.Response.Received, failed.Count),
            CommandIssue.BatchFormat => T("VpnBatchFormat"),
            _ => T("VpnCommandStatus")
        };
        return $"{context}\n{detail}";
    }

    private string SnapshotCommandLabel(string label) => label.Contains('…')
        ? label.Replace("…", T("SnapshotUnknown"), StringComparison.Ordinal) : label;

    private void RenderSnapshotGroups()
    {
        SnapshotNotice.IsVisible = connected && !JournalBlocked && draft?.InitialDifference != null &&
            planMessage == null && maintenanceStatus != "ClientSaving" &&
            (!ClientOnlyChange || currentPage == "configuration" && draft.PlanCount == 0);
        SnapshotNotice.Classes.Set("warning", !ClientOnlyChange);
        SnapshotActions.IsVisible = SnapshotNotice.IsVisible;
        RenderClientSave();
        if (!SnapshotNotice.IsVisible || draft == null)
        {
            SnapshotNotice.Text = "";
            SnapshotDetails.IsVisible = false;
            SnapshotGroups.Text = "";
            return;
        }
        SnapshotToggle.Content = T(SnapshotDetails.IsVisible ? "SnapshotHide" : "SnapshotShow");
        SnapshotRefresh.Content = T("RefreshRouter");
        var hosts = draft.InitialGroups.FirstOrDefault(g => g.Command == "known host");
        if (ClientOnlyChange)
            SnapshotNotice.Text = T(CanSaveClient ? "ClientReviewHint" : "ClientConnectionHint");
        else if (hosts != null && draft.HasExtraClientRows)
        {
            var extra = draft.InitialGroups.Where(g => g != hosts).Sum(g => g.RunningOnly);
            SnapshotNotice.Text = string.Format(culture, T("SnapshotClientCounts"), hosts.SavedTotal, hosts.RunningTotal);
            if (extra > 0) SnapshotNotice.Text += " " + string.Format(culture, T("SnapshotClientSettings"), extra);
            SnapshotNotice.Text += "\n" + T("SnapshotClientHint");
        }
        else
        {
            SnapshotNotice.Text = T("PlanInitialDifference") + "\n" + FormatSnapshotDifference(draft.InitialDifference!);
            if (hosts != null)
                SnapshotNotice.Text += "\n" + string.Format(culture, T("SnapshotHosts"), hosts.SavedTotal, hosts.RunningTotal);
        }
        if (draft.InitialGroups.FirstOrDefault(g => g.RouteChanges != null) is { RouteChanges: { } changes } routes)
        {
            var reasons = Enum.GetValues<SnapshotRouteChanges>()
                .Where(reason => (changes & reason) != 0).Select(reason => T("SnapshotRoute" + reason));
            SnapshotNotice.Text += "\n" + string.Format(culture, T("SnapshotRouteTotals"),
                routes.SavedTotal, routes.RunningTotal, string.Join(" · ", reasons));
        }
        string Position(int? line) => line.HasValue ? string.Format(culture, T("SnapshotFirstLine"), line) : "";
        SnapshotGroups.Text = draft.InitialGroups.Count == 0 ? T("SnapshotOrder") :
            T("SnapshotHint") + "\n" + string.Join('\n', draft.InitialGroups.Select(g =>
                string.Format(culture, T("SnapshotGroup"), SnapshotCommandLabel(g.Command), g.SavedOnly,
                    Position(g.SavedLine), g.RunningOnly, Position(g.RunningLine))));
    }

    private string FormatSnapshotDifference(SnapshotDifference difference, bool journal = false)
    {
        string Describe(SnapshotLocation? point) => point?.Line is int line
            ? string.Format(culture, T("SnapshotLine"), line, SnapshotCommandLabel(point.Command))
            : point == null ? T("SnapshotAbsent") : SnapshotCommandLabel(point.Command);
        var detail = difference.Detail switch
        {
            SnapshotDetail.Indentation => T("SnapshotIndentation"),
            SnapshotDetail.Spacing => T("SnapshotSpacing"),
            SnapshotDetail.LetterCase => T("SnapshotCase"),
            SnapshotDetail.PortRole => T("SnapshotPortRole"),
            SnapshotDetail.InterfaceReference => T("SnapshotInterfaceReference"),
            _ => ""
        };
        var suffix = detail.Length == 0 ? "" : " " + detail;
        if (difference.Before == difference.After)
            return string.Format(culture, T("SnapshotDifference"), Describe(difference.Before)) + suffix;
        var template = journal ? "SnapshotInitialDifference" : planMessage switch
        {
            "PlanSavedChanged" => "SnapshotSavedDifference",
            "PlanUnsavedChanges" or "WgVerificationFailed" => "SnapshotRunningDifference",
            _ => "SnapshotInitialDifference"
        };
        return string.Format(culture, T(template),
            Describe(difference.Before), Describe(difference.After)) + suffix;
    }

    private void ShowPreflightError(RouterException error)
    {
        preflightFailure = (error.ReadStep, error.RemoteFailure ?? error.Kind, error.HttpStatus,
            error.Kind == RouterError.RemoteCheckFailed);
        snapshotDifference = error.Difference;
        planMessage = error.Kind != RouterError.StateMismatch ? "PlanPreflightFailed" :
            error.Conflict switch
            {
                SnapshotConflict.SavedChanged => "PlanSavedChanged",
                SnapshotConflict.UnsavedChanges => "PlanUnsavedChanges",
                SnapshotConflict.InitialDifference => "PlanInitialDifference",
                SnapshotConflict.DuplicateTunnel => "WgDuplicateAtApply",
                _ => draft?.Cleanup == null && draft?.Rebuild == null ? "PlanStale" : "CleanupStale"
            };
        ResetActiveRoutes();
    }

    private async Task CheckPlanAsync()
    {
        if (!CheckPlanButton.IsEnabled || session is not { } client || draft is not { } plan || applyCancellation != null)
            return;
        if (currentPage != "plan") ShowPage("plan");
        using var cancellation = new CancellationTokenSource();
        applyCancellation = cancellation;
        if (ClientOnlyChange) ResetMaintenance();
        planMessage = "CheckingSnapshot";
        lastCommand = null;
        UpdatePlanView();
        try
        {
            if (CheckingClientSave)
            {
                var saved = await client.RefreshStartupConfigurationAsync(cancellation.Token);
                RouteDraft? verified = null;
                var review = await Task.Run(() => InspectJournalAsync(client, plan.Address!, saved, cancellation.Token,
                    readback: snapshot => verified = snapshot));
                if (review?.Blocks == true)
                {
                    journalReview = journalReview! with { ReadError = review.ReadError, Difference = review.Difference };
                    planMessage = null;
                    return;
                }
                journalReview = null;
                // После потери ответа журнал может подтвердить первое сохранение.
                // Сохраняем подготовленный план. Для его запуска нужен новый клик.
                if (verified is { InitialDifference: null } && review?.Message == "JournalSaved")
                    plan.AcceptClientSave(verified);
            }
            await Task.Run(() => client.CheckPlanSnapshotAsync(plan, cancellation.Token));
            planMessage = "PlanSnapshotMatches";
        }
        catch (RouterException ex) when (ex.Kind == RouterError.AuthenticationFailed) { EndExpiredSession(client); }
        catch (RouterException ex) { ShowPreflightError(ex); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { planMessage = null; }
        finally
        {
            applyCancellation = null;
            if (cancellation.IsCancellationRequested) client.Dispose();
            Translate();
            FinishPendingClose(false);
        }
    }

    private async Task ApplyPlanAsync()
    {
        if (!connected || Observing || recoveryPending || !CanApplyPlan || session == null || draft == null ||
            draft.PlanCount == 0 || duplicatePreviews.Count > 0 || applyCancellation != null)
            return;
        if (draft.Transfer?.ReplaceStartup == true &&
            (currentPage != "plan" || !remoteSession || !ApplyPlanButton.IsEnabled || JournalBlocked)) return;
        string? previousBackup = null;
        if (draft.InitialDifference != null)
        {
            if (!CanPrepareClient || currentPage != "plan" || !ApplyPlanButton.IsEffectivelyVisible ||
                !ApplyPlanButton.IsEnabled || connectionCancellation != null) return;
            if (!await PrepareClientForPlanAsync(session, draft)) return;
            previousBackup = maintenanceBackup;
        }
        if (draft.Transfer?.ReplaceStartup == true)
        {
            await ApplyMaintenanceAsync(session, draft, null);
            return;
        }
        using var cancellation = new CancellationTokenSource();
        updateRequest?.Cancel();
        applyCancellation = cancellation;
        // Первая отрисовка должна уже относиться к новому плану. Пока идут команды,
        // обновляются только строка команды и индикатор прогресса.
        var previousReview = JournalBlocked ? journalReview : null;
        journalReview = null;
        ResetMaintenance();
        transferProgress = draft.IsTunnelTransfer ? new(0, draft.PlanCount) : null;
        interruptedTransfer = null;
        planMessage = "Applying";
        lastCommand = null;
        DispatcherTimer? elapsedTimer = null;
        if (draft.Removal != null)
        {
            removalStage = TunnelStage.CheckSettings;
            removalElapsed.Restart();
            elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            elapsedTimer.Tick += (_, _) => UpdateReadProgress();
            elapsedTimer.Start();
        }
        UpdatePlanView();
        if (remoteSession && draft.Transfer != null) PlanSummary.Text = T("VpnRemotePreparing");
        UpdateReadProgress();
        string? command = null;
        TransferProgress? finalProgress = null;
        try
        {
            var device = session;
            var approved = draft;
            approved.BatchRoutes = RouteBatch.IsVisible && RouteBatch.IsChecked == true;
            var path = ApplyJournal.FileFor(addressFile, approved.Address!);
            string? verifiedRunning = null;
            void ShowRemovalStage(TunnelStage stage) => Dispatcher.UIThread.Post(() =>
            {
                if (applyCancellation != cancellation || planMessage != "Applying") return;
                removalStage = stage;
                PlanSummary.Text = T("VpnRemoveStage" + stage);
            });
            var saved = await Task.Run(() => ApplyJournal.ApplyAsync(path, device, approved, step =>
            {
                command = step;
                // При удалении две одинаковые команды save выполняют разные задачи.
                // Сохраняем команду для диагностики, а в окне показываем этап операции.
                if (approved.Removal != null) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (applyCancellation == cancellation)
                        PlanSummary.Text = $"{T(transferProgress?.Failure == null ? "Applying" : "JournalRestoring")}\n{step}";
                });
            }, cancellation.Token, progress =>
            {
                finalProgress = progress;
                Dispatcher.UIThread.Post(() =>
                {
                    if (applyCancellation != cancellation) return;
                    transferProgress = progress;
                    UpdateReadProgress();
                });
            }, text => verifiedRunning = text, approved.Removal != null ? ShowRemovalStage : null));
            var newDraft = await Task.Run(() => RouteDraft.FromRouter(approved.Address!, saved, verifiedRunning ?? saved));
            var loaded = newDraft.Report;
            ExitRouteSelection();
            ResetActiveRoutes();
            ResetRanges();
            ResetComments();
            planOrigin = null;
            configurationText = newDraft.Baseline;
            snapshotTime = DateTimeOffset.Now;
            report = loaded;
            SaveRouteCache();
            RenderAnalysis();
            repeatCount = loaded.Routes.Count(r => r.FirstOccurrence.HasValue);
            draft = newDraft;
            OfferPreviousTunnelRemoval(newDraft, approved.Transfer);
            RefreshExitPickers();
            planMessage = UpdateDnsReturn(approved, newDraft) ? "PlanApplied" : "DnsStorageError";
            lastCommand = null;
            if (approved.DnsRoutes is { } dnsRoutes && planMessage == "PlanApplied")
            {
                if (approved.DnsServiceName is { } name) ReturnToService(name, true);
                else if (dnsRoutes.Move is { ToDns: false }) ReturnToStaticRoutes(dnsRoutes);
                else ReturnToDnsLists(newDraft, dnsRoutes);
            }
            if (approved.Removal is { } removed)
            {
                ShowPage("vpn");
                vpnMessage = "VpnDeleted";
                vpnDetail = removed.Tunnel.Label;
            }
            if (approved.DiscardImport != null)
            {
                planMessage = "WgCancelled";
                ShowPage("vpn");
                vpnMessage = "WgCancelled";
                vpnDetail = null;
            }
            if (approved.TunnelState is { } changed)
            {
                ShowPage("vpn");
                vpnMessage = changed.Enable ? "VpnSwitchedOn" : "VpnSwitchedOff";
                vpnDetail = changed.Tunnel.Label;
            }
            if (approved.Rename is { } rename)
            {
                ShowPage("vpn");
                vpnMessage = "VpnRenamed";
                vpnDetail = rename.Title;
            }
            if (approved.Import is { } created)
            {
                ShowPage("vpn");
                vpnMessage = created.Enable ? "WgCreated" : "WgCreatedDown";
                vpnDetail = created.Label;
            }
        }
        catch (RouterException ex) when (ex.Kind == RouterError.JournalUnavailable && command == null)
        {
            planMessage = "JournalUnavailable";
            journalReview = new(planMessage);
        }
        catch (RouterException ex) when (ex.Kind == RouterError.AuthenticationFailed && command == null)
        {
            EndExpiredSession(session);
        }
        catch (RouterException ex) when (ex.Kind == RouterError.ResolverRestored ||
            command == null && ex.Kind is RouterError.ResolverPreflight or RouterError.ResolverUnsupported)
        {
            dnsFailure = ex.DnsFailure;
            planMessage = ex.Kind.ToString();
        }
        catch (RouterException ex) when (ex.Kind == RouterError.WireGuardAscUnsupported)
        {
            planMessage = "WireGuardAscUnsupported";
        }
        catch (RouterException ex) when (ex.Kind == RouterError.ZonePreflight)
        {
            planMessage = "ZonePreflight";
            ResetActiveRoutes();
        }
        catch (RouterException ex) when (ex.Kind == RouterError.ZoneRestored)
        {
            planMessage = "ZoneRestored";
            ResetActiveRoutes();
        }
        catch (RouterException ex) when (ex.Kind is RouterError.RoutesRestored or RouterError.RouteCommandUnsupported or
            RouterError.DnsRoutesRestored or RouterError.TunnelRemovalRestored)
        {
            planMessage = ex.Kind.ToString();
            ResetActiveRoutes();
        }
        catch (RouterException ex) when (ex.Kind == RouterError.TransferRestored)
        {
            planMessage = "VpnRestored";
            ResetActiveRoutes();
        }
        catch (RouterException ex) when (ex.Kind == RouterError.TunnelUnavailable)
        {
            planMessage = "VpnUnavailable";
        }
        catch (RouterException ex) when (command == null)
        {
            // Проверка до первой команды не меняет роутер. План можно сверить повторно в этом же сеансе.
            journalReview = previousReview;
            ShowPreflightError(ex);
        }
        catch (RouterException ex)
        {
            var importedName = draft.Import?.Name;
            var approvedCancellation = draft.DiscardImport;
            var switching = draft.TunnelState != null;
            interruptedWithTimer = draft.Protection is TransferProtection.Temporary or TransferProtection.Existing;
            if (draft.IsTunnelTransfer)
            {
                var savingTransfer = interruptedWithTimer && command == RouterClient.SaveCommand &&
                    finalProgress is { Failure: null, Preparing: null, Total: > 0 } progress && progress.Verified == progress.Total;
                interruptedTransfer = (ex.Kind, ex.ReadStep, ex.HttpStatus, savingTransfer);
            }
            switchFailure = switching ? ex.Kind : null;
            switchFailureCode = switching ? ex.CommandFailure?.Code : null;
            lastCommand = command;
            planMessage = "PlanInterrupted";
            if (importedName != null)
            {
                if (ex.Kind == RouterError.CommandFailed) planMessage = "WgCommandFailed";
                if (ex.Kind == RouterError.StateMismatch)
                {
                    planMessage = "WgVerificationFailed";
                    snapshotDifference = ex.Difference;
                    lastCommand = ex.WireGuardSetting == null ? importedName : $"{importedName} · {ex.WireGuardSetting}";
                }
            }
            var saving = command == RouterClient.SaveCommand;
            // Если после потери подтверждения включения роутер снова отвечает,
            // можно сверить журнал в текущем сеансе. Не присваиваем себе его таймер.
            if (command == RouterClient.EnableTimer && finalProgress?.Preparing == ProtectionStep.Enable &&
                ex.Kind == RouterError.FailSafeUnavailable &&
                await ReviewUnconfirmedEnableAsync(session, draft, cancellation.Token)) return;
            // При потере ответа на save не повторяем запись. Сверяем только снимки
            // и журнал. Защищённые переносы и удаления идут своим путём восстановления.
            if ((switching || importedName != null || approvedCancellation != null) &&
                (ex.Kind is RouterError.StateMismatch or RouterError.CommandFailed ||
                 saving && ex.Kind is RouterError.Timeout or RouterError.Unreachable or
                     RouterError.InvalidResponse or RouterError.UnsupportedProtocol))
            {
                if (switching) planMessage = "VpnSwitchUnconfirmed";
                else if (planMessage == "PlanInterrupted") planMessage = "WgSaveUnconfirmed";
                if (approvedCancellation != null) planMessage = "WgCancelUnconfirmed";
                await ReviewInterruptedTunnelAsync(session, draft, saving, cancellation.Token);
                return;
            }
            session.Dispose();
            session = null;
            draft.Undo(0);
            configurationText = null;
            connected = false;
            ResetActiveRoutes();
            if (activeRouter == null && !remoteSession && (importedName == null && approvedCancellation == null ||
                ex.Kind == RouterError.AuthenticationFailed)) await ForgetConnectionAsync();
            connectionMessage = interruptedTransfer is { Saving: true } ? "VpnTransferSavePending" : planMessage;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Запрос отменяется при закрытии окна. Повторно команды не отправляем.
        }
        finally
        {
            // При быстром возврате продолжение Task.Run может обогнать последнюю публикацию в UI.
            if (finalProgress is { Failure: not null }) transferProgress = finalProgress;
            elapsedTimer?.Stop();
            removalElapsed.Reset();
            removalStage = null;
            applyCancellation = null;
            if (previousBackup != null && planMessage != "PlanApplied")
            {
                maintenanceStatus = "ClientSavedBeforePlan";
                maintenanceBackup = previousBackup;
            }
            if (cancellation.IsCancellationRequested)
            {
                session?.Dispose();
                session = null;
            }
            Translate();
            FinishPendingClose(planMessage is "PlanApplied" or "WgCancelled");
        }
    }
}
