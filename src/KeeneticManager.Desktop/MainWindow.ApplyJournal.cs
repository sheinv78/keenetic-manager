using Avalonia.Threading;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private ApplyReview? journalReview;
    private ApplyReview? displayedReview;
    private string? noticeJournalPath;
    private ApplyJournal.PendingKind noticeKind;
    private int? journalVerified;
    private bool ResumingRoutes => journalReview?.Resume != null && JournalResumeChoice.IsChecked == true;
    private string[]? JournalPreview => ResumingRoutes ? journalReview!.Resume!.Commands : journalReview?.Commands;
    private bool JournalBlocked => journalReview?.Blocks == true;
    private bool CanApplyPlan => !JournalBlocked ||
        journalReview?.Tunnel is { } pending && draft?.PendingImport == pending;

    private async void UpdatePendingNotice()
    {
        UpdateMaintenanceNoticeVisibility();
        var path = RouterLoginForm.IsVisible && connectionCancellation == null && TryInputAddress(out var address)
            ? ApplyJournal.FileFor(addressFile, address!) : null;
        if (path != noticeJournalPath)
        {
            noticeJournalPath = path;
            noticeKind = ApplyJournal.PendingKind.None;
            JournalPendingNotice.IsVisible = false;
            if (path != null && File.Exists(path))
            {
                var pending = await Task.Run(() => ApplyJournal.ReadPendingKind(path));
                if (exiting || !ReferenceEquals(noticeJournalPath, path)) return;
                noticeKind = pending;
            }
        }
        JournalPendingNotice.Classes.Set("warning", noticeKind == ApplyJournal.PendingKind.Other);
        JournalPendingNotice.Text = T(noticeKind == ApplyJournal.PendingKind.FirmwareUpdate ? "JournalFirmwareCheck" : "JournalPending");
        JournalPendingNotice.IsVisible = noticeKind != ApplyJournal.PendingKind.None;
    }

    private async Task<ApplyReview?> InspectJournalAsync(RouterClient client, Uri address, string configuration,
        CancellationToken token, ApplyReview? approved = null, Action<int>? verified = null,
        bool resume = false, Action<RouteDraft>? readback = null)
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
            try
            {
                var result = await journal.InspectAsync(client, configuration, token, approved, verified, resume, readback);
                if (approved == null) return result;
                if (result == null) return new("JournalReadFailed");
                return result.Commands == null ? result : result with { Message = "JournalChanged" };
            }
            catch (RouterException ex) when (resume && ex.Kind == RouterError.TunnelUnavailable)
            {
                var current = await journal.InspectAsync(client, configuration, token);
                return current?.Resume == null ? current : current with { Message = "JournalTunnelUnavailable", Resume = null };
            }
        }
        catch (Exception ex) when (ApplyJournal.StorageFailure(ex)) { return new("JournalUnavailable"); }
        catch (RouterException ex) when (ex.Kind != RouterError.AuthenticationFailed)
        {
            return new("JournalReadFailed", ReadError: ex.Kind);
        }
    }

    private async Task<bool> ReviewUnconfirmedEnableAsync(RouterClient client, RouteDraft interrupted, CancellationToken token)
    {
        // До первого save исходный снимок ещё пригоден для сверки. InspectAsync заново
        // читает running, таймер и startup. Без одобрения он не отправляет команд.
        PlanSummary.Text = T("CheckingSnapshot");
        RouteDraft? confirmed = null;
        try
        {
            var review = await Task.Run(() => InspectJournalAsync(client, interrupted.Address!,
                interrupted.SavedBaseline, token, readback: snapshot => confirmed = snapshot));
            token.ThrowIfCancellationRequested();
            if (client != session || interrupted != draft || confirmed == null ||
                review is not { Message: "JournalOriginal" }) return false;
            journalReview = review;
            ResetActiveRoutes();
            ResetRanges();
            ResetComments();
            planMessage = lastCommand = null;
            SetRouterSnapshot(confirmed);
            ShowPage("vpn");
            vpnMessage = "VpnGuardReviewed";
            return true;
        }
        catch (RouterException) { return false; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }

    private async Task ReviewInterruptedTunnelAsync(RouterClient client, RouteDraft interrupted,
        bool saving, CancellationToken token)
    {
        var cancelling = interrupted.DiscardImport != null;
        var toggle = interrupted.TunnelState;
        interrupted.Undo(0);
        planOrigin = null;
        ResetActiveRoutes();
        journalReview = new("JournalReadFailed");
        PlanSummary.Text = T("CheckingSnapshot");
        try
        {
            // После попытки сохранения снимок плана уже может быть устаревшим. Как при
            // ручном обновлении, читаем startup до и после running в том же сеансе.
            var saved = saving ? await client.RefreshStartupConfigurationAsync(token) : interrupted.SavedBaseline;
            RouteDraft? confirmed = null;
            var review = await Task.Run(() => InspectJournalAsync(client, interrupted.Address!, saved, token,
                readback: snapshot => confirmed = snapshot));
            token.ThrowIfCancellationRequested();
            if (client != session || interrupted != draft || review == null) return;
            journalReview = review;
            if (confirmed == null || review.Blocks || review.Message == "JournalOriginal" && !cancelling) return;
            ResetRanges();
            ResetComments();
            planMessage = lastCommand = vpnMessage = vpnDetail = null;
            SetRouterSnapshot(confirmed);
            if (toggle != null && review.Message == "JournalSaved")
            {
                vpnMessage = toggle.Enable ? "VpnSwitchedOn" : "VpnSwitchedOff";
                vpnDetail = toggle.Tunnel.Label;
            }
            ShowPage("vpn");
        }
        catch (RouterException ex) when (ex.Kind == RouterError.AuthenticationFailed) { EndExpiredSession(client); }
        catch (RouterException ex) { journalReview = new("JournalReadFailed", ReadError: ex.Kind); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void UpdateJournalNotice()
    {
        var warning = JournalBlocked || journalReview?.CheckTimer == true;
        JournalNotice.Classes.Set("warning", warning);
        JournalNotice.IsVisible = connected && journalReview != null && journalVerified == null &&
            (warning || draft?.PlanCount == 0) &&
            !(journalReview.Tunnel != null && (currentPage == "vpn" || draft?.PendingImport != null));
        JournalRefresh.IsVisible = JournalNotice.IsVisible && currentPage != "router" && draft?.PlanCount == 0 &&
            journalReview?.Message is "JournalReadFailed" or "JournalConflict" or "JournalTunnelSaving" or "JournalSaveUnconfirmed"
                or "ClientPlanUnconfirmed" or "ClientSaveUnconfirmed"
                or "JournalFilePending" or "JournalFirmwarePending" or "JournalFirmwareBusy" or "JournalFileUnconfirmed"
                or "JournalAwaitingCommit" or "JournalCommitWeb" or "JournalCommitChanged" or "JournalCommitUnconfirmed"
                or "FailSafePending";
    }

    private void RenderJournal(bool busy, int count)
    {
        var review = connected ? journalReview : null;
        UpdateJournalNotice();
        if (displayedReview != review)
        {
            JournalRestoreChoice.IsChecked = true;
            displayedReview = review;
        }
        JournalNotice.Text = review == null ? "" :
            T(review is { Resume: not null, Message: "JournalRollback" } ? "JournalInterrupted" : review.Message);
        if (review?.TimerIssue is { } timerIssue)
        {
            var detail = T(timerIssue switch
            {
                FailSafeIssue.NoCountdown => "JournalTimerEnded",
                FailSafeIssue.TooShort => "JournalTimerShort",
                FailSafeIssue.Disabled => "JournalTimerDisabled",
                FailSafeIssue.Blocked => "VpnGuardBlocked",
                FailSafeIssue.Rollback => "VpnGuardRollback",
                FailSafeIssue.UnexpectedInterval => "VpnGuardInterval",
                _ => "JournalTimerInconsistent"
            });
            JournalNotice.Text = review.Message == "JournalCommitChanged"
                ? detail + " " + T("JournalCommitNotSent") : JournalNotice.Text + "\n" + detail;
        }
        else if (review?.ReadError is { } reason)
            JournalNotice.Text += "\n" + T(reason switch
            {
                RouterError.FailSafeUnavailable or RouterError.FailSafePending => "JournalTimerInvalid",
                RouterError.StateMismatch => "JournalSnapshotChanged",
                RouterError.Timeout => "TimeoutError",
                RouterError.NameResolutionFailed => "RouterDnsError",
                RouterError.Unreachable => "NetworkError",
                RouterError.CertificateError => remoteSession ? "RemoteCertificate" : "CertificateError",
                RouterError.AccessDenied => "PermissionError",
                _ => "RouterError"
            });
        if (review?.Difference is { } difference)
            JournalNotice.Text += "\n" + FormatSnapshotDifference(difference, journal: true);
        JournalRefresh.Content = T("RefreshRouter");
        JournalRefresh.IsEnabled = !busy && !editingConnection && !openingFile && connectionCancellation == null;
        if (review?.CheckTimer == true) JournalNotice.Text += " " + T("RemoteTimerLeft");
        bool canReview = review?.Id != null && count == 0;
        bool confirmSave = canReview && review?.Confirmation != null;
        bool resume = ResumingRoutes;
        JournalChoice.IsVisible = canReview && review!.Resume != null;
        JournalChoice.IsEnabled = !busy && connectionCancellation == null;
        JournalRestoreChoice.Content = T("JournalRestoreChoice");
        JournalResumeChoice.Content = T("JournalResumeChoice");
        if (JournalChoice.IsVisible && review?.Resume is { } continuation)
        {
            PlanTarget.Text += "\n" + (continuation.Transfer is { } transfer
                ? $"{ExitLabel(transfer.Source)} → {ExitLabel(transfer.Target)}" : T("JournalExclusivity"));
            PlanTarget.Text += " · " + string.Format(culture, T("JournalStepCounts"), review.Commands!.Length,
                continuation.Remaining);
        }
        JournalOpen.Content = T(confirmSave ? "JournalCommitOpen" : "JournalOpen");
        JournalOpen.IsVisible = canReview && currentPage != "plan";
        JournalOpen.IsEnabled = !busy && connectionCancellation == null;
        JournalCommands.IsVisible = canReview && review!.Commands != null;
        JournalCommands.Text = JournalCommands.IsVisible ? string.Join('\n', JournalPreview!) : "";
        PlanList.IsVisible = !JournalCommands.IsVisible;
        JournalConfirm.Content = T(confirmSave ? "JournalCommitConfirm" : review?.Commands == null ? "JournalAcknowledge" :
            resume ? "JournalResumeConfirm" : "JournalConfirm");
        JournalConfirm.IsVisible = canReview;
        JournalConfirm.IsEnabled = canReview && !busy && !recoveryPending && connectionCancellation == null;
        JournalBatch.Content = T("JournalBatch");
        JournalBatch.IsVisible = canReview && !resume && review is { Batched: true, Commands.Length: > 1 };
        JournalBatch.IsEnabled = JournalConfirm.IsEnabled;
        if (confirmSave)
        {
            PlanList.ItemsSource = new[] { new PlanRow(0, T("JournalCommitAction"), RouterClient.CommitTimer, "") };
            PlanSummary.Text = T(journalVerified == null ? "JournalCommitReview" : "JournalCommitting");
            return;
        }
        if (canReview) PlanSummary.Text = T(review!.Commands == null ? "JournalKeepCurrent" :
            resume ? (journalVerified == null ? "JournalResumeWarning" : "JournalResuming") :
            journalVerified == null ? "JournalNoSave" : "JournalRestoring");
        if (canReview && review is { Protection: not TransferProtection.None } && journalVerified == null)
            PlanSummary.Text = T(resume ? "VpnRemoteConfirm" : "RemoteRestoreConfirm");
    }

    private async Task ConfirmJournalAsync()
    {
        if (!connected || session is not { } client || draft is not { PlanCount: 0, Address: { } address } current ||
            currentPage != "plan" || journalReview is not { Id: not null } approved || !JournalConfirm.IsEnabled ||
            duplicatePreviews.Count != 0 || applyCancellation != null || connectionCancellation != null ||
            Observing || recoveryPending) return;
        using var stop = new CancellationTokenSource();
        bool resume = ResumingRoutes;
        var request = approved with { Batched = approved.Batched && JournalBatch.IsChecked == true };
        applyCancellation = stop;
        if (approved.Commands != null || approved.Confirmation != null) journalVerified = 0;
        UpdatePlanView();
        UpdateReadProgress();
        void Verified(int completed) => Dispatcher.UIThread.Post(() =>
        {
            if (applyCancellation != stop) return;
            journalVerified = completed;
            UpdateReadProgress();
        });
        try
        {
            RouteDraft? snapshot = null;
            journalReview = await Task.Run(() => InspectJournalAsync(client, address, current.SavedBaseline, stop.Token,
                request, Verified, resume, result => snapshot = result));
            ResetActiveRoutes();
            ResetRanges();
            ResetComments();
            if (snapshot != null)
            {
                ExitRouteSelection();
                planMessage = lastCommand = null;
                SetRouterSnapshot(snapshot);
                OfferPreviousTunnelRemoval(snapshot, approved.Resume?.Transfer);
                if (approved.Confirmation != null) ShowPage("routes");
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (ex.Kind == RouterError.AuthenticationFailed) EndExpiredSession(client);
            else journalReview = new("JournalReadFailed");
        }
        finally
        {
            journalVerified = null;
            applyCancellation = null;
            if (stop.IsCancellationRequested) client.Dispose();
            Translate();
            FinishPendingClose(journalReview is { Blocks: false });
        }
    }
}
