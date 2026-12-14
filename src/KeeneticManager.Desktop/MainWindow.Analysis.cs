using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? commentRead;
    private CommentReport? comments;
    private bool catalogUnavailable;

    internal sealed record AnalysisRow(StaticRoute Route, string Source, string Table, string Metric,
        string Explanation, string Evidence = "", string Details = "", string? EditLabel = null, bool Unknown = false)
    {
        public string DisplayNetwork { get; init; } = Route.Network;
        public string DisplayExit { get; init; } = Route.Fields.DisplayExit;
        public string DisplayTable => RouterText.ForDisplay(Table);
        public string DisplaySource => RouterText.ForDisplay(Source);
        public string[] Choices { get; init; } = [];
        public RouteMerge? Merge { get; init; }
        public SelectableRoute? CleanupChoice { get; init; }

        public bool CanSelectCleanup => CleanupChoice != null;
        public bool CanInspect => EditLabel != null;
        public bool HasEvidence => Evidence.Length != 0;
    }

    private void ResetComments()
    {
        CloseCommentEditor();
        commentRead?.Cancel();
        commentRead = null;
        comments = null;
        catalogUnavailable = false;
    }

    private async Task ToggleCommentsAsync()
    {
        if (configurationText is not { } snapshot || commentRead != null || catalog == null && updateRequest != null) return;
        if (comments != null)
        {
            ResetComments();
            RenderAnalysis();
            return;
        }

        using var request = new CancellationTokenSource();
        commentRead = request;
        catalogUnavailable = false;
        RenderCatalogStatus();
        RenderRangeControls();
        try
        {
            var snapshotCatalog = catalog ?? await downloadCatalog(request.Token);
            request.Token.ThrowIfCancellationRequested();
            var profiles = snapshotCatalog.Profiles;
            var result = await Task.Run(() => CommentReport.Read(new StringReader(snapshot), profiles, request.Token), request.Token);
            if (!request.IsCancellationRequested && ReferenceEquals(snapshot, configurationText))
            {
                if (catalog == null) AcceptCatalog(snapshotCatalog);
                comments = result;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            if (!request.IsCancellationRequested) catalogUnavailable = true;
        }
        finally
        {
            if (commentRead == request)
            {
                commentRead = null;
                RenderServices();
                RenderAnalysis();
            }
        }
    }

    private void RenderCatalogStatus()
    {
        SuggestComments.IsEnabled = configurationText != null && commentRead == null && (catalog != null || updateRequest == null);
        SuggestComments.Content = T(commentRead != null ? "ServiceLoading" : comments == null ? "SuggestComments" : "ShowConflicts");
        CatalogStatus.IsVisible = configurationText != null;
        CatalogStatus.Text = catalogUnavailable ? T("CatalogUnavailable") : CatalogInfo;
        AnalysisReason.Text = T(comments == null ? "Reason" : "SuggestedComment");
    }

    private void RenderAnalysis()
    {
        CloseCommentEditor();
        RenderOptimization();
        if (!RouteDiagnostics.IsVisible)
        {
            AnalysisRows.ItemsSource = null;
            return;
        }
        RenderCatalogStatus();
        RenderRangeControls();
        if (RouteTabs.SelectedIndex != 2 || configurationText == null)
        {
            AnalysisRows.ItemsSource = null;
            AnalysisStatus.Text = T("Initial");
            return;
        }

        if (comments != null)
        {
            AnalysisStatus.Text = string.Format(culture, T("CommentSummary"), fileName, comments.Rows.Count,
                comments.Rows.Count(row => row.Matches.Count != 0), comments.Skipped, comments.Rows.Count(row => row.Matches.Count > 1));
            AnalysisRows.ItemsSource = comments.Rows.Select(CommentRow).ToArray();
            return;
        }

        if (adjacentReport != null)
        {
            RenderAdjacentRows(adjacentReport);
            return;
        }

        if (nestedReport != null)
        {
            RenderNestedRows(nestedReport);
            return;
        }

        var result = RouteAnalysis.Read(new StringReader(configurationText));
        AnalysisStatus.Text = string.Format(culture, T("AnalysisSummary"), fileName, result.Findings.Count, result.Skipped);
        AnalysisRows.ItemsSource = result.Findings.Select(finding => new AnalysisRow(finding.Route, finding.Source,
            finding.Policy ?? T("MainTable"), finding.Metric?.ToString(culture) ?? "—",
            string.Format(culture, T(finding.Reason.ToString()), finding.ReferenceLine))).ToArray();
    }

    private AnalysisRow CommentRow(CommentSuggestion row)
    {
        var choices = row.Matches.Select(match =>
            match.Kind == CoverageKind.PartialCoverage ? string.Format(culture, T("PartialLabel"), match.Name) : match.Name).ToArray();
        var label = choices.Length == 0 ? T("NoServiceMatch") : string.Join(" + ", choices);
        return new(row.Route, row.Source, row.Policy ?? T("MainTable"), row.Metric?.ToString(culture) ?? "—", label,
            string.Join(Environment.NewLine, row.Matches.Select(FormatMatch)),
            string.Join(Environment.NewLine, row.Matches.Select(match => match.Name + " · " + string.Join(", ", match.Networks))), T("InspectComment"), row.Matches.Count == 0) { Choices = choices };
    }

    private string FormatMatch(ServiceMatch match)
    {
        var value = 100m * match.Covered / match.Total;
        var percent = value.ToString("0.##", culture);
        if (value is > 99.99m and < 100m) percent = ">" + 99.99m.ToString(culture);
        if (value < 0.01m) percent = "<" + 0.01m.ToString(culture);
        var ranges = string.Join(", ", match.Networks.Take(3));
        if (match.Networks.Count > 3)
            ranges += " … " + string.Format(culture, T("MorePrefixes"), match.Networks.Count - 3);
        return $"{match.Name} · {T(match.Kind.ToString())} · {percent}% ({match.Covered}/{match.Total}) · {ranges}";
    }
}
