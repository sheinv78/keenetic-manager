using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

internal sealed record DnsListRow(string Id, string Name, int Count, string IPv4, string IPv6, string Exit,
    string Caption, string Preview, string? Match, bool Selected, bool Tunnel, bool Direct, bool CanPick)
{
    public bool HasMatch => Match != null;
}

public partial class MainWindow
{
    private sealed record DnsFields(string Name, string Includes, string Excludes, DnsRouteBinding? Route);
    private sealed record DnsFilterOption(string? Interface, string Label);

    private RouteDraft? dnsListSnapshot;
    private CancellationTokenSource? dnsListRead;
    private Dictionary<string, DnsListStatus>? dnsListCounters;
    private string? dnsListError;
    private DnsRouteList? editingList;
    private DnsFields? originalDnsFields;
    private string? dnsListIssue;
    private Action? afterDnsDiscard;
    private int dnsSort;
    private bool dnsDescending;
    private string? dnsSavedName;

    private bool OnDnsTab => currentPage == "routes" && RouteTabs.SelectedItem == DnsRoutesTab;
    private bool CanChangeDnsList => connected && session != null && draft is { PlanCount: 0 } && draft == dnsListSnapshot &&
        !JournalBlocked && !recoveryPending && !Observing && duplicatePreviews.Count == 0 &&
        !openingFile && applyCancellation == null && connectionCancellation == null;

