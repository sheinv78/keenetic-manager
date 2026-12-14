namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private string? sessionCachePath;
    private string? offlineCachePath;
    private Task cacheWrite = Task.CompletedTask;
    private bool ViewingCache => snapshotMessage == "FromRouteCache";

    private string? SelectedCachePath() =>
        TryInputAddress(out var endpoint) && !string.IsNullOrWhiteSpace(UserName.Text) &&
        (SelectedRouter == null || MatchesInput(SelectedRouter))
            ? RouteCache.FileFor(addressFile, SelectedRouter?.Id, endpoint!, UserName.Text) : null;

    private void RenderCacheButton()
    {
        OpenRouteCache.Content = T("OpenRouteCache");
        OpenRouteCache.IsVisible = !connected && session == null && connectionCancellation == null &&
            File.Exists(SelectedCachePath());
        OpenRouteCache.IsEnabled = !openingFile && !profileBusy && !Observing && VisiblePlan is null or { PlanCount: 0 };
        RouteCacheWarning.Text = T("RouteCacheWriteFailed");
    }

    private void SaveRouteCache()
    {
        if (sessionCachePath is not { } path || report == null || snapshotTime == null) return;
        var snapshot = new RouteCache(snapshotTime.Value, report, activeReadAt, activeRows);
        cacheWrite = WriteAsync(cacheWrite);

        async Task WriteAsync(Task previous)
        {
            await previous;
            try
            {
                await Task.Run(() => snapshot.Save(path));
                RouteCacheWarning.IsVisible = false;
            }
            catch (Exception ex) when (RouteCache.IsStorageError(ex)) { RouteCacheWarning.IsVisible = true; }
            RenderCacheButton();
        }
    }

    private async Task OpenRouteCacheAsync()
    {
        if (!OpenRouteCache.IsVisible || !OpenRouteCache.IsEnabled || SelectedCachePath() is not { } path ||
            !TryInputAddress(out var endpoint)) return;
        openingFile = true;
        UpdatePlanView();
        try
        {
            await cacheWrite;
            var snapshot = await Task.Run(() => RouteCache.Read(path));
            if (path != SelectedCachePath() || connected || session != null || VisiblePlan?.PlanCount > 0) return;
            ResetRouteSession();
            ResetRanges();
            ResetComments();
            configurationText = null;
            configurationVisible = false;
            ConfigurationText.Text = "";
            offlineCachePath = path;
            fileName = endpoint!.GetLeftPart(UriPartial.Authority);
            snapshotMessage = "FromRouteCache";
            snapshotTime = snapshot.ReadAt.ToLocalTime();
            report = snapshot.Report;
            repeatCount = report.Routes.Count(r => r.FirstOccurrence.HasValue);
            activeRows = snapshot.Active;
            activeReadAt = snapshot.ActiveAt?.ToLocalTime();
            notice = null;
            Search.Text = "";
            Duplicates.IsChecked = false;
            ShowPage("routes");
        }
        catch (Exception ex) when (RouteCache.IsStorageError(ex)) { connectionMessage = "RouteCacheReadFailed"; }
        finally
        {
            openingFile = false;
            Translate();
        }
    }
}
