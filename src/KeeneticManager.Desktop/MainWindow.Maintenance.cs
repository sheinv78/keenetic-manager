using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private readonly bool checkFirmwareOnConnect;
    private CancellationTokenSource? firmwareRequest;
    private RouterFirmware? firmwareOffer;
    private bool confirmingFirmware;
    private string? firmwareStatus, maintenanceStatus, maintenanceBackup;
    private Uri? submittedRouter;
    private (RouterError Reason, PlanRead? Step, int? Http)? maintenanceFailure;
    private string BackupFolder => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(addressFile))!,
        Path.GetFileName(addressFile) + ".backups");
    private string BackupExplanation() => string.Format(culture, T("MaintenanceBackup"), BackupFolder);

    private bool HasFirmwareRouter => HasRouterSession && !editingConnection && !editingProfile && draft?.Address != null;

    private bool CanCheckFirmware => HasFirmwareRouter &&
        draft is { PlanCount: 0 } && (draft.InitialDifference == null || ClientOnlyChange) &&
        !JournalBlocked && !recoveryPending && !Observing && !openingFile && !profileBusy &&
        applyCancellation == null && connectionCancellation == null && duplicatePreviews.Count == 0;

    private bool CanManageRouter => CanCheckFirmware && draft!.InitialDifference == null;

    private void InitializeMaintenance()
    {
        InitializeClientSave();
        FirmwareConnect.Click += (_, _) => ShowPage("router");
        CheckFirmware.Click += async (_, _) => await LoadFirmwareAsync();
        InstallFirmware.Click += (_, _) =>
        {
            if (!CanManageRouter || currentPage != "updates" || firmwareOffer?.CanInstall != true) return;
            confirmingFirmware = true;
            RenderMaintenance();
        };
        CancelFirmware.Click += (_, _) => { confirmingFirmware = false; RenderMaintenance(); };
        ConfirmFirmware.Click += async (_, _) =>
        {
            if (!CanManageRouter || currentPage != "updates" || !confirmingFirmware ||
                firmwareOffer is not { CanInstall: true } offer) return;
            await ApplyMaintenanceAsync(session!, draft!, offer);
        };
    }

    private void CancelFirmwareCheck()
    {
        var request = firmwareRequest;
        firmwareRequest = null;
        request?.Cancel();
    }

    private void ResetMaintenance()
    {
        CancelFirmwareCheck();
        clientSaveReview = null;
        firmwareOffer = null;
        confirmingFirmware = false;
        firmwareStatus = maintenanceStatus = maintenanceBackup = null;
        submittedRouter = null;
        maintenanceFailure = null;
    }

    private void UpdateMaintenanceNoticeVisibility()
    {
        MaintenanceNotice.IsVisible = maintenanceStatus != null && (submittedRouter == null ||
            TryInputAddress(out var selected) && SameRouter(submittedRouter, selected!));
    }

    private void RenderMaintenance()
    {
        bool hasRouter = HasFirmwareRouter;
        if (!CanManageRouter || currentPage != "updates") confirmingFirmware = false;
        FirmwareConnect.IsVisible = !hasRouter;
        FirmwareConnect.IsEnabled = applyCancellation == null && connectionCancellation == null && !Observing;
        FirmwareConnect.Content = T("PlanReconnect");
        FirmwareRouter.Text = !hasRouter ? T("FirmwareConnectHint") : activeRouter is { } profile
            ? $"{profile.Name} · {draft!.Address!.Authority}" : draft!.Address!.Authority;
        CheckFirmware.IsVisible = hasRouter;
        CheckFirmware.Content = T("CheckNow");
        Avalonia.Automation.AutomationProperties.SetName(CheckFirmware, T("FirmwareCheck"));
        CheckFirmware.IsEnabled = CanCheckFirmware && !confirmingFirmware && firmwareRequest == null;
        InstallFirmware.Content = T("FirmwareInstall");
        InstallFirmware.IsVisible = hasRouter && !confirmingFirmware && firmwareOffer?.CanInstall == true;
        InstallFirmware.IsEnabled = ConfirmFirmware.IsEnabled = CanManageRouter;
        FirmwareConfirmation.IsVisible = confirmingFirmware;
        ConfirmFirmware.Content = T("FirmwareConfirm");
        CancelFirmware.Content = T("Cancel");
        FirmwareWarning.Text = confirmingFirmware && firmwareOffer is { } target
            ? string.Format(culture, T("FirmwareWarning"), draft!.Address!.Authority, target.Available) +
                (target.OutsideCatalogCount > 0 ? "\n" + T("FirmwareOutsideWarning") : "") +
                "\n" + BackupExplanation() : "";
        var status = firmwareStatus == null ? "" : T(firmwareStatus);
        if (firmwareOffer is { } offer)
        {
            status = offer.Busy ? T("FirmwareBusy") :
                string.Format(culture, T("FirmwareVersions"), offer.Current, offer.Available, offer.Channel);
            if (offer.Block != FirmwareBlock.None)
                status += "\n" + T("FirmwareBlock" + offer.Block);
            else if (!offer.Busy && !offer.UpdateAvailable)
                status += "\n" + T("FirmwareCurrent");
            else if (offer.OutsideCatalogCount > 0)
                status += "\n" + string.Format(culture, T("FirmwareOutsideCatalog"), offer.SelectedCount, offer.OutsideCatalogCount);
            if (offer.CanInstall && ClientOnlyChange)
                status += "\n" + T(CanSaveClient ? "ClientFirmwareHint" : "ClientConnectionHint");
        }
        else if (status.Length == 0 && !CanCheckFirmware && applyCancellation == null)
            status = T("FirmwareBlocked");
        if (firmwareStatus == "FirmwareCheckFailed" && maintenanceFailure is { } check)
            status += "\n" + MaintenanceError(check.Reason, check.Step, check.Http);
        FirmwareStatus.Text = status;
        FirmwareStatus.IsVisible = hasRouter && status.Length != 0;
        FirmwareStatus.Classes.Set("warning", firmwareStatus == "FirmwareCheckFailed");
        RenderUpdateIndicators();
        UpdateMaintenanceNoticeVisibility();
        MaintenanceNotice.Classes.Set("warning", maintenanceStatus is not (null or "VpnFileApplying" or "FirmwareStarting"
            or "ClientSaving" or "ClientSaved" or "ClientAlreadySaved" or "ClientSavedBeforePlan"));
        MaintenanceNotice.Text = maintenanceStatus == null ? "" : T(maintenanceStatus) +
            (maintenanceFailure is { } failure ? "\n" + MaintenanceError(failure.Reason, failure.Step, failure.Http) : "") +
            (maintenanceBackup == null ? "" : "\n" + string.Format(culture, T("MaintenanceBackupSaved"), maintenanceBackup));
    }

    private string MaintenanceError(RouterError reason, PlanRead? step, int? http) =>
        (step is { } read ? PlanReadTitle(read) + " · " : "") + (http.HasValue ? $"HTTP {http} · " : "") +
        T(reason switch
        {
            RouterError.AuthenticationFailed => "SessionExpired",
            RouterError.AccessDenied when step is PlanRead.FirmwareVersion or PlanRead.ComponentStatus or PlanRead.ComponentList
                => "FirmwarePermission",
            RouterError.UnsupportedProtocol when step is PlanRead.FirmwareVersion or PlanRead.ComponentStatus or PlanRead.ComponentList
                => "FirmwareUnsupported",
            RouterError.AccessDenied => "PermissionError",
            RouterError.Timeout => "TimeoutError",
            RouterError.NameResolutionFailed => "RouterDnsError",
            RouterError.Unreachable => "NetworkError",
            RouterError.CertificateError => remoteSession ? "RemoteCertificate" : "CertificateError",
            RouterError.FailSafeUnavailable => "FailSafeUnavailable",
            RouterError.FailSafePending => "FailSafePending",
            RouterError.TunnelUnavailable => "VpnTransferUnavailable",
            RouterError.StateMismatch => "MaintenanceChanged",
            RouterError.JournalUnavailable => "JournalUnavailable",
            RouterError.CommandFailed => "VpnCommandError",
            _ => "PlanReadInvalid"
        });

    private void CheckFirmwareAfterConnection()
    {
        // При восстановлении операции подключение ограничено сверкой журнала.
        // В частности, после установки версию уже прочитали и новый каталог не нужен.
        if (checkFirmwareOnConnect && journalReview == null)
            _ = LoadFirmwareAsync(background: true);
    }

    private async Task LoadFirmwareAsync(bool background = false)
    {
        if (exiting || !CanCheckFirmware || !background && currentPage != "updates" ||
            confirmingFirmware || firmwareRequest != null || session is not { } client) return;
        ResetMaintenance();
        using var request = new CancellationTokenSource();
        firmwareRequest = request;
        bool Current() => firmwareRequest == request && session == client && connected && !exiting;
        firmwareStatus = "FirmwareChecking";
        RenderMaintenance();
        try
        {
            var offer = await Task.Run(() => client.CheckFirmwareAsync(request.Token, background), request.Token);
            if (!Current()) return;
            firmwareStatus = null;
            firmwareOffer = offer;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (!Current()) { }
        catch (RouterException error)
        {
            if (!Current()) return;
            firmwareStatus = "FirmwareCheckFailed";
            var reason = background && error.Kind == RouterError.AuthenticationFailed ? RouterError.AccessDenied : error.Kind;
            maintenanceFailure = (reason, error.ReadStep, error.HttpStatus);
        }
        finally
        {
            if (firmwareRequest == request)
            {
                firmwareRequest = null;
                if (!exiting) RenderMaintenance();
            }
        }
    }

    private string BackupStartup(string text)
    {
        var backup = Path.Combine(BackupFolder, $"startup-config-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.txt");
        try
        {
            PrivateFile.WriteText(backup, text, overwrite: false);
            if (LocalTextFile.Read(backup) != text) throw new IOException();
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidDataException("Backup failed."); }
    }

    private async Task ApplyMaintenanceAsync(RouterClient client, RouteDraft plan, RouterFirmware? update)
    {
        if (client != session || plan != draft || plan.Address == null || !connected || JournalBlocked ||
            recoveryPending || connectionCancellation != null || applyCancellation != null ||
            (update == null ? !remoteSession || plan.Transfer?.ReplaceStartup != true :
                !CanManageRouter || !confirmingFirmware || !ReferenceEquals(update, firmwareOffer))) return;
        using var request = new CancellationTokenSource();
        applyCancellation = request;
        journalReview = null;
        ResetMaintenance();
        maintenanceStatus = update == null ? "VpnFileApplying" : "FirmwareStarting";
        UpdatePlanView();
        var path = ApplyJournal.FileFor(addressFile, plan.Address);
        string? backup = null;
        bool submitted = false;
        void Backup(string text) => backup = BackupStartup(text);
        string result;
        (RouterError, PlanRead?, int?)? problem = null;
        try
        {
            result = await Task.Run(async () =>
            {
                using var journal = new ApplyJournal(path);
                journal.EnsureNoPending();
                if (update == null)
                {
                    var reboot = await client.ReplaceStartupAsync(plan, Backup, (originalRunning, target) =>
                    {
                        // До перезагрузки журнал сверяет прежний running-config. В файле
                        // вместо имени интерфейса может быть псевдоним из rename.
                        journal.BeginMaintenance(originalRunning, target, null);
                        submitted = true;
                    }, request.Token);
                    return reboot ? "VpnFileReboot" : "VpnFileVerify";
                }
                var saved = await client.VerifiedStartupAsync(plan, request.Token);
                Backup(saved);
                await client.InstallFirmwareAsync(update, plan, request.Token, () =>
                {
                    journal.BeginMaintenance(saved, null, update);
                    submitted = true;
                });
                return "FirmwareSubmitted";
            });
        }
        catch (Exception ex) when (ex is RouterException or OperationCanceledException || ApplyJournal.StorageFailure(ex))
        {
            result = submitted ? (update != null ? "FirmwareUnconfirmed" : "VpnFileUnconfirmed") :
                ex is InvalidDataException && backup == null ? "MaintenanceBackupError" :
                ApplyJournal.StorageFailure(ex) ? "JournalUnavailable" :
                update == null && backup != null ? "VpnFileNotSent" : "MaintenanceStopped";
            if (ex is RouterException error) problem = (error.Kind, error.ReadStep, error.HttpStatus);
        }
        finally
        {
            applyCancellation = null;
            if (request.IsCancellationRequested) client.Dispose();
            FinishPendingClose(false);
        }
        if (submitted)
        {
            // Сеанс может относиться к настройкам до перезагрузки. Вход и проверка
            // журнала выполняются отдельно, без автоматического повтора записи.
            connected = false;
            ResetRouteSession();
            submittedRouter = plan.Address;
            activeRouter = null;
            connectionMessage = null;
            ShowPage("router");
        }
        maintenanceBackup = backup;
        maintenanceFailure = problem;
        maintenanceStatus = result;
        Translate();
    }
}
