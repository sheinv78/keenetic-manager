using System.Net;
using Avalonia.Controls;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private RouteDraft? zoneSnapshot;
    private CancellationTokenSource? zoneRead;
    private string? zoneIssue;

    private void InitializeZones()
    {
        ZonesPageButton.Click += (_, _) => ShowPage("zones");
        ZoneRefresh.Click += async (_, _) =>
        {
            var read = LoadActiveRoutesAsync("zones");
            UpdateZoneButtons();
            await read;
        };
        ZoneStage.Click += async (_, _) => await PrepareZoneAsync();
        ZoneCancel.Click += (_, _) => zoneRead?.Cancel();
        void Edited()
        {
            zoneIssue = null;
            ZoneDetails.Text = "";
            UpdateZoneButtons();
        }
        ZoneGlobal.IsCheckedChanged += (_, _) => Edited();
        ZoneVpn.SelectionChanged += (_, _) => Edited();
        ZoneDirect.SelectionChanged += (_, _) => Edited();
        foreach (var field in new[] { ZoneSuffix, ZoneExamples })
            field.PropertyChanged += (_, args) => { if (args.Property == TextBox.TextProperty) Edited(); };
    }

    private void RenderZones()
    {
        ZonesPageButton.Content = T("Zones");
        ZoneSuffixLabel.Text = T("ZoneSuffixLabel");
        ZoneVpnLabel.Text = T("ZoneVpnLabel");
        ZoneDirectLabel.Text = T("ZoneDirectLabel");
        ZoneExamplesLabel.Text = T("ZoneExamplesLabel");
        ZoneGlobalLabel.Text = T("ZoneGlobalLabel");
        ZoneStage.Content = T("ZoneStage");
        ZoneCancel.Content = T("Cancel");
        if (zoneSnapshot != draft)
        {
            zoneRead?.Cancel();
            zoneSnapshot = draft;
            ZoneGlobal.IsChecked = false;
            ZoneSuffix.Text = ".ru";
            ZoneExamples.Text = "";
            ZoneDetails.Text = "";
            zoneIssue = null;
            ZoneVpn.ItemsSource = draft?.Tunnels.Select(item => item.Name).ToArray();
            ZoneDirect.ItemsSource = draft?.ServiceProviders.ToArray();
            if (ZoneVpn.ItemCount == 1) ZoneVpn.SelectedIndex = 0;
            if (ZoneDirect.ItemCount == 1) ZoneDirect.SelectedIndex = 0;
        }
        ZoneVpn.IsVisible = ZoneVpn.ItemCount > 1;
        ZoneDirect.IsVisible = ZoneDirect.ItemCount > 1;
        ZoneVpnCaption.IsVisible = !ZoneVpn.IsVisible;
        ZoneDirectCaption.IsVisible = !ZoneDirect.IsVisible;
        ZoneVpnCaption.Text = ZoneVpn.SelectedItem is string vpn ? ExitLabel(vpn) : T("NoServiceTunnel");
        ZoneDirectCaption.Text = ZoneDirect.SelectedItem is string direct ? ExitLabel(direct) : T("NoServiceProvider");
        UpdateZoneButtons();
    }

    private void UpdateZoneButtons()
    {
        var defaults = activeRows?.Where(row => row.Network == "0.0.0.0/0").ToArray();
        var provider = connected && currentPage == "zones" && activeRead == null && activeError == null &&
            defaults is [{ Exit: var exit }] && draft?.ServiceProviders.Contains(exit) == true ? exit : null;
        var reading = currentPage == "zones" && activeRead != null;
        var failure = connected && currentPage == "zones" ? activeError : null;
        ZoneForm.IsVisible = !reading && failure == null && provider == null;
        ZoneRefresh.Content = T("Refresh");
        ZoneRefresh.IsVisible = !reading && (provider != null || failure != null);
        ZoneIntro.Text = reading ? T("ReadingActive") : failure != null ? T(failure) :
            provider == null ? T("ZoneIntro") : string.Format(culture, T("ZoneProviderDefault"), ExitLabel(provider));
        var busy = zoneRead != null;
        ZoneCancel.IsVisible = busy;
        ZoneVpn.IsEnabled = ZoneDirect.IsEnabled = ZoneSuffix.IsEnabled = ZoneExamples.IsEnabled = ZoneGlobal.IsEnabled = !busy;
        ZoneStage.IsEnabled = ZoneForm.IsVisible && !busy && CanEditServices && draft?.PlanCount == 0 && ZoneGlobal.IsChecked == true &&
            ZoneVpn.SelectedItem != null && ZoneDirect.SelectedItem != null && !string.IsNullOrWhiteSpace(ZoneExamples.Text);
        var message = busy ? "ResolvingDomains" : !connected ? "ServiceNeedsRouter" :
            draft?.PlanCount > 0 || ZoneVpn.ItemCount == 0 || ZoneDirect.ItemCount == 0 ? "ZoneSetup" : zoneIssue;
        ZoneStatus.Text = provider != null || message == null ? "" : T(message);
    }

    private async Task PrepareZoneAsync()
    {
        if (!ZoneStage.IsEnabled || draft == null || session == null ||
            ZoneVpn.SelectedItem is not string vpn || ZoneDirect.SelectedItem is not string direct) return;
        var snapshot = draft;
        using var request = new CancellationTokenSource();
        zoneRead = request;
        ZoneDetails.Text = "";
        zoneIssue = null;
        UpdateZoneButtons();
        try
        {
            var paths = await session.ReadActiveRoutesAsync(request.Token);
            request.Token.ThrowIfCancellationRequested();
            var (preview, issue) = await snapshot.StageZoneAsync(ZoneSuffix.Text ?? "", vpn, direct,
                ZoneExamples.Text ?? "", paths, resolveDomain, request.Token);
            if (draft != snapshot || request.IsCancellationRequested) return;
            zoneIssue = issue;
            if (preview != null)
                ZoneDetails.Text = string.Join('\n', preview.Samples.SelectMany(answer => answer.Addresses.Select(ip =>
                {
                    var routes = snapshot.Report.Routes.Where(route => route.Network != "0.0.0.0/0" &&
                        IPNetwork.Parse(route.Network).Contains(IPAddress.Parse(ip)));
                    var current = DomainZonePlan.ExitFor(IPAddress.Parse(ip), paths) ?? "?";
                    return $"{answer.Domain} · {ip} · {RouterText.ForDisplay(current)} → {(preview.Matches(answer.Domain) ? direct : vpn)} " +
                        string.Join(", ", routes.Select(route => $"[{route.Network} · {route.Fields.DisplayExit} · {route.Fields.DisplayComment}]"));
                })));
            if (issue == null) OpenDraft();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (InvalidDataException) { zoneIssue = "ZoneSamples"; }
        catch (RouterException) { if (!request.IsCancellationRequested) zoneIssue = "ActiveReadError"; }
        finally { zoneRead = null; UpdateZoneButtons(); }
    }

    private PlanRow FormatZone(DomainZonePlan plan)
    {
        var samples = plan.Samples.Select(item =>
            $"{item.Domain} · {string.Join(", ", item.Addresses)} → {(plan.Matches(item.Domain) ? plan.Direct : plan.Vpn)}");
        return new(0, $"{T("Zones")} · .{plan.Suffix} → {plan.Direct} · {T("ZoneVpnLabel")} · {plan.Vpn}",
            T("ZoneGlobalLabel") + "\n" + string.Join('\n', samples) + "\n\n" + plan.CreateGroup + "\n" + plan.CreateRoute,
            T("Undo"));
    }
}
