using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? rangeRead;
    private NestedRouteReport? nestedReport;
    private AdjacentRouteReport? adjacentReport;
    private IReadOnlyList<ActiveRoute>? rangePaths;
    private DateTimeOffset? rangeCheckedAt;
    private bool rangeReadFailed;

    private void ResetRanges()
    {
        rangeRead?.Cancel();
        rangeRead = null;
        nestedReport = null;
        adjacentReport = null;
        rangePaths = null;
        rangeCheckedAt = null;
        rangeReadFailed = false;
        cleanupLines.Clear();
        ReviewLabels.IsChecked = false;
        OnlyCandidates.IsChecked = false;
    }

    private async Task ToggleRangesAsync(bool adjacent)
    {
        if (configurationText is not { } snapshot || commentRead != null || rangeRead != null) return;
        if (nestedReport != null || adjacentReport != null)
        {
            ResetRanges();
            RenderAnalysis();
            return;
        }

        using var request = new CancellationTokenSource();
        rangeRead = request;
        var client = connected ? session : null;
        RenderRangeControls();
        try
        {
            IReadOnlyList<ActiveRoute>? active = null;
            DateTimeOffset? checkedAt = null;
            if (client != null)
            {
                try
                {
                    active = await client.ReadActiveRoutesAsync(request.Token);
                    checkedAt = DateTimeOffset.Now;
                }
                catch (RouterException) { /* Для просмотра остаётся снимок настроенных маршрутов. */ }
            }
            var report = await Task.Run(() => adjacent
                ? (Nested: (NestedRouteReport?)null, Adjacent: AdjacentRouteReport.Read(new StringReader(snapshot), active))
                : (Nested: NestedRouteReport.Read(new StringReader(snapshot), active), Adjacent: (AdjacentRouteReport?)null),
                request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(snapshot, configurationText)) return;
            (nestedReport, adjacentReport) = report;
            rangePaths = active;
            rangeCheckedAt = checkedAt;
            rangeReadFailed = client != null && active == null;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (rangeRead == request)
            {
                rangeRead = null;
                RenderAnalysis();
            }
        }
    }

    private void RenderRangeControls()
    {
        RenderBackButton();
        CheckNested.Content = T(rangeRead != null ? "ServiceLoading" : nestedReport == null ? "NestedCheck" : "ShowConflicts");
        CheckNested.IsEnabled = configurationText != null && rangeRead == null && commentRead == null;
        CheckNested.IsVisible = comments == null && adjacentReport == null;
        CheckAdjacent.IsVisible = comments == null && nestedReport == null;
        CheckAdjacent.IsEnabled = CheckNested.IsEnabled;
        CheckAdjacent.Content = T(rangeRead != null ? "ServiceLoading" : adjacentReport == null ? "AdjacentCheck" : "ShowConflicts");
        AnalysisNetwork.Text = T(adjacentReport == null ? "Network" : "CombinedNetwork");
        SuggestComments.IsVisible = nestedReport == null && adjacentReport == null && rangeRead == null;
        CleanupActions.IsVisible = nestedReport != null && rangePaths != null && CanEditServices && draft!.PlanCount == 0;
        OnlyCandidates.Content = T("OnlyCandidates");
        OnlyCandidates.IsVisible = (nestedReport != null || adjacentReport != null) && rangeCheckedAt.HasValue;
    }

    private void RenderAdjacentRows(AdjacentRouteReport report)
    {
        AnalysisStatus.Text = string.Format(culture, T("AdjacentSummary"), fileName, report.Rows.Count,
            report.Rows.Count(row => row.Reason == MergeReason.MergeCandidate), report.Savings, report.Skipped);
        CatalogStatus.Text = rangeCheckedAt.HasValue
            ? string.Format(culture, T("AdjacentChecked"), rangeCheckedAt.Value.ToString("T", culture))
            : T(rangeReadFailed ? "ActiveReadError" : "NestedOffline");
        if (draft?.PlanCount > 0) CatalogStatus.Text += " " + T("MergeSeparate");
        AnalysisRows.ItemsSource = report.Rows
            .Where(row => OnlyCandidates.IsChecked != true || row.Reason == MergeReason.MergeCandidate)
            .Select(row => new AnalysisRow(row.Sources[0],
                string.Join(Environment.NewLine, row.Sources.Select(route => $"{route.Line} · {route.Network} · {route.Parameters}")),
                row.Policy ?? T("MainTable"), row.Metric?.ToString(culture) ?? "—", T(row.Reason.ToString()),
                EditLabel: row.Reason == MergeReason.MergeCandidate && CanEditServices && draft!.PlanCount == 0 &&
                    draft.Interfaces.Contains(row.Sources[0].Fields.Exit) ? T("StageAddition") : null)
            {
                Merge = row,
                DisplayNetwork = row.Network,
                DisplayExit = row.Sources.All(route => route.Fields.Exit == row.Sources[0].Fields.Exit)
                    ? row.Sources[0].Fields.DisplayExit : "—"
            }).ToArray();
    }

    private readonly HashSet<int> cleanupLines = [];

    private void SetCleanupMark(StaticRoute route, bool selected)
    {
        if (selected) cleanupLines.Add(route.Line);
        else cleanupLines.Remove(route.Line);
        UpdateCleanupCount();
    }

    private void UpdateCleanupCount()
    {
        ClearCleanup.IsEnabled = PreviewCleanup.IsEnabled = cleanupLines.Count > 0;
        PreviewCleanup.Content = string.Format(culture, T("CleanupStage"), cleanupLines.Count);
    }

    private void MarkCleanup(bool selected)
    {
        foreach (var row in AnalysisRows.Items.OfType<AnalysisRow>())
            if (row.CleanupChoice is { } choice) choice.IsMarked = selected;
    }

    private void PreviewSelectedCleanup()
    {
        if (!CanEditServices || rangePaths == null || nestedReport == null || cleanupLines.Count == 0) return;
        if (draft!.StageCleanup(cleanupLines, rangePaths, ReviewLabels.IsVisible && ReviewLabels.IsChecked == true))
            OpenDraft();
        else CatalogStatus.Text = T("CleanupBlocked");
    }

    private void RenderNestedRows(NestedRouteReport report)
    {
        ReviewLabels.Content = T("CleanupReview");
        ReviewLabels.IsVisible = OnlyCandidates.IsChecked != true && report.Rows.Any(row => row.Reason == NestingReason.ParentLabelOnly);
        var review = ReviewLabels.IsVisible && ReviewLabels.IsChecked == true;
        SelectCleanup.Content = T("CleanupSelect");
        ClearCleanup.Content = T("CleanupClear");
        var eligible = report.Rows.Where(row => CleanupActions.IsVisible &&
            (row.Reason == NestingReason.RemovalCandidate || review && row.Reason == NestingReason.ParentLabelOnly) &&
            draft!.Interfaces.Contains(row.Route.Fields.Exit)).Select(row => row.Route.Line).ToHashSet();
        cleanupLines.IntersectWith(eligible);
        SelectCleanup.IsEnabled = eligible.Count != 0;
        UpdateCleanupCount();
        AnalysisStatus.Text = string.Format(culture, T("NestedSummary"), fileName, report.Rows.Count,
            report.PairCount, report.CandidateCount, report.Skipped);
        CatalogStatus.Text = rangeCheckedAt.HasValue
            ? string.Format(culture, T("NestedChecked"), rangeCheckedAt.Value.ToString("T", culture),
                report.Rows.Count(row => row.Reason == NestingReason.ParentLabelOnly))
            : T(rangeReadFailed ? "ActiveReadError" : "NestedOffline");
        if (draft?.PlanCount > 0) CatalogStatus.Text += " " + T("MergeSeparate");
        AnalysisRows.ItemsSource = report.Rows
            .Where(row => OnlyCandidates.IsChecked != true || row.Reason == NestingReason.RemovalCandidate)
            .Select(row => new AnalysisRow(row.Route, row.Source, row.Policy ?? T("MainTable"),
                row.Metric?.ToString(culture) ?? "—", T(row.Reason.ToString()),
                string.Format(culture, T("NestedParent"), row.Parent.Line, row.Parent.Network, RouterText.ForDisplay(row.Parent.Parameters)))
            {

                CleanupChoice = eligible.Contains(row.Route.Line)
                    ? new SelectableRoute(row.Route, cleanupLines.Contains(row.Route.Line), SetCleanupMark) { Label = T("CleanupSelectRow") } : null
            })
            .ToArray();
    }
}
