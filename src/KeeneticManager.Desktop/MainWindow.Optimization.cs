using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private sealed record ExitSavings(string Interface, string Counts, string Reduction);

    private CancellationTokenSource? optimizationRead;
    private RouteDraft? optimizationPreview;
    private RouteDraft? optimizationSource;
    private string? optimizationResult;

    private void InitializeOptimization()
    {
        ToggleDiagnostics.Click += (_, _) =>
        {
            ResetOptimization();
            RouteDiagnostics.IsVisible = true;
            RenderAnalysis();
        };
        BackToOptimization.Click += (_, _) =>
        {
            ResetComments();
            ResetRanges();
            ResetOptimization();
            RenderAnalysis();
        };
        RetryOptimization.Click += (_, _) =>
        {
            ResetOptimization();
            RenderOptimization();
        };
        StageOptimization.Click += (_, _) =>
        {
            if (optimizationPreview == null || draft != optimizationSource || !CanOptimize) return;
            draft = optimizationPreview;
            OpenDraft();
        };
    }

    private bool CanOptimize => CanEditServices && draft!.PlanCount == 0 && duplicatePreviews.Count == 0;

    private void ResetOptimization()
    {
        optimizationRead?.Cancel();
        optimizationRead = null;
        optimizationSource = optimizationPreview = null;
        optimizationResult = null;
        RouteDiagnostics.IsVisible = false;
    }

    private async Task CheckOptimizationAsync(RouteDraft source, RouterClient client)
    {
        using var request = new CancellationTokenSource();
        optimizationRead = request;
        optimizationSource = source;
        try
        {
            await Task.Yield();
            request.Token.ThrowIfCancellationRequested();
            var active = await client.ReadActiveRoutesAsync(request.Token);
            var preview = await Task.Run(() => source.PreviewOptimization(active, request.Token), request.Token);
            if (request.IsCancellationRequested || draft != source || client != session) return;
            optimizationPreview = preview;
            optimizationResult = active.Count == 0 ? "OptimizationFailed" :
                preview == null ? "OptimizationNone" : "OptimizationReady";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException)
        {
            if (!request.IsCancellationRequested) optimizationResult = "OptimizationFailed";
        }
        finally
        {
            if (optimizationRead == request)
            {
                optimizationRead = null;
                RenderOptimization();
            }
        }
    }

    private string OptimizationHintFor(ServiceRebuild plan) =>
        T(plan.Steps.All(step => step.Target == null) ? "OptimizationCovered" : "OptimizationPlanHint");

    private void RenderOptimization()
    {
        if (exiting || RouteTabs.SelectedItem != AnalysisTab || currentPage != "routes") return;
        ToggleDiagnostics.Content = T("RouteDiagnostics");
        BackToOptimization.Content = T("BackToOptimization");
        OptimizationView.IsVisible = !RouteDiagnostics.IsVisible;
        if (RouteDiagnostics.IsVisible) return;

        if (optimizationSource != null && draft != optimizationSource) ResetOptimization();
        var state = !connected || session == null || draft == null ? "OptimizationOffline" :
            draft.PlanCount != 0 || duplicatePreviews.Count != 0 ? "ServicePendingPlan" :
            draft.Report.Skipped > 0 ? "OptimizationIncomplete" :
            !CanOptimize ? "OptimizationUnavailable" : optimizationResult;
        if (state == null && optimizationRead == null) _ = CheckOptimizationAsync(draft!, session!);
        var plan = state == "OptimizationReady" ? optimizationPreview?.Rebuild : null;
        OptimizationProgress.IsVisible = optimizationRead != null;
        OptimizationTitle.Text = plan == null ? T(state ?? "OptimizationChecking")
            : string.Format(culture, T("OptimizationCounts"), plan.Before, plan.After);
        OptimizationHint.Text = plan != null ? OptimizationHintFor(plan) :
            T(state == "OptimizationNone" ? "OptimizationNoChanges" : "OptimizationExplanation");
        StageOptimization.Content = T("StageAddition");
        StageOptimization.IsVisible = OptimizationExits.IsVisible = plan != null;
        RetryOptimization.Content = T("RetryOptimization");
        RetryOptimization.IsVisible = optimizationRead == null && connected && state is not ("ServicePendingPlan" or "OptimizationIncomplete");
        OptimizationExits.ItemsSource = plan?.Steps.GroupBy(step => step.Route.Fields.Exit).Select(group =>
        {
            int before = draft!.Report.Routes.Count(route => route.Fields.Exit == group.Key);
            int saved = group.Count(step => step.Target == null) - group.Count(step => step.IsAddition);
            return new ExitSavings(ExitLabel(group.Key), $"{before} → {before - saved}", $"−{saved}");
        }).ToArray();
    }
}
