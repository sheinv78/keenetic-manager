using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private ApplyReview? journalReview;
    private bool JournalBlocked => journalReview?.Blocks == true;
    private bool CanApplyPlan => !JournalBlocked ||
        journalReview?.Tunnel is { } pending && draft?.PendingImport == pending;

    private async Task<ApplyReview?> InspectJournalAsync(RouterClient client, Uri address, string configuration,
        CancellationToken token, ApplyReview? approved = null)
    {
        var path = ApplyJournal.FileFor(addressFile, address);
        try
        {
            if (approved == null)
            {
                try { File.GetAttributes(path); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            }
            using var journal = new ApplyJournal(path);
            return await journal.InspectAsync(client, configuration, token, approved);
        }
        catch (Exception ex) when (ApplyJournal.StorageFailure(ex)) { return new("JournalUnavailable"); }
        catch (RouterException ex) when (ex.Kind != RouterError.AuthenticationFailed) { return new("JournalReadFailed"); }
    }

    private void UpdateJournalNotice()
    {
        JournalNotice.IsVisible = connected && journalReview != null &&
            !(journalReview.Tunnel != null && (currentPage == "vpn" || draft?.PendingImport != null));
    }

    private void RenderJournal(bool busy, int count)
    {
        var review = connected ? journalReview : null;
        UpdateJournalNotice();
        JournalNotice.Text = review == null ? "" : T(review.Message);
        bool canReview = review?.Id != null && count == 0;
        JournalOpen.Content = T("JournalOpen");
        JournalOpen.IsVisible = canReview && currentPage != "plan";
        JournalOpen.IsEnabled = !busy && connectionCancellation == null;
        JournalCommands.IsVisible = canReview && review!.Commands != null;
        JournalCommands.Text = JournalCommands.IsVisible ? string.Join('\n', review!.Commands!) : "";
        PlanList.IsVisible = !JournalCommands.IsVisible;
        JournalConfirm.Content = T(review?.Commands == null ? "JournalAcknowledge" : "JournalConfirm");
        JournalConfirm.IsVisible = canReview;
        JournalConfirm.IsEnabled = canReview && !busy && !recoveryPending && connectionCancellation == null;
        if (canReview) PlanSummary.Text = T(review!.Commands == null ? "JournalKeepCurrent" : "JournalNoSave");
    }

    private async Task ConfirmJournalAsync()
    {
        if (!connected || session is not { } client || draft is not { PlanCount: 0, Address: { } address } current ||
            currentPage != "plan" || journalReview is not { Id: not null } approved || !JournalConfirm.IsEnabled ||
            duplicatePreviews.Count != 0 || applyCancellation != null || connectionCancellation != null ||
            Observing || recoveryPending) return;
        using var stop = new CancellationTokenSource();
        applyCancellation = stop;
        UpdatePlanView();
        try
        {
            journalReview = await Task.Run(() => InspectJournalAsync(client, address, current.Baseline, stop.Token, approved));
            ResetActiveRoutes();
            ResetRanges();
            ResetComments();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (ex.Kind == RouterError.AuthenticationFailed) EndExpiredSession(client);
            else journalReview = new("JournalReadFailed");
        }
        finally
        {
            applyCancellation = null;
            if (stop.IsCancellationRequested) client.Dispose();
            Translate();
        }
    }
}
