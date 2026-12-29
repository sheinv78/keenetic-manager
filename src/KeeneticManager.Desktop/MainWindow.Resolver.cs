using Avalonia.Controls;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? resolverRead;
    private ResolverCheck? resolverResult;
    private string? resolverIssue;
    private DnsFailure? dnsFailure;
    private RouteDraft? resolverDraft;
    private CancellationTokenSource? dnsInspection;
    private DnsStatus? dnsStatus;
    private string? dnsReadIssue;
    private ResolverCheck? dnsAnswer;
    private bool probingRouter;
    private bool resolverEdited;
    private const string DefaultDoh = "https://1.1.1.1/dns-query";
    private bool CanPlanDns => CanEditServices && draft?.PlanCount == 0 && duplicatePreviews.Count == 0;
    private bool LocalDns => connected && !remoteSession && session?.SupportsLocalDnsCheck == true;

    private void InitializeResolver()
    {
        ResolverPageButton.Click += (_, _) => ShowPage("resolver");
        DnsFacts.SizeChanged += (_, _) => ArrangeDnsFacts();
        DnsProbe.Click += async (_, _) => await ProbeRouterDnsAsync();
        ResolverProbe.Click += async (_, _) => await ProbeRouterDnsAsync();
        DnsRefresh.Click += async (_, _) => await RefreshDnsAsync();
        DnsEnable.Click += async (_, _) => await EnableStrictDnsAsync();
        DnsRestore.Click += (_, _) => PreviewDnsReturn(null);
        DnsAllowProvider.Click += (_, _) =>
        {
            if (DnsProvider.SelectedItem is string id) PreviewDnsReturn(id);
        };
        DnsProvider.SelectionChanged += (_, _) => RenderDnsReturn();
        ResolverOnly.IsCheckedChanged += (_, _) => ResetResolverCheck();
        ResolverKind.SelectionChanged += (_, _) => ResetResolverCheck();
        foreach (var field in new[] { ResolverUrl, ResolverIp, ResolverPort, ResolverName })
            field.PropertyChanged += (_, args) =>
            {
                if (args.Property == TextBox.TextProperty) ResetResolverCheck();
            };
        ResolverTest.Click += async (_, _) => await TestResolverAsync(false);
        ResolverStage.Click += async (_, _) => await TestResolverAsync(true);
        ResolverCancel.Click += (_, _) => resolverRead?.Cancel();
    }

    private void ResetResolverCheck()
    {
        resolverEdited = true;
        resolverRead?.Cancel();
        resolverResult = null;
        resolverIssue = null;
        RenderResolver();
    }

    private static string? ComputerError(ResolverCheck result) =>
        result is { Error: "ResolverTimeout", Endpoint: null } ? "ResolverConnectTimeout" : result.Error;

    private string DnsRollbackMessage() => dnsFailure is { } reason
        ? $"{T("DnsFailure" + reason)} {T("ResolverRestored")}" : T("ResolverRestored");

    private void RenderResolver()
    {
        if (resolverDraft != draft)
        {
            resolverDraft = draft;
            dnsInspection?.Cancel();
            dnsStatus = null;
            dnsReadIssue = null;
            dnsAnswer = null;
            dnsRestoreData = null;
            DnsProvider.ItemsSource = null;
            DnsAdvanced.IsExpanded = false;
            resolverRead?.Cancel();
            resolverResult = null;
            resolverIssue = null;
            ResolverKind.SelectedIndex = 0;
            ResolverUrl.Text = LocalDns ? DefaultDoh : "";
            ResolverIp.Text = ResolverName.Text = "";
            ResolverPort.Text = "853";
            ResolverOnly.IsChecked = LocalDns;
            ResolverManual.IsExpanded = !LocalDns;
            resolverEdited = false;
        }
        RenderDnsOverview();
        RenderDnsReturn();
        var checkOnly = dnsStatus?.StrictSettingsComplete == true;
        ResolverManual.Header = T(checkOnly ? "ResolverCheckOnly" : "ResolverManual");
        ResolverOnly.IsVisible = ResolverWarning.IsVisible = ResolverStage.IsVisible = !checkOnly;
        ResolverPageButton.Content = PageTitle("resolver");
        ResolverIntro.Text = T(checkOnly ? "ResolverCheckOnlyIntro" : "ResolverIntro");
        ResolverPortLabel.Text = T("ResolverPort");
        ResolverNameLabel.Text = T("ResolverName");
        ResolverOnlyLabel.Text = T("ResolverOnly");
        ResolverUrl.Watermark = "https://dns.example/dns-query";
        ResolverWarning.Text = T(ResolverOnly.IsChecked == true ? "ResolverStrictWarning" : "ResolverWarning");
        ResolverTest.Content = T("ResolverTest");
        ResolverStage.Content = T("ResolverStage");
        ResolverCancel.Content = T("Cancel");
        ResolverHttps.IsVisible = ResolverKind.SelectedIndex == 0;
        ResolverDot.IsVisible = !ResolverHttps.IsVisible;
        var busy = resolverRead != null;
        ResolverCancel.IsVisible = busy;
        ResolverOnly.IsEnabled = ResolverKind.IsEnabled = ResolverHttps.IsEnabled = ResolverDot.IsEnabled = ResolverTest.IsEnabled = !busy;
        var local = LocalDns;
        ResolverStage.IsEnabled = !checkOnly && !busy && local && dnsInspection == null && dnsStatus?.MatchesSnapshot != false &&
            CanPlanDns && resolverResult is { Error: null, Answer: not null };
        ResolverStatus.Text = busy && !probingRouter ? T("ResolvingDomains") : resolverResult switch
        {
            null => "",
            { Error: "ResolverTimeout", Endpoint: null } timeout =>
                string.Format(culture, T("ResolverDirectTimeout"), timeout.Milliseconds / 1000d),
            var result => T(result.Error ?? "ResolverChecked") + (result.Endpoint == null ? "" : " · " + result.Endpoint) +
                $" · {result.Milliseconds} {T("ResolverMs")}" + (result.Answer == null ? "" : $"\nexample.org → {result.Answer}")
        };
        ResolverStatus.IsVisible = !string.IsNullOrEmpty(ResolverStatus.Text);
        ResolverProbe.IsVisible = local && resolverResult?.Error != null && (!busy || probingRouter);
        ResolverProbe.IsEnabled = ResolverProbe.IsVisible && DnsProbe.IsEnabled;
        ResolverProbe.Content = DnsProbe.Content;
        ResolverProbeResult.IsVisible = ResolverProbe.IsVisible && DnsProbeResult.IsVisible;
        ResolverProbeResult.Text = ResolverProbeResult.IsVisible ? DnsProbeResult.Text : "";
        var message = resolverIssue ?? (!local ? "ResolverLocal" : draft?.PlanCount > 0 || duplicatePreviews.Count > 0 ? "ResolverEmpty" : null);
        DnsRollback.IsVisible = message == "ResolverRestored";
        DnsRollback.Text = DnsRollback.IsVisible ? DnsRollbackMessage() : "";
        ResolverDetails.Text = message == null || DnsRollback.IsVisible ? "" : T(message);
        ResolverDetails.IsVisible = !string.IsNullOrEmpty(ResolverDetails.Text);
    }

    private void ArrangeDnsFacts()
    {
        bool stacked = DnsFacts.Bounds.Width < 660;
        Grid.SetColumnSpan(DnsStatusBlock, stacked || !DnsServersPanel.IsVisible ? 2 : 1);
        Grid.SetColumn(DnsServersPanel, stacked ? 0 : 1);
        Grid.SetColumnSpan(DnsServersPanel, stacked ? 2 : 1);
        Grid.SetRow(DnsServersPanel, stacked ? 1 : 0);
        DnsServersPanel.Margin = stacked ? new(0, 12, 0, 0) : default;
    }

    private void RenderDnsOverview()
    {
        DnsOverview.IsVisible = LocalDns;
        if (!LocalDns) return;
        var status = dnsStatus;
        DnsRefresh.Content = T("DnsRefresh");
        DnsRefresh.IsEnabled = dnsInspection == null && resolverRead == null;
        DnsProbe.Content = T(probingRouter ? "ResolvingDomains" : "DnsProbe");
        DnsProbe.IsEnabled = DnsRefresh.IsEnabled;
        DnsProbeResult.IsVisible = dnsAnswer != null;
        DnsProbeResult.Text = dnsAnswer is not { } answer ? "" : answer.Error != null ? T(answer.Error) :
            string.Format(culture, T("DnsProbeAnswer"), answer.Answer, answer.Milliseconds) + "\n" + T("DnsProbeScope");
        DnsHeading.Text = T(dnsInspection != null ? "DnsReading" : dnsReadIssue != null ?
            "DnsSettingsReadFailed" : "Dns" + (status?.Mode ?? DnsMode.Unknown));
        DnsHeading.Classes.Set("positive", status?.Mode == DnsMode.Strict);
        DnsHeading.Classes.Set("warning", status?.Mode == DnsMode.Mixed);
        DnsHeading.Classes.Set("negative", status?.Mode == DnsMode.Unprotected);
        DnsRecommendation.IsVisible = status?.CanSwitch == true;
        DnsEnable.IsEnabled = DnsRecommendation.IsVisible && DnsRefresh.IsEnabled && CanPlanDns;
        DnsServersHeading.Text = T("DnsServers");
        DnsServers.Text = status == null ? "" : string.Join("\n", status.Servers);
        DnsServersPanel.IsVisible = !string.IsNullOrEmpty(DnsServers.Text);
        ArrangeDnsFacts();
        DnsSummary.IsVisible = status != null || dnsInspection == null;
        if (status == null)
        {
            DnsSummary.Text = dnsInspection != null ? "" : T(dnsReadIssue ?? "DnsUnavailable");
            return;
        }
        var summary = new List<string>
        {
            string.Format(culture, T("DnsPlainCount"), status.PlainCount),
            T(status.Intercept ? "DnsInterceptOn" : "DnsInterceptOff")
        };
        if (!status.MatchesSnapshot) summary.Add(T("DnsStale"));
        else if (status.StrictSettingsComplete) summary.Add(T("DnsComplete"));
        else if (!status.CanSwitch) summary.Add(T("DnsUnavailable"));
        DnsSummary.Text = string.Join("\n", summary);
        if (!status.CanSwitch || draft?.Address is not { } origin) return;
        var strict = status.Mode == DnsMode.Strict;
        DnsAdvice.Text = T(strict ? "DnsOptional" : "DnsRecommended") + " · " + origin.Host;
        var changes = new List<string>();
        if (!status.Servers.Any()) changes.Add(string.Format(culture, T("DnsDefault"), DefaultDoh));
        if (status.Interfaces.Count > 0)
            changes.Add(string.Format(culture, T("DnsDisable"), string.Join(", ", status.Interfaces)));
        if (status.StaticCount > 0) changes.Add(string.Format(culture, T("DnsRemove"), status.StaticCount));
        if (!status.Intercept) changes.Add(T("DnsIntercept"));
        DnsPreview.Text = string.Join("\n", changes);
        DnsNotice.Text = T(status.OnlyDisableInterfaceDns ? "DnsInterfaceOnly" : "DnsImmediate");
        DnsEnable.Content = T(!strict ? "DnsEnable" : status.Intercept ? "DnsHarden" : "DnsEnableIntercept");
    }

    private async Task ProbeRouterDnsAsync()
    {
        if (currentPage != "resolver" || !LocalDns || session == null || resolverRead != null || dnsInspection != null) return;
        using var request = new CancellationTokenSource();
        resolverRead = request;
        probingRouter = true;
        dnsAnswer = null;
        RenderResolver();
        try
        {
            var answer = await session.CheckRouterDnsAsync(request.Token);
            if (!request.IsCancellationRequested) dnsAnswer = answer;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            probingRouter = false;
            resolverRead = null;
            RenderResolver();
        }
    }

    private static string DnsReadError(RouterError kind) => kind switch
    {
        RouterError.Timeout => "TimeoutError",
        RouterError.NameResolutionFailed => "RouterDnsError",
        RouterError.Unreachable => "NetworkError",
        RouterError.CertificateError => "CertificateError",
        RouterError.AuthenticationFailed => "ActiveLoginRequired",
        RouterError.AccessDenied => "DnsAccessDenied",
        RouterError.StateMismatch => "PlanStale",
        RouterError.UnsupportedProtocol => "DnsRunningUnsupported",
        RouterError.ResolverNoChanges => "ResolverNoChanges",
        _ => "DnsUnsupported"
    };

    private void SuggestResolver(DnsStatus status)
    {
        if (resolverEdited || resolverRead != null || resolverResult != null) return;
        var server = status.SuggestedResolver;
        ResolverKind.SelectedIndex = server?.Server == null ? 0 : 1;
        ResolverUrl.Text = server?.Url?.AbsoluteUri ?? (status.Servers.Any() ? "" : DefaultDoh);
        ResolverIp.Text = server?.Server?.Address.ToString() ?? "";
        ResolverName.Text = server?.Server == null ? "" : server.Name;
        ResolverPort.Text = server?.Server?.Port.ToString() ?? "853";
        resolverEdited = false;
    }

    private async Task RefreshDnsAsync()
    {
        dnsInspection?.Cancel();
        if (resolverIssue == "ResolverRestored") resolverIssue = null;
        dnsReadIssue = null;
        dnsAnswer = null;
        dnsStatus = null;
        RenderResolver();
        if (!LocalDns || draft == null || session == null) return;
        using var request = new CancellationTokenSource();
        dnsInspection = request;
        RenderResolver();
        try
        {
            var status = await session.ReadDnsStatusAsync(draft, request.Token);
            if (!request.IsCancellationRequested)
            {
                dnsStatus = status;
                if (status.MatchesSnapshot) LoadDnsReturn(status);
                SuggestResolver(status);
            }
        }
        catch (RouterException ex)
        {
            if (!request.IsCancellationRequested) dnsReadIssue = DnsReadError(ex.Kind);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (dnsInspection == request)
            {
                dnsInspection = null;
                RenderResolver();
            }
        }
    }

    private async Task EnableStrictDnsAsync()
    {
        if (currentPage != "resolver" || !LocalDns || !DnsEnable.IsEnabled || dnsStatus is not { CanSwitch: true } status ||
            !CanPlanDns || draft is not { } target || session == null || resolverRead != null) return;
        using var request = new CancellationTokenSource();
        resolverRead = request;
        resolverIssue = null;
        resolverResult = null;
        if (status.OnlyDisableInterfaceDns) dnsAnswer = null;
        RenderResolver();
        try
        {
            var check = await session.PrepareStrictDnsAsync(target, status, EncryptedResolver.Https(DefaultDoh), request.Token);
            if (request.IsCancellationRequested) return;
            if (status.OnlyDisableInterfaceDns) dnsAnswer = check;
            if (check.Error != null)
            {
                if (!status.OnlyDisableInterfaceDns) resolverIssue = ComputerError(check);
                return;
            }
            OpenDraft();
            await ApplyPlanAsync();
            if (!connected || currentPage != "plan") return;
            if (draft != target && planMessage == "PlanApplied") ShowPage("resolver");
            else if (draft == target && planMessage == "ResolverRestored")
            {
                // Быстрый переход создаёт свой план. После проверенного отката повторно применять его не нужно.
                target.Undo(0);
                planMessage = null;
                UpdatePlanView();
                ShowPage("resolver");
                resolverIssue = "ResolverRestored";
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (request.IsCancellationRequested) return;
            if (ex.Kind == RouterError.ResolverNoChanges) resolverIssue = "ResolverNoChanges";
            else
            {
                dnsStatus = null;
                dnsReadIssue = DnsReadError(ex.Kind);
            }
        }
        finally
        {
            resolverRead = null;
            RenderResolver();
        }
    }

    private async Task TestResolverAsync(bool stage)
    {
        if (resolverRead != null || stage && !ResolverStage.IsEnabled) return;
        using var request = new CancellationTokenSource();
        resolverRead = request;
        resolverIssue = null;
        RenderResolver();
        try
        {
            var resolver = ResolverKind.SelectedIndex == 0
                ? EncryptedResolver.Https(ResolverUrl.Text ?? "")
                : EncryptedResolver.Tls(ResolverIp.Text ?? "", ResolverPort.Text ?? "", ResolverName.Text ?? "");
            bool secureOnly = dnsStatus?.StrictSettingsComplete != true && ResolverOnly.IsChecked == true;
            if (secureOnly && resolver.Url is { HostNameType: not UriHostNameType.IPv4 })
            {
                resolverIssue = "ResolverBootstrap";
                return;
            }
            var result = stage ? await session!.PrepareResolverAsync(draft!, resolver, request.Token, secureOnly) :
                session != null ? await session.CheckFromComputerAsync(resolver, request.Token) :
                await resolver.CheckAsync(request.Token);
            if (request.IsCancellationRequested) return;
            resolverResult = result;
            if (stage && result.Error == null) OpenDraft();
        }
        catch (InvalidDataException) { resolverIssue = "ResolverInvalid"; }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (!request.IsCancellationRequested)
                resolverIssue = ex.Kind == RouterError.ResolverUnsupported ? "ResolverUnsupported" : DnsReadError(ex.Kind);
        }
        finally
        {
            resolverRead = null;
            RenderResolver();
        }
    }
}