    private void InitializeDnsRoutes()
    {
        DnsWorkspace.SizeChanged += (_, _) => ArrangeDnsRoutes();
        DnsRouteFilter.ItemTemplate = new FuncDataTemplate<DnsFilterOption>((option, _) =>
        {
            var text = new TextBlock { Text = option?.Label, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(text, option?.Label);
            return text;
        });
        DnsListSearch.TextChanged += (_, _) => FilterDnsRows();
        DnsRouteFilter.SelectionChanged += (_, _) => FilterDnsRows();
        DnsListSearch.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && DnsListRows.ItemCount == 1 && DnsListRows.Items[0] is DnsListRow row)
            {
                RequestDnsEdit(row.Id);
                e.Handled = true;
            }
        };
        KeyDown += (_, e) =>
        {
            if (!OnDnsTab || !DnsToolbar.IsVisible || e.Key != Key.F || e.KeyModifiers != KeyModifiers.Control) return;
            DnsListSearch.Focus();
            DnsListSearch.SelectAll();
            e.Handled = true;
        };
        Button[] headers = [DnsListNameTitle, DnsListDomainTitle, DnsSortIPv4, DnsSortIPv6, DnsListExitTitle];
        foreach (var header in headers)
            header.Click += (_, _) =>
            {
                var sort = Array.IndexOf(headers, header);
                dnsDescending = sort == dnsSort ? !dnsDescending : sort is 1 or 2 or 3;
                dnsSort = sort;
                FilterDnsRows();
            };
        DnsListRefresh.Click += async (_, _) => await ReadDnsCountersAsync();
        DnsListAdd.Click += (_, _) => RequestDnsEdit(null);
        DnsFromSearch.Click += (_, _) => RequestDnsEdit(null, NewDnsDomain());
        DnsClose.Click += (_, _) => RequestDnsClose();
        DnsKeepEditing.Click += (_, _) => { afterDnsDiscard = null; RenderDnsActions(); };
        DnsDiscard.Click += (_, _) => afterDnsDiscard?.Invoke();
        DnsReset.Click += (_, _) => EditDnsList(editingList);
        DnsShowIncludes.Click += (_, _) => ShowDnsEntries(DnsIncludes);
        DnsShowExcludes.Click += (_, _) => ShowDnsEntries(DnsExcludes);
        DnsShowAddresses.Click += (_, _) => ShowDnsEntries(DnsAddressPane);
        DnsListExit.SelectionChanged += (_, _) => DnsFieldsChanged();
        DnsListAuto.IsCheckedChanged += (_, _) => DnsFieldsChanged();
        DnsListReject.IsCheckedChanged += (_, _) => DnsFieldsChanged();
        foreach (var field in new[] { DnsListName, DnsIncludes, DnsExcludes })
            field.PropertyChanged += (_, args) => { if (args.Property == TextBox.TextProperty) DnsFieldsChanged(); };
        DnsListStage.Click += (_, _) => StageDnsList(false);
        DnsListDelete.Click += (_, _) => StageDnsList(true);
    }

    private void ArrangeDnsRoutes()
    {
        var width = DnsWorkspace.Bounds.Width;
        bool narrow = width < 655;
        bool split = width >= 730 && DnsListEditor.IsVisible;
        DnsWorkspace.Classes.Set("narrow", narrow);
        DnsWorkspace.Classes.Set("split", split);
        DnsWorkspace.Classes.Set("preview", !split && width >= 850);
        DnsWorkspace.Classes.Set("wide", width >= 1020);
        DnsWorkspace.ColumnDefinitions[1].Width = split ? new GridLength(1.25, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(DnsListEditor, split ? 1 : 0);
        DnsListEditor.Margin = split ? new Thickness(12, 0, 0, 0) : default;
        DnsToolbar.IsVisible = DnsListsView.IsVisible = split || !DnsListEditor.IsVisible;
        DnsRouteFilter.Width = narrow ? 143 : 172;
        DnsRefreshLabel.IsVisible = !narrow;
        DnsListAdd.Content = T(narrow ? "DnsListAdd" : "DnsNewList");
        DnsListSearch.Watermark = T(narrow ? "DnsSearchShort" : "DnsListSearch");
    }

    private void CancelDnsListRead()
    {
        dnsListRead?.Cancel();
        dnsListRead = null;
    }

    private void ReturnToDnsLists(RouteDraft snapshot, DnsRoutePlan plan)
    {
        CancelDnsListRead();
        dnsListSnapshot = snapshot;
        dnsListCounters = null;
        dnsListError = null;
        CloseDnsEditor();
        RouteTabs.SelectedItem = DnsRoutesTab;
        ShowPage("routes");
        if (plan.Move is { ToDns: true })
        {
            DnsRouteFilter.SelectedIndex = 0;
            DnsListSearch.Text = plan.After!.Name;
            DnsListScroll.ScrollToHome();
        }
        dnsSavedName = (plan.After ?? plan.Before!).Name;
    }

    private void RenderDnsRoutes()
    {
        DnsRoutesTab.Header = T("DnsRoutes");
        var source = connected ? draft : fileCommentPlan;
        if (dnsListSnapshot != source)
        {
            CancelDnsListRead();
            dnsSavedName = null;
            dnsListSnapshot = source;
            dnsListCounters = null;
            dnsListError = null;
            DnsListSearch.Text = "";
            DnsRouteFilter.ItemsSource = null;
            CloseDnsEditor();
        }
        if (!OnDnsTab)
        {
            CancelDnsListRead();
            return;
        }
        ArrangeDnsRoutes();
        DnsPreviewTitle.Text = T("DnsPreview");
        DnsListExitLabel.Text = T("DnsRouteLabel");
        DnsListName.Watermark = T("DnsListTitle");
        DnsListAuto.Content = T("DnsListAuto");
        DnsListReject.Content = T("DnsListReject");
        ToolTip.SetTip(DnsListAuto, T("DnsAutoHint"));
        ToolTip.SetTip(DnsListReject, T("DnsRejectHint"));
        ToolTip.SetTip(DnsListSearch, T("DnsListSearch") + "  (Ctrl+F)");
        DnsRefreshLabel.Text = T("DnsListRefresh");
        ToolTip.SetTip(DnsListRefresh, T("DnsListRefresh"));
        DnsCloseLabel.Text = T("CloseComment");
        ToolTip.SetTip(DnsClose, T("CloseComment") + "  (Esc)");
        DnsListStage.Content = T("StageAddition");
        DnsListDelete.Content = T("DnsListDelete");
        DnsReset.Content = T("DnsReset");
        DnsKeepEditing.Content = T("DnsStay");
        DnsDiscard.Content = T("DnsDiscard");
        DnsIncludes.Watermark = T("DnsIncludesExample");
        DnsExcludes.Watermark = T("DnsExcludesExample");
        DnsFromSearch.Content = T("DnsCreateFromSearch");
        AutomationProperties.SetName(DnsClose, T("CloseComment"));
        AutomationProperties.SetName(DnsListRefresh, T("DnsListRefresh"));
        AutomationProperties.SetName(DnsListName, T("DnsListTitle"));
        AutomationProperties.SetName(DnsIncludes, T("DnsListIncludes"));
        AutomationProperties.SetName(DnsExcludes, T("DnsListExcludes"));
        AutomationProperties.SetName(DnsListSearch, T("DnsListSearch"));
        AutomationProperties.SetName(DnsRouteFilter, T("DnsRouteLabel"));
        DnsListExit.ItemTemplate = new FuncDataTemplate<string>((name, _) =>
            string.IsNullOrEmpty(name) ? new TextBlock { Text = T("DnsListNone") } : InterfaceItem(name));
        var filters = new List<DnsFilterOption> { new(null, T("DnsAll")), new("", T("DnsListNone")) };
        var routes = dnsListSnapshot?.DnsLists.Lists ?? [];
        foreach (var exit in routes.Where(l => l.Route != null).Select(l => l.Route!.Interface).Distinct().OrderBy(ExitLabel))
            filters.Add(new(exit, ExitLabel(exit)));
        if (!DnsRouteFilter.Items.OfType<DnsFilterOption>().SequenceEqual(filters))
        {
            var selected = (DnsRouteFilter.SelectedItem as DnsFilterOption)?.Interface;
            DnsRouteFilter.ItemsSource = filters;
            DnsRouteFilter.SelectedItem = filters.FirstOrDefault(f => f.Interface == selected) ?? filters[0];
        }
        RenderDnsRows();
        if (dnsListCounters == null && dnsListError == null && DnsListRefresh.IsEnabled)
            _ = ReadDnsCountersAsync();
    }

    private async Task ReadDnsCountersAsync()
    {
        if (!OnDnsTab || !connected || session is not { } client || dnsListRead != null ||
            connectionCancellation != null || applyCancellation != null) return;
        using var read = new CancellationTokenSource();
        dnsListRead = read;
        dnsListError = null;
        dnsListCounters = null;
        RenderDnsRows();
        try
        {
            var counters = await client.ReadDnsListsAsync(read.Token);
            if (dnsListRead == read && session == client) dnsListCounters = counters;
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (dnsListRead == read && session == client)
                dnsListError = ex.Kind switch
                {
                    RouterError.AuthenticationFailed => "ActiveLoginRequired",
                    RouterError.AccessDenied => "DnsAccessDenied",
                    RouterError.Timeout => "TimeoutError",
                    RouterError.NameResolutionFailed => "RouterDnsError",
                    RouterError.Unreachable => "NetworkError",
                    RouterError.CertificateError => "CertificateError",
                    RouterError.UnsupportedProtocol => "DnsAddressUnavailable",
                    _ => "DnsListReadFailed"
                };
        }
        finally
        {
            if (dnsListRead == read)
            {
                dnsListRead = null;
                RenderDnsRows();
            }
        }
    }

    private void FilterDnsRows()
    {
        dnsSavedName = null;
        DnsListScroll.ScrollToHome();
        RenderDnsRows();
    }

    private static string? SearchDomain(string text)
    {
        if (!text.Contains('.')) return null;
        try { return CustomServiceSnapshot.Normalize(text); }
        catch (InvalidDataException) { return null; }
    }

    private string? NewDnsDomain()
    {
        if (!CanChangeDnsList || SearchDomain(DnsListSearch.Text?.Trim() ?? "") is not { } name) return null;
        return dnsListSnapshot!.DnsLists.Lists.Any(list => list.Includes.Contains(name) ||
            list.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ? null : name;
    }

    private string? DnsReadOnly(DnsRouteList? list) => list?.Unsupported ??
        (list?.Route != null && dnsListSnapshot?.Interfaces.Contains(list.Route.Interface) != true ? "DnsListComplexRoute" :
            !connected ? "DnsListOffline" : !CanChangeDnsList ? "ServicePendingPlan" : null);

    private void RenderDnsRows()
    {
        if (!OnDnsTab) return;
        var term = DnsListSearch.Text?.Trim() ?? "";
        var filter = (DnsRouteFilter.SelectedItem as DnsFilterOption)?.Interface;
        var normalized = SearchDomain(term);
        bool Match(string text) => text.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            normalized != null && normalized != term && text.Contains(normalized, StringComparison.OrdinalIgnoreCase);
        var rows = new List<DnsListRow>();
        foreach (var list in dnsListSnapshot?.DnsLists.Lists ?? [])
        {
            var advanced = list.Unsupported == "DnsListComplexRoute";
            var via = list.Route?.Interface;
            if (filter == "" ? via != null || advanced : filter != null && via != filter) continue;
            var exit = advanced ? T("DnsListAdvanced") : via == null ? T("DnsListNone") : ExitLabel(via);
            string? match = null;
            if (!Match(list.Name) && !Match(list.Id) && !Match(exit) && !list.RouteOptions.Any(Match))
            {
                match = list.Includes.FirstOrDefault(Match);
                if (match == null && list.Excludes.FirstOrDefault(Match) is { } excluded)
                    match = $"{T("DnsListExcludes")} · {excluded}";
                if (match == null) continue;
            }

            var status = dnsListCounters?.GetValueOrDefault(list.Id);
            int domains = list.Includes.Count(entry => !entry.Contains('/') && !System.Net.IPAddress.TryParse(entry, out _));
            var tunnel = via != null && RouteDraft.IsTunnelInterface(via);
            var caption = via != null && exit.EndsWith($" ({via})", StringComparison.Ordinal) ? exit[..^(via.Length + 3)] : exit;
            var preview = match ?? string.Join(", ", list.Includes.Take(3)) + (list.Includes.Count > 3 ? "…" : "");
            rows.Add(new(list.Id, list.Name, domains, status?.IPv4?.ToString(culture) ?? "—", status?.IPv6?.ToString(culture) ?? "—",
                exit, caption, preview, match, editingList?.Id == list.Id, !advanced && tunnel, !advanced && !tunnel && via != null,
                !DnsListEditor.IsVisible && DnsReadOnly(list) == null && (via != null || dnsListSnapshot!.GetExitChoices().Count > 0)));
        }

        IOrderedEnumerable<DnsListRow> Sort<TKey>(Func<DnsListRow, TKey> key, IComparer<TKey>? comparer = null) =>
            dnsDescending ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer);
        int missing = dnsDescending ? -1 : int.MaxValue;
        var ordered = dnsSort switch
        {
            1 => Sort(row => row.Count),
            2 => Sort(row => dnsListCounters?.GetValueOrDefault(row.Id)?.IPv4 ?? missing),
            3 => Sort(row => dnsListCounters?.GetValueOrDefault(row.Id)?.IPv6 ?? missing),
            4 => Sort(row => row.Exit, StringComparer.OrdinalIgnoreCase),
            _ => Sort(row => row.Name, StringComparer.OrdinalIgnoreCase)
        };
        var visible = ordered.ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        if (!DnsListRows.Items.OfType<DnsListRow>().SequenceEqual(visible)) DnsListRows.ItemsSource = visible;
        string Header(int index, string title) => index != dnsSort ? title : title + (dnsDescending ? " ↓" : " ↑");
        DnsListNameTitle.Content = Header(0, $"{T("DnsGroup")} · {rows.Count}");
        DnsListDomainTitle.Content = Header(1, T("DnsListDomains"));
        DnsSortIPv4.Content = Header(2, "IPv4");
        DnsSortIPv6.Content = Header(3, "IPv6");
        DnsListExitTitle.Content = Header(4, T("DnsRouteLabel"));
        DnsEmptyState.IsVisible = rows.Count == 0;
        DnsListEmpty.Text = T(dnsListSnapshot == null ? "DnsListsConnect" :
            term.Length == 0 && filter == null ? "DnsListsEmpty" : "DnsListsNoMatches");
        DnsFromSearch.IsVisible = rows.Count == 0 && NewDnsDomain() != null;
        DnsListAdd.IsEnabled = CanChangeDnsList;
        DnsListRefresh.IsEnabled = connected && session != null && connectionCancellation == null && applyCancellation == null &&
            dnsListRead == null && dnsListSnapshot?.DnsLists.Lists.Any() == true;
        var message = dnsListSnapshot == null ? null : !connected ? "DnsListOffline" :
            draft?.PlanCount > 0 || duplicatePreviews.Count > 0 ? "ServicePendingPlan" :
            dnsListRead != null ? "DnsListReading" : dnsListError;
        DnsListsStatus.IsVisible = (message != null || dnsSavedName != null) && !DnsListEditor.IsVisible;
        DnsListsStatus.Text = message != null ? T(message) : dnsSavedName != null ? $"{T("DnsSaved")} · {dnsSavedName}" : "";
        if (DnsListEditor.IsVisible) RenderDnsEditor();
    }

    private void ChooseDnsRoute(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: DnsListRow row } button ||
            dnsListSnapshot?.DnsLists.Find(row.Id) is not { } list) return;
        if (!row.CanPick || DnsListEditor.IsVisible || DnsReadOnly(list) != null)
        {
            RequestDnsEdit(row.Id);
            return;
        }

        var source = dnsListSnapshot;
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuItem { Header = list.Name, IsEnabled = false });
        MenuItem Choice(string target)
        {
            var item = new MenuItem
            {
                Header = target == "" ? T("DnsListNone") : ExitLabel(target),
                IsEnabled = (list.Route?.Interface ?? "") != target
            };
            item.Click += (_, _) =>
            {
                if (!OnDnsTab || source != dnsListSnapshot || DnsListEditor.IsVisible || DnsReadOnly(list) != null) return;
                var route = target == "" ? null : new DnsRouteBinding(target, list.Route?.Auto ?? true, list.Route?.Reject ?? false);
                var issue = source.StageDnsList(list.Id, list.Name, string.Join('\n', list.Includes), string.Join('\n', list.Excludes), route);
                if (issue == null) OpenDraft();
                else
                {
                    EditDnsList(list);
                    dnsListIssue = T(issue);
                    RenderDnsActions();
                }
            };
            return item;
        }
        foreach (var target in source.GetExitChoices()) menu.Items.Add(Choice(target));
        menu.Items.Add(new Separator());
        menu.Items.Add(Choice(""));
        FlyoutBase.SetAttachedFlyout(button, menu);
        menu.ShowAt(button);
    }

    private void OpenDnsList(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: DnsListRow row }) return;
        if (DnsListEditor.IsVisible && editingList?.Id == row.Id) RequestDnsClose();
        else RequestDnsEdit(row.Id);
    }

    private void RequestDnsEdit(string? id, string? domain = null)
    {
        if (!OnDnsTab || dnsListSnapshot == null || id == null && !CanChangeDnsList ||
            id != null && editingList?.Id == id) return;
        var list = id == null ? null : dnsListSnapshot.DnsLists.Find(id);
        if (id != null && list == null) return;
        LeaveDnsList(() => EditDnsList(list, domain));
    }

    private void RequestDnsClose() => LeaveDnsList(() =>
    {
        CloseDnsEditor();
        DnsListSearch.Focus();
    });

    private void LeaveDnsList(Action change)
    {
        if (originalDnsFields != null && originalDnsFields != CurrentDnsFields() && CanChangeDnsList)
        {
            afterDnsDiscard = change;
            RenderDnsActions();
        }
        else change();
    }

    private void EditDnsList(DnsRouteList? list, string? domain = null)
    {
        dnsSavedName = null;
        originalDnsFields = null;
        editingList = list;
        afterDnsDiscard = null;
        dnsListIssue = null;
        DnsListEditor.IsVisible = true;
        DnsListName.Text = list?.Name ?? domain ?? "";
        ToolTip.SetTip(DnsListName, list?.Id);
        DnsIncludes.Text = list == null ? domain ?? "" : string.Join('\n', list.Includes);
        DnsExcludes.Text = list == null ? "" : string.Join('\n', list.Excludes);
        var destination = list?.Route?.Interface ?? "";
        DnsListExit.ItemsSource = dnsListSnapshot!.GetExitChoices(current: destination).Prepend("").ToArray();
        DnsListExit.SelectedItem = destination;
        DnsListAuto.IsChecked = list?.Route?.Auto ?? true;
        DnsListReject.IsChecked = list?.Route?.Reject ?? false;
        originalDnsFields = list == null ? new("", "", "", null) : CurrentDnsFields();
        ArrangeDnsRoutes();
        ShowDnsEntries(DnsIncludes);
        RenderDnsRows();
        DnsAddressView.ScrollToHome();
        DnsEditorScroll.ScrollToHome();
        RenderBackButton();
        if (domain != null) DnsListExit.Focus();
        else if (list == null) DnsListName.Focus();
    }

    private void CloseDnsEditor()
    {
        originalDnsFields = null;
        editingList = null;
        afterDnsDiscard = null;
        dnsListIssue = null;
        DnsListEditor.IsVisible = false;
        DnsListName.Text = DnsIncludes.Text = DnsExcludes.Text = DnsListDetails.Text = "";
        DnsAddressGroups.ItemsSource = null;
        DnsAddressTotals.Text = "";
        displayedDns = default;
        DnsListExit.ItemsSource = null;
        ArrangeDnsRoutes();
        RenderDnsRows();
        RenderBackButton();
    }

    private DnsFields CurrentDnsFields()
    {
        var target = DnsListExit.SelectedItem as string;
        return new(DnsListName.Text ?? "", DnsIncludes.Text ?? "", DnsExcludes.Text ?? "",
            string.IsNullOrEmpty(target) ? null : new(target, DnsListAuto.IsChecked == true, DnsListReject.IsChecked == true));
    }

    private void DnsFieldsChanged()
    {
        if (originalDnsFields == null) return;
        afterDnsDiscard = null;
        dnsListIssue = null;
        RenderDnsActions();
    }

    private void ShowDnsEntries(Control selected)
    {
        DnsIncludes.IsVisible = selected == DnsIncludes;
        DnsExcludes.IsVisible = selected == DnsExcludes;
        DnsAddressPane.IsVisible = selected == DnsAddressPane;
        // Пересчитываем высоту после обновления скрытой вкладки. В низком окне
        // прокручиваем до переключателя вкладок, оставляя его доступным.
        if (DnsAddressPane.IsVisible)
        {
            DnsAddressView.Presenter?.InvalidateMeasure();
            DnsEditorScroll.Offset = new(0, DnsEntryTabs.Bounds.Y);
        }
        else DnsEditorScroll.ScrollToHome();
        DnsShowIncludes.Classes.Set("active", DnsIncludes.IsVisible);
        DnsShowExcludes.Classes.Set("active", DnsExcludes.IsVisible);
        DnsShowAddresses.Classes.Set("active", DnsAddressPane.IsVisible);
        RenderDnsActions();
    }

    private void RenderDnsActions()
    {
        DnsListFlags.IsVisible = DnsDestination.IsVisible && DnsListExit.SelectedItem is string { Length: > 0 };
        DnsListReject.IsEnabled = DnsListAuto.IsChecked == true;
        if (!DnsListReject.IsEnabled) DnsListReject.IsChecked = false;
        var fields = CurrentDnsFields();
        var readOnly = DnsReadOnly(editingList);
        bool dirty = fields != originalDnsFields;
        bool discard = afterDnsDiscard != null;
        DnsListActions.IsVisible = readOnly == null && !discard && (!DnsAddressPane.IsVisible || dirty);
        DnsListDelete.IsVisible = editingList != null && !dirty;
        DnsListStage.IsVisible = !DnsListDelete.IsVisible;
        var count = DnsIncludes.IsVisible && !dirty ? editingList?.Includes.Count(DnsRouteMove.IsIPv4) ?? 0 : 0;
        DnsToRoutes.IsVisible = count > 0;
        DnsToRoutes.Content = T("DnsToRoutes") + (count == 0 ? "" : $" · {count}");
        DnsToRoutes.IsEnabled = count > 0 && editingList?.Route != null;
        ToolTip.SetTip(DnsToRoutes, T(editingList?.Route == null ? "DnsMoveNoExit" : "DnsMoveIPv4Hint"));
        DnsReset.IsVisible = dirty;
        DnsListStage.IsEnabled = dirty && readOnly == null && !discard;
        DnsDiscardActions.IsVisible = discard;
        DnsListIssue.Text = discard ? T("DnsDiscardQuestion") : readOnly != null ? T(readOnly) : dnsListIssue ?? "";
        DnsListIssue.IsVisible = DnsListIssue.Text.Length > 0;
        DnsListHint.IsVisible = !DnsListIssue.IsVisible;
        DnsListHint.Text = T(DnsAddressPane.IsVisible ? "DnsAddressesHint" :
            DnsExcludes.IsVisible ? "DnsExceptionsHint" : "DnsListHint");

        static int Count(string text) => text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Length;
        DnsShowIncludes.Content = $"{T("DnsEntries")} · {Count(fields.Includes)}";
        DnsShowExcludes.Content = $"{T("DnsListExcludes")} · {Count(fields.Excludes)}";
        DnsShowAddresses.Content = T("DnsAddresses");
        DnsShowAddresses.IsEnabled = editingList != null;
    }

    private void RenderDnsEditor()
    {
        var editable = DnsReadOnly(editingList) == null;
        DnsListName.IsReadOnly = DnsIncludes.IsReadOnly = DnsExcludes.IsReadOnly = !editable;
        DnsDestination.IsVisible = editingList?.Unsupported != "DnsListComplexRoute";
        DnsListExit.IsEnabled = DnsListFlags.IsEnabled = editable;
        RenderDnsActions();
        if (editingList != null) RenderDnsAddresses(editingList, dnsListCounters?.GetValueOrDefault(editingList.Id));
    }

    private void StageDnsList(bool delete)
    {
        if (!OnDnsTab || !CanChangeDnsList || !DnsListActions.IsVisible || !DnsListEditor.IsVisible ||
            draft == null || DnsListExit.SelectedItem == null || delete && (editingList == null || !DnsListDelete.IsVisible)) return;
        var fields = CurrentDnsFields();
        var issue = draft.StageDnsList(editingList?.Id, fields.Name, fields.Includes, fields.Excludes, fields.Route, delete);
        if (issue == null) { OpenDraft(); return; }
        dnsListIssue = issue == "DnsListInvalidEntry" ? LocateDnsError() : T(issue);
        if (issue is "DnsListInvalidName" or "DnsListDuplicate") DnsListName.Focus();
        RenderDnsActions();
    }

    private string LocateDnsError()
    {
        var included = new HashSet<string>();
        foreach (var field in new[] { DnsIncludes, DnsExcludes })
        {
            var lines = (field.Text ?? "").Split('\n');
            if (field == DnsIncludes && lines.All(string.IsNullOrWhiteSpace))
            {
                ShowDnsEntries(field);
                field.Focus();
                return T("DnsRequired");
            }
            int start = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                var value = lines[i].Trim();
                if (value.Length > 0)
                {
                    string? error = null;
                    try
                    {
                        var entry = DnsRouteList.Normalize(value);
                        if (field == DnsIncludes) included.Add(entry);
                        else if (included.Contains(entry)) error = "DnsOverlap";
                    }
                    catch (InvalidDataException) { error = "DnsBadLine"; }
                    if (error != null)
                    {
                        ShowDnsEntries(field);
                        field.Focus();
                        field.SelectionStart = start;
                        field.SelectionEnd = start + lines[i].TrimEnd('\r').Length;
                        return string.Format(culture, T(error), i + 1);
                    }
                }
                start += lines[i].Length + 1;
            }
        }
        return T("DnsListInvalidEntry");
    }

    private PlanRow FormatDnsList(DnsRoutePlan plan)
    {
        var action = plan.After == null ? "DnsListDelete" : plan.Before == null ? "DnsListCreate" : "DnsListEdit";
        var list = plan.After ?? plan.Before!;
        string Route(DnsRouteList value) => value.Route == null ? T("DnsListNone") : ExitLabel(value.Route.Interface);
        var title = $"{T(action)} · {list.Name} · " + (plan.Before != null && plan.After != null &&
            plan.Before.Route?.Interface != plan.After.Route?.Interface ? $"{Route(plan.Before)} → {Route(plan.After)}" : Route(list));
        var commands = string.Join('\n', plan.Steps.Select(step => step.Command).Append("system configuration save"));
        if (plan.Move == null && (plan.After == null || draft?.DnsServiceName != null && plan.Before != null))
            commands = T("DnsListIncludes") + " · " + string.Join(", ", list.Includes) + "\n" +
                (list.Excludes.Count == 0 ? "" : T("DnsListExcludes") + " · " + string.Join(", ", list.Excludes) + "\n") +
                "\n" + commands;
        if (draft?.DnsServiceName is { } service)
        {
            title = $"DNS ({list.Includes.Count}) · {title}";
            if (draft.Rebuild is { } rebuild)
            {
                var addresses = FormatServiceRebuild(rebuild);
                title = $"IPv4 · {addresses.Description}\n{title}";
                commands = addresses.Commands + "\n\n" + commands;
            }
            else if (ServiceProfile.DisplayLabel(service) != list.Name)
                title = $"{ServiceProfile.DisplayLabel(service)} · {title}";
        }
        else if (plan.Move is { } move)
        {
            var label = T(move.ToDns ? "RoutesToDns" : "DnsToRoutes");
            title = $"{label} · {list.Name} · {Route(list)} · IPv4 × {move.Steps.Length}";
            var info = T(move.ToDns ? (plan.Before == null ? "DnsMoveCreate" : "DnsMoveAppend") :
                (plan.After == null ? "DnsMoveRemove" : "DnsMoveKeep"));
            if (move.ToDns && move.Steps.Any(s => s.Route.Fields.Comment.Length > 0))
                info += "\n" + T("DnsMoveComments");
            commands = info + "\n\n" + commands;
        }
        return new(0, title, commands, T("Undo"));
    }
}
