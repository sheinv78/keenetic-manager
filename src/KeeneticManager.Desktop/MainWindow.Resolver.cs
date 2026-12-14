using Avalonia.Controls;
using Avalonia.Media;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? resolverRead;
    private ResolverCheck? resolverResult;
    private string? resolverIssue;
    private RouteDraft? resolverDraft;
    private CancellationTokenSource? dnsInspection;
    private DnsStatus? dnsStatus;
    private const string DefaultDoh = "https://1.1.1.1/dns-query";
    private bool LocalDns => connected && !remoteSession && session?.SupportsLocalDnsCheck == true;

    private void InitializeResolver()
    {
        ResolverPageButton.Click += (_, _) => ShowPage("resolver");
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
        resolverRead?.Cancel();
        resolverResult = null;
        resolverIssue = null;
        RenderResolver();
    }

    private void RenderResolver()
    {
        if (resolverDraft != draft)
        {
            resolverDraft = draft;
            dnsInspection?.Cancel();
            dnsStatus = null;
            dnsRestoreData = null;
            DnsProvider.ItemsSource = null;
            DnsAdvanced.IsExpanded = false;
            resolverRead?.Cancel();
            resolverResult = null;
            resolverIssue = null;
            ResolverUrl.Text = ResolverIp.Text = ResolverName.Text = "";
            ResolverPort.Text = "853";
            ResolverOnly.IsChecked = LocalDns;
            ResolverManual.IsExpanded = !LocalDns;
        }
        RenderDnsOverview();
        RenderDnsReturn();
        ResolverManual.Header = T("ResolverManual");
        ResolverPageButton.Content = T("ResolverTitle");
        ResolverIntro.Text = T("ResolverIntro");
        ResolverPortLabel.Text = T("ResolverPort");
        ResolverNameLabel.Text = T("ResolverName");
        ResolverOnlyLabel.Text = T("ResolverOnly");
        ResolverUrl.Watermark = ResolverOnly.IsChecked == true ? DefaultDoh : "https://dns.example/dns-query";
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
        ResolverStage.IsEnabled = !busy && local && CanEditServices && draft?.PlanCount == 0 &&
            resolverResult is { Error: null, Answer: not null };
        ResolverStatus.Text = busy ? T("ResolvingDomains") : resolverResult is { } result ?
            $"{T(result.Error ?? "ResolverChecked")} · {result.Endpoint ?? "—"} · {result.Milliseconds} {T("ResolverMs")}" +
            (result.Answer == null ? "" : $"\nexample.org → {result.Answer}") : "";
        var message = resolverIssue ?? (!local ? "ResolverLocal" : draft?.PlanCount > 0 ? "ResolverEmpty" : null);
        ResolverDetails.Text = message == null ? "" : T(message);
    }

    private void RenderDnsOverview()
    {
        DnsOverview.IsVisible = LocalDns;
        if (!LocalDns) return;
        var status = dnsStatus;
        DnsRefresh.Content = T("DnsRefresh");
        DnsRefresh.IsEnabled = dnsInspection == null && resolverRead == null;
        DnsHeading.Text = T(dnsInspection != null ? "DnsReading" : "Dns" + (status?.Mode ?? DnsMode.Unknown));
        DnsHeading.Foreground = status?.Mode switch
        {
            DnsMode.Strict => Brushes.DarkGreen,
            DnsMode.Mixed => Brushes.DarkGoldenrod,
            DnsMode.Unprotected => Brushes.Firebrick,
            _ => Brushes.DarkSlateGray
        };
        DnsRecommendation.IsVisible = status?.CanSwitch == true;
        DnsEnable.IsEnabled = DnsRecommendation.IsVisible && DnsRefresh.IsEnabled && CanEditServices && draft?.PlanCount == 0;
        DnsSummary.Text = dnsInspection != null ? "" : T("DnsUnavailable");
        if (status == null) return;
        var summary = status.Servers.ToList();
        summary.Add(string.Format(culture, T("DnsPlainCount"), status.PlainCount) + " · " +
            T(status.Intercept ? "DnsInterceptOn" : "DnsInterceptOff"));
        if (!status.CanSwitch && (status.Mode != DnsMode.Strict || !status.Intercept)) summary.Add(T("DnsUnavailable"));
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
        DnsNotice.Text = T("DnsImmediate");
        DnsEnable.Content = T(!strict ? "DnsEnable" : status.Intercept ? "DnsHarden" : "DnsEnableIntercept");
    }

    private async Task RefreshDnsAsync()
    {
        dnsInspection?.Cancel();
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
                LoadDnsReturn(status);
            }
        }
        catch (RouterException) { }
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
            !CanEditServices || draft is not { PlanCount: 0 } target || session == null || resolverRead != null) return;
        using var request = new CancellationTokenSource();
        resolverRead = request;
        resolverIssue = null;
        resolverResult = null;
        RenderResolver();
        try
        {
            var check = await session.PrepareStrictDnsAsync(target, status, EncryptedResolver.Https(DefaultDoh), request.Token);
            if (request.IsCancellationRequested) return;
            if (check.Error != null)
            {
                resolverIssue = check.Error;
                return;
            }
            OpenDraft();
            await ApplyPlanAsync();
            if (connected && draft != target && currentPage == "plan" && planMessage == "PlanApplied") ShowPage("resolver");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            dnsStatus = null;
            resolverIssue = ex.Kind == RouterError.StateMismatch ? "PlanStale" : "ResolverUnsupported";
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
            bool secureOnly = ResolverOnly.IsChecked == true;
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
                resolverIssue = ex.Kind == RouterError.ResolverNoChanges ? "ResolverNoChanges" : "ResolverUnsupported";
        }
        finally
        {
            resolverRead = null;
            RenderResolver();
        }
    }
}
