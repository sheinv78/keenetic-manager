using Avalonia.Controls;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? resolverRead;
    private ResolverCheck? resolverResult;
    private string? resolverIssue;
    private RouteDraft? resolverDraft;

    private void InitializeResolver()
    {
        ResolverPageButton.Click += (_, _) => ShowPage("resolver");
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
            resolverRead?.Cancel();
            resolverResult = null;
            resolverIssue = null;
            ResolverUrl.Text = ResolverIp.Text = ResolverName.Text = "";
            ResolverPort.Text = "853";
            ResolverOnly.IsChecked = false;
        }
        ResolverPageButton.Content = T("ResolverTitle");
        ResolverIntro.Text = T("ResolverIntro");
        ResolverPortLabel.Text = T("ResolverPort");
        ResolverNameLabel.Text = T("ResolverName");
        ResolverOnlyLabel.Text = T("ResolverOnly");
        ResolverUrl.Watermark = ResolverOnly.IsChecked == true ? "https://1.1.1.1/dns-query" : "https://dns.example/dns-query";
        ResolverWarning.Text = T(ResolverOnly.IsChecked == true ? "ResolverStrictWarning" : "ResolverWarning");
        ResolverTest.Content = T("ResolverTest");
        ResolverStage.Content = T("ResolverStage");
        ResolverCancel.Content = T("Cancel");
        ResolverHttps.IsVisible = ResolverKind.SelectedIndex == 0;
        ResolverDot.IsVisible = !ResolverHttps.IsVisible;
        var busy = resolverRead != null;
        ResolverCancel.IsVisible = busy;
        ResolverOnly.IsEnabled = ResolverKind.IsEnabled = ResolverHttps.IsEnabled = ResolverDot.IsEnabled = ResolverTest.IsEnabled = !busy;
        var local = connected && !remoteSession && session?.SupportsLocalDnsCheck == true;
        ResolverStage.IsEnabled = !busy && local && CanEditServices && draft?.PlanCount == 0 &&
            resolverResult is { Error: null, Answer: not null };
        ResolverStatus.Text = busy ? T("ResolvingDomains") : resolverResult is { } result ?
            $"{T(result.Error ?? "ResolverChecked")} · {result.Endpoint ?? "—"} · {result.Milliseconds} {T("ResolverMs")}" +
            (result.Answer == null ? "" : $"\nexample.org → {result.Answer}") : "";
        var message = resolverIssue ?? (!local ? "ResolverLocal" : draft?.PlanCount > 0 ? "ResolverEmpty" : null);
        ResolverDetails.Text = message == null ? "" : T(message);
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
