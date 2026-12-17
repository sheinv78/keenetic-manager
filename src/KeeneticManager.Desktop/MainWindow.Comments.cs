using System.Net;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private readonly NetworkRegistry registry = new();
    private CancellationTokenSource? registryRead;
    private AnalysisRow? selectedComment;
    private readonly HashSet<int> commentLines = [];

    private void SetCommentMark(StaticRoute route, bool marked)
    {
        if (marked) commentLines.Add(route.Line);
        else commentLines.Remove(route.Line);
        UpdateCommentCount();
    }

    private void UpdateCommentCount()
    {
        ClearComments.IsEnabled = StageComments.IsEnabled = commentLines.Count > 0;
        StageComments.Content = string.Format(culture, T("StageComments"), commentLines.Count);
    }

    private void MarkComments(object? sender, RoutedEventArgs args)
    {
        foreach (var row in AnalysisRows.Items.OfType<AnalysisRow>())
            if (row.CommentChoice is { } choice) choice.IsMarked = sender == SelectComments;
    }

    private void StageSuggestedComments(object? sender, RoutedEventArgs args)
    {
        if (comments == null || selectedComment != null || !CanEditServices || draft == null) return;
        var single = (sender as Button)?.DataContext as SelectableRoute;
        var selected = AnalysisRows.Items.OfType<AnalysisRow>()
            .Where(row => sender == StageComments ? row.CommentChoice?.IsMarked == true : single != null && row.CommentChoice == single)
            .Select(row => (row.Route, row.Explanation)).ToArray();
        if (!draft.StageComments(selected))
        {
            CatalogStatus.Text = T("UnsupportedSelection");
            return;
        }
        commentLines.ExceptWith(selected.Select(item => item.Route.Line));
        OpenDraft();
    }

    private void CloseCommentEditor()
    {
        registryRead?.Cancel();
        registryRead = null;
        selectedComment = null;
        CommentEditor.IsVisible = false;
        RenderBackButton();
    }

    private void DismissComment(object? sender, RoutedEventArgs args) => CloseCommentEditor();

    private void InspectAnalysisRow(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: AnalysisRow { CanInspect: true } row }) return;
        if (row.Merge is { } merge)
        {
            if (CanEditServices && rangePaths != null && draft!.StageMerge(merge, rangePaths)) OpenDraft();
            else CatalogStatus.Text = T("MergeSeparate");
            return;
        }
        if (comments == null) return;
        CloseCommentEditor();
        selectedComment = row;
        var network = IPNetwork.Parse(row.Route.Network);
        CommentTarget.Text = $"{T("Line")} {row.Route.Line} · {row.DisplayTable} · {row.Route.Network} · {row.DisplayExit}";
        CloseEditor.Content = T("CloseComment");
        LookupNetwork.Content = string.Format(culture, T("QueryRegistries"), network.BaseAddress);
        LookupNetwork.IsVisible = row.Unknown && NetworkRegistry.IsPublic(network);
        LookupNetwork.IsEnabled = true;
        RegistryStatus.Text = row.Unknown && !LookupNetwork.IsVisible ? T("PrivateNetwork") : row.Evidence;
        CommentInput.Watermark = T("Comment");
        MatchChoice.ItemsSource = row.Choices;
        MatchChoice.SelectedIndex = -1;
        MatchChoice.IsVisible = row.Choices.Length > 1;
        MatchChoice.PlaceholderText = T("ChooseMatch");
        var invalid = !row.Unknown && !RouteDraft.IsValidComment(row.Explanation);
        CommentInput.Text = row.Unknown || invalid ? "" : row.Explanation;
        StageCommentButton.Content = T("StageAddition");
        StageCommentButton.IsEnabled = CanEditServices && draft!.CanComment(row.Route);
        CommentHint.Text = StageCommentButton.IsEnabled
            ? T(invalid ? "InvalidComment" : "CommentReplaceWarning")
            : T(draft == null ? "FilePreview" : draft.Changes.Any(c => c.Route.Line == row.Route.Line) ? "Planned" : "UnsupportedComment");
        CommentEditor.IsVisible = true;
        RenderBackButton();
    }

    private async void LookupNetworkClick(object? sender, RoutedEventArgs args)
    {
        if (selectedComment is not { Unknown: true } row || registryRead != null) return;
        var network = IPNetwork.Parse(row.Route.Network);
        if (!NetworkRegistry.IsPublic(network)) return;
        using var request = new CancellationTokenSource();
        registryRead = request;
        LookupNetwork.IsEnabled = false;
        RegistryStatus.Text = T("ServiceLoading");
        try
        {
            var result = await registry.LookupAsync(network, request.Token);
            if (request.IsCancellationRequested) return;
            string scope(bool full) => T(full ? "WholeRange" : "PartialCoverage");
            var registration = result.Block is { } block
                ? $"{block.Registry} · {block.Name} · {block.First} – {block.Last} · {scope(block.CoversRoute)}"
                : T("RegistryMissing");
            var bgp = result.Bgp is { } announcement
                ? $"{announcement.Prefix} · {announcement.Origins} · {scope(announcement.CoversRoute)}"
                : T("RegistryMissing");
            RegistryStatus.Text = $"{result.CheckedAt.ToLocalTime().ToString("g", culture)} · RDAP · {registration}\nRIPEstat · {bgp}";
            if (result.Block is { CoversRoute: true } owner && string.IsNullOrWhiteSpace(CommentInput.Text))
                CommentInput.Text = string.Format(culture, T("NetworkLabel"), owner.Name);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (registryRead == request)
            {
                registryRead = null;
                LookupNetwork.IsEnabled = true;
            }
        }
    }

    private void StageSelectedComment(object? sender, RoutedEventArgs args)
    {
        if (selectedComment == null || !CanEditServices || draft == null) return;
        if (!draft.StageComment(selectedComment.Route, CommentInput.Text?.Trim() ?? ""))
        {
            CommentHint.Text = T("InvalidComment");
            return;
        }
        commentLines.Remove(selectedComment.Route.Line);
        OpenDraft();
    }
}
