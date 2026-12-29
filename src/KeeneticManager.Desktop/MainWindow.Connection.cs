using Avalonia.Threading;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private bool editingConnection;
    private string? sessionUsername;
    private Ndw4Failure? ndw4Failure;
    private (string Message, string Request, int Status)? connectionResponse;

    private RouteDraft? PlanAwaitingLogin => !connected && draft is { PlanCount: > 0 } ? draft : null;

    private RouterClient StartSession(Uri address, bool remote, RouterClient.Ndw2Option? option = null)
    {
        var client = createClient(address);
        client.RemoteManagement = remote;
        client.SelectedNdw2 = option;
        session = client;
        client.SessionExpired += () => Dispatcher.UIThread.Post(() =>
        {
            if (applyCancellation == null && connectionCancellation == null) EndExpiredSession(client);
        });
        return client;
    }

    private async Task<(RouterClient Client, string Configuration)> OpenSessionAsync(
        Uri address, bool remote, string username, string password, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var progress = ReadProgressFor(cancellation);
        var client = StartSession(address, remote);
        try
        {
            return (client, await client.ReadStartupConfigurationAsync(username, password, token, progress));
        }
        catch (RouterException) when (client.OfferedNdw2 is { } option)
        {
            // Роутер повторил предложение без параметров первого шага. Начинаем
            // с чистыми cookie на том же адресе. Второй вход не повторяется.
            client.Dispose();
            session = null;
            token.ThrowIfCancellationRequested();
            var compatible = StartSession(address, remote, option);
            return (compatible, await compatible.ReadStartupConfigurationAsync(username, password, token, progress));
        }
    }

    private void EndExpiredSession(RouterClient client)
    {
        if (session != client || exiting || !connected) return;
        connected = false;
        CancelFirmwareCheck();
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
        UpdatePendingNotice();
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
        var details = connectionResponse is { } response && response.Message == connectionMessage
            ? $"{response.Request} · HTTP {response.Status}" : null;
        if (ndw4Failure is { } failure && connectionMessage is
            "AuthNdw4Begin" or "AuthNdw4Invalid" or "AuthNdw4Rejected" or "AuthNdw4Signature" or "AuthNdw4Confirm")
        {
            var step = failure.Phase == 0 ? "GET /auth" : string.Format(culture, T("AuthNdw4Step"), failure.Phase);
            details = $"NDW4 · {step} · {failure.Field} · HTTP {failure.StatusCode}";
            var detail = failure.Issue switch
            {
                Ndw4Issue.NoCookie => "AuthNdw4NoCookie",
                Ndw4Issue.ChangedCookie => "AuthNdw4ChangedCookie",
                Ndw4Issue.Missing or Ndw4Issue.OfferWithoutData => "AuthNdw4Missing",
                Ndw4Issue.Empty => "AuthNdw4Empty",
                Ndw4Issue.Duplicate => "AuthNdw4Duplicate",
                _ => null
            };
            if (detail != null) details += "\n" + T(detail);
        }
        ConnectionDetails.Header = T("ConnectionDetails");
        ConnectionDetails.IsVisible = RouterStatus.IsVisible && details != null;
        if (!ConnectionDetails.IsVisible) ConnectionDetails.IsExpanded = false;
        ConnectionDetailsText.Text = details;
    }

    private string ResponseFailure(RouterException error)
    {
        var request = error.LoginStep switch
        {
            LoginStep.Challenge => "GET /auth",
            LoginStep.Submit or LoginStep.Ndw2Selected or LoginStep.Ndw4 => "POST /auth",
            LoginStep.Startup => "GET /ci/startup-config.txt",
            _ => null
        };
        var message = error.StartupIssue switch
        {
            StartupIssue.Html => "StartupHtml",
            StartupIssue.Json => "StartupJson",
            StartupIssue.Empty => "StartupEmpty",
            StartupIssue.Binary or StartupIssue.Encoding => "StartupEncoding",
            StartupIssue.TooLarge => "StartupTooLarge",
            _ => error.HttpStatus switch
            {
                >= 500 and < 600 => "ConnectionServerError",
                >= 300 and < 400 => "ConnectionRedirect",
                _ when error.Kind == RouterError.AuthenticationFailed =>
                    error.LoginStep == LoginStep.Startup ? "AuthStartup" : "AuthError",
                _ when error.Kind == RouterError.AccessDenied => "PermissionError",
                404 or 405 when error.LoginStep == LoginStep.Startup => "StartupUnavailable",
                _ when error.LoginStep == LoginStep.Challenge => "AuthChallenge",
                _ when request != null => "ConnectionUnexpectedResponse",
                _ => "RouterError"
            }
        };
        if (request != null && error.HttpStatus is int status)
            connectionResponse = (message, request, status);
        return message;
    }

    private IProgress<int?> ReadProgressFor(CancellationTokenSource cancellation) => new Progress<int?>(percent =>
    {
        if (connectionCancellation != cancellation || connectionMessage is not ("Connecting" or "Reconnecting" or "Loading"))
            return;
        connectionMessage = "Loading";
        downloadPercent = percent;
        UpdateReadProgress();
    });

    private async Task<(ApplyReview? Review, RouteDraft Snapshot)> ReadSessionSnapshotAsync(
        RouterClient client, Uri address, string saved, CancellationToken token, bool recheckClients = false,
        bool requireRunning = false)
    {
        // При успешной сверке журнал уже проверил обе конфигурации в этом сеансе.
        // Повторная загрузка большого running-config через KeenDNS может занять десятки секунд.
        RouteDraft? verified = null;
        var review = await InspectJournalAsync(client, address, saved, token, readback: snapshot => verified = snapshot);
        token.ThrowIfCancellationRequested();
        if (review?.Blocks == true) return (review, new RouteDraft(address, saved));
        if (verified != null) return (review, verified);
        var snapshot = await client.ReadLiveDraftAsync(saved, token, requireRunning);
        if (recheckClients && review == null)
            snapshot = await client.RecheckClientRowsAsync(snapshot, token);
        return (review, snapshot);
    }

    private void SetRouterSnapshot(RouteDraft snapshot)
    {
        ResetMaintenance();
        previousTunnel = null;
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
        connectionResponse = null;
        connectionMessage = "Loading";
        Translate();
        try
        {
            var configuration = await client.RefreshStartupConfigurationAsync(cancellation.Token, ReadProgressFor(cancellation));
            connectionMessage = "ReadingRoutes";
            downloadPercent = null;
            UpdateReadProgress();
            var (review, snapshot) = await Task.Run(() => ReadSessionSnapshotAsync(client, endpoint, configuration,
                cancellation.Token, requireRunning: original.InitialDifference != null));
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
            if (review?.Resume != null) ShowPage("plan");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { connectionMessage = "Cancelled"; }
        catch (RouterException ex)
        {
            if (ex.Kind is RouterError.AuthenticationFailed or RouterError.AccessDenied)
            {
                ResetRouteSession();
                connected = false;
                activeRouter = null;
                connectionMessage = ex.Kind == RouterError.AuthenticationFailed ? "SessionExpired" : ResponseFailure(ex);
            }
            else connectionMessage = ex.Kind switch
            {
                RouterError.Timeout => "TimeoutError",
                RouterError.NameResolutionFailed => "RouterDnsError",
                RouterError.Unreachable => "NetworkError",
                RouterError.CertificateError => remoteSession ? "RemoteCertificate" : "CertificateError",
                _ => ResponseFailure(ex)
            };
        }
        finally
        {
            connectionCancellation = null;
            downloadPercent = null;
            Translate();
        }
        if (connectionMessage == null) CheckFirmwareAfterConnection();
    }
}
