using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private bool editingConnection;
    private string? sessionUsername;

    private RouteDraft? PlanAwaitingLogin => !connected && draft is { PlanCount: > 0 } ? draft : null;

    private void EndExpiredSession(RouterClient client)
    {
        if (session != client || exiting || !connected) return;
        connected = false;
        client.Dispose();
        session = null;
        configurationText = null;
        if (draft?.PlanCount > 0)
        {
            ResetActiveRoutes();
            planMessage = "ActiveLoginRequired";
        }
        else
        {
            ResetRouteSession();
            activeRouter = null;
        }
        connectionMessage = "SessionExpired";
        Translate();
    }

    private void ShowConnectionForm(bool edit)
    {
        if (!connected || draft?.Address == null || !(edit ? SwitchRouter.IsEnabled : CanReturnToSession)) return;
        editingConnection = edit;
        connectionMessage = null;
        deletingProfile = null;
        SetPasswordVisibility(false);
        Password.Text = "";
        if (!edit)
        {
            // Discard unsaved connection inputs without changing the authenticated session.
            var current = profiles.FirstOrDefault(p => p.Id == activeRouter?.Id);
            SelectRouter(current);
            if (current == null)
            {
                RemoteMode.IsChecked = remoteSession;
                Address.Text = draft.Address.GetLeftPart(UriPartial.Authority);
                UserName.Text = sessionUsername;
            }
        }
        RouterPage.ScrollToHome();
        Translate();
    }

    private void RenderConnection()
    {
        var busy = connectionCancellation != null;
        var endpoint = connected ? draft?.Address : null;
        var summary = endpoint != null && !editingConnection;
        RouterSummary.IsVisible = summary;
        RouterLoginForm.IsVisible = !summary;
        RenderBackButton();
        SwitchRouter.Content = T("SwitchRouter");
        RefreshRouter.Content = T("RefreshRouter");
        SessionActions.IsVisible = !busy;
        DisconnectButton.IsVisible = summary && !busy;
        CancelButton.IsVisible = busy;
        SessionState.Text = T("Connected");
        SessionUserLabel.Text = T("SessionUser");
        SessionTimeLabel.Text = T("SessionTime");
        SessionCountLabel.Text = T("SessionCount");
        var address = endpoint?.GetLeftPart(UriPartial.Authority);
        SessionTitle.Text = activeRouter?.Name ?? address;
        SessionAddress.Text = (activeRouter == null ? "" : address + " · ") + T(remoteSession ? "RemoteMode" : "LocalNetwork");
        SessionUser.Text = sessionUsername;
        SessionTime.Text = snapshotTime?.ToString("G", culture);
        SessionCount.Text = draft?.Report.Routes.Count.ToString("N0", culture);
        ConnectionState.Text = busy && !summary ? T("Connecting") : endpoint == null ? T("Disconnected") :
            T("Connected") + "\n" + (activeRouter == null ? "" : activeRouter.Name + "\n") + endpoint.Authority;
        RouterStatus.IsVisible = !busy && connectionMessage != null;
        RouterStatus.Text = connectionMessage == null ? "" : T(connectionMessage);
    }

    private IProgress<int?> ReadProgressFor(CancellationTokenSource cancellation) => new Progress<int?>(percent =>
    {
        if (connectionCancellation != cancellation || connectionMessage is not ("Connecting" or "Reconnecting" or "Loading"))
            return;
        connectionMessage = "Loading";
        downloadPercent = percent;
        UpdateReadProgress();
    });

    private static Task<RouteDraft> ReadSessionSnapshotAsync(RouterClient client, Uri address, string saved,
        ApplyReview? review, CancellationToken token) => review?.Blocks == true
        ? Task.FromResult(new RouteDraft(address, saved)) : client.ReadLiveDraftAsync(saved, token);

    private void SetRouterSnapshot(RouteDraft snapshot)
    {
        configurationText = snapshot.Baseline;
        snapshotTime = DateTimeOffset.Now;
        report = snapshot.Report;
        draft = snapshot;
        RefreshExitPickers();
        repeatCount = report.Routes.Count(r => r.FirstOccurrence.HasValue);
        fileName = snapshot.Address!.GetLeftPart(UriPartial.Authority);
        notice = null;
        snapshotMessage = "FromRouter";
        RouteTabs.SelectedIndex = 0;
        SaveRouteCache();
    }

    private async Task RefreshRouterAsync()
    {
        if (!RefreshRouter.IsEnabled || !connected || editingConnection || session is not { } client ||
            draft is not { PlanCount: 0, Address: { } endpoint } original || connectionCancellation != null) return;
        using var cancellation = new CancellationTokenSource();
        connectionCancellation = cancellation;
        connectionMessage = "Loading";
        Translate();
        try
        {
            var configuration = await client.RefreshStartupConfigurationAsync(cancellation.Token, ReadProgressFor(cancellation));
            connectionMessage = "ReadingRoutes";
            downloadPercent = null;
            UpdateReadProgress();
            var review = await Task.Run(() => InspectJournalAsync(client, endpoint, configuration, cancellation.Token));
            var snapshot = await Task.Run(() => ReadSessionSnapshotAsync(client, endpoint, configuration, review, cancellation.Token));
            cancellation.Token.ThrowIfCancellationRequested();
            connectionMessage = null;
            if (client != session || draft != original || original.PlanCount != 0) return;
            ExitRouteSelection();
            ResetActiveRoutes();
            ResetRanges();
            ResetComments();
            planMessage = lastCommand = null;
            journalReview = review;
            SetRouterSnapshot(snapshot);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { connectionMessage = "Cancelled"; }
        catch (RouterException ex)
        {
            if (ex.Kind is RouterError.AuthenticationFailed or RouterError.AccessDenied)
            {
                ResetRouteSession();
                connected = false;
                activeRouter = null;
                connectionMessage = ex.Kind == RouterError.AuthenticationFailed ? "SessionExpired" : "PermissionError";
            }
            else connectionMessage = ex.Kind switch
            {
                RouterError.Timeout => "TimeoutError",
                RouterError.Unreachable => "NetworkError",
                RouterError.CertificateError => remoteSession ? "RemoteCertificate" : "CertificateError",
                _ => "RouterError"
            };
        }
        finally
        {
            connectionCancellation = null;
            downloadPercent = null;
            Translate();
        }
    }
}
