using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private RouteDraft? clientSaveReview;
    private bool ClientOnlyChange => draft?.ClientMacSuffix != null;
    private bool CanSaveClient => ClientOnlyChange && HasFirmwareRouter && session!.SupportsClientSave;
    private bool CheckingClientSave => journalReview?.Message == "ClientPlanUnconfirmed";
    private bool CanPrepareClient => CanSaveClient && draft!.CanPrepareClientSave &&
        !JournalBlocked && !recoveryPending && !openingFile && !profileBusy && duplicatePreviews.Count == 0;
    private bool CanReviewClient => CanSaveClient && currentPage == "configuration" &&
        draft is { CanSaveClientRegistration: true } && SnapshotNotice.IsVisible &&
        !JournalBlocked && !recoveryPending && !Observing && !openingFile && !profileBusy &&
        applyCancellation == null && connectionCancellation == null && duplicatePreviews.Count == 0;

    private void InitializeClientSave()
    {
        SnapshotReview.Click += (_, _) =>
        {
            if (!CanReviewClient) return;
            clientSaveReview = draft;
            SnapshotDetails.IsVisible = false;
            RenderSnapshotGroups();
        };
        CancelClientSave.Click += (_, _) =>
        {
            clientSaveReview = null;
            RenderSnapshotGroups();
        };
        ConfirmClientSave.Click += async (_, _) => await SaveClientAsync();
    }

    private void RenderClientSave()
    {
        var available = CanReviewClient;
        if (!available || draft != clientSaveReview) clientSaveReview = null;
        SnapshotReview.Content = T("ClientReview");
        SnapshotReview.IsVisible = available && clientSaveReview == null;
        ClientSaveConfirmation.IsVisible = clientSaveReview != null;
        ConfirmClientSave.Content = T("ClientConfirm");
        CancelClientSave.Content = T("Cancel");
        ClientSaveWarning.Text = clientSaveReview == null ? "" :
            string.Format(culture, T("ClientConfirmWarning"), activeRouter?.Name ?? clientSaveReview.Address!.Authority,
                clientSaveReview.ClientMacSuffix) + "\n" + BackupExplanation();
        if (clientSaveReview != null) SnapshotActions.IsVisible = false;
    }

    // У сохранения текущих настроек свой журнал. Пока он не закрыт, не начинаем
    // выполнение плана, даже если роутер успел принять команду сохранения.
    private async Task<RouteDraft?> CommitClientSettingsAsync(RouterClient client, RouteDraft snapshot,
        bool beforePlan, CancellationToken token)
    {
        string? backup = null;
        bool submitted = false;
        try
        {
            var confirmed = await Task.Run(async () =>
            {
                using var journal = new ApplyJournal(ApplyJournal.FileFor(addressFile, snapshot.Address!));
                journal.EnsureNoPending();
                var result = await client.SaveClientRegistrationAsync(snapshot, text => backup = BackupStartup(text), () =>
                {
                    journal.BeginClientSave(snapshot);
                    submitted = true;
                }, token);
                if (submitted) journal.FinishClientSave();
                return result;
            }, token);
            maintenanceStatus = submitted ? "ClientSaved" : "ClientAlreadySaved";
            return confirmed;
        }
        catch (Exception ex) when (ex is RouterException or OperationCanceledException || ApplyJournal.StorageFailure(ex))
        {
            if (submitted)
                journalReview = new(beforePlan ? "ClientPlanUnconfirmed" : "ClientSaveUnconfirmed",
                    ReadError: (ex as RouterException)?.Kind);
            maintenanceStatus = submitted ? null :
                ex is InvalidDataException && backup == null ? "MaintenanceBackupError" :
                ApplyJournal.StorageFailure(ex) ? "JournalUnavailable" :
                ex is RouterException { Kind: RouterError.FailSafeUnavailable or RouterError.FailSafePending }
                    ? "ClientSaveProtection" : beforePlan ? "ClientPlanStopped" : "ClientSaveStopped";
            if (ex is RouterException error && maintenanceStatus != "ClientSaveProtection")
                maintenanceFailure = (error.Kind, error.ReadStep, error.HttpStatus);
            if (ex is RouterException { Kind: RouterError.AuthenticationFailed }) EndExpiredSession(client);
            return null;
        }
        finally { maintenanceBackup = backup; }
    }

    // У плана и у замены файла одинаковая подготовка. Отдельная запись завершается
    // до начала следующей операции. После потери ответа можно только сверить журнал.
    private async Task<bool> PrepareClientForPlanAsync(RouterClient client, RouteDraft plan)
    {
        using var request = new CancellationTokenSource();
        applyCancellation = request;
        ResetMaintenance();
        journalReview = null;
        maintenanceStatus = "ClientSaving";
        planMessage = lastCommand = null;
        UpdatePlanView();
        bool ready = false;
        try
        {
            var snapshot = await Task.Run(plan.ClientRegistrationSnapshot, request.Token);
            var confirmed = await CommitClientSettingsAsync(client, snapshot, true, request.Token);
            if (confirmed == null || request.IsCancellationRequested || client != session || plan != draft)
                return false;
            plan.AcceptClientSave(confirmed);
            ready = true;
            return true;
        }
        catch (RouterException error)
        {
            if (maintenanceStatus == "ClientSaving") maintenanceStatus = null;
            ShowPreflightError(error);
            return false;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return false; }
        finally
        {
            applyCancellation = null;
            if (!ready)
            {
                if (request.IsCancellationRequested) client.Dispose();
                Translate();
                FinishPendingClose(false);
            }
        }
    }

    private async Task SaveClientAsync()
    {
        if (!CanReviewClient || session is not { } client || clientSaveReview is not { Address: not null } plan ||
            draft != plan || !ClientSaveConfirmation.IsVisible) return;
        using var request = new CancellationTokenSource();
        applyCancellation = request;
        ResetMaintenance();
        maintenanceStatus = "ClientSaving";
        journalReview = null;
        UpdatePlanView();
        bool verified = false;
        try
        {
            var confirmed = await CommitClientSettingsAsync(client, plan, false, request.Token);
            if (confirmed == null || client != session || plan != draft) return;
            var status = maintenanceStatus;
            var backup = maintenanceBackup;
            ExitRouteSelection();
            ResetActiveRoutes();
            ResetRanges();
            ResetComments();
            planMessage = lastCommand = null;
            SetRouterSnapshot(confirmed);
            verified = true;
            maintenanceStatus = status;
            maintenanceBackup = backup;
        }
        finally
        {
            applyCancellation = null;
            Translate();
            FinishPendingClose(verified);
        }
    }
}
