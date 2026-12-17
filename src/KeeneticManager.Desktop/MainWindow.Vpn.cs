using System.Net;
using System.Net.Sockets;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Text;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? vpnProbe;
    private RouteDraft? vpnSnapshot;
    private bool updatingVpn;
    private string? vpnMessage;
    private string? vpnDetail;
    private WireGuardTunnel? countedTunnel;
    private WireGuardTunnel? countedTarget;
    private bool countedManual;
    private IReadOnlyList<string> retainedNetworks = [];
    private int managedRouteCount, manualRouteCount;

    private void OpenTunnelService(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: string name } || VpnFrom.SelectedItem is not WireGuardTunnel tunnel) return;
        ResetCatalogFilters();
        RefreshServiceNames();
        ShowPage("services");
        ShowServiceEditor(false);
        CatalogService.SelectedItem = name;
        ServiceTunnel.SelectedItem = tunnel.Name;
    }

    private void InitializeVpn()
    {
        VpnCards.SizeChanged += (_, _) => ArrangeVpnCards();
        VpnCancelImport.Click += async (_, _) =>
        {
            if (!VpnCancelImport.IsEnabled || journalReview?.Tunnel is not { } pending ||
                draft is not { PlanCount: 0 }) return;
            if (!pending.RecordedImport) await PickWireGuardAsync(pending);
            else if (draft.StageImportCancellation(pending)) OpenDraft();
        };
        VpnManaged.SelectionChanged += (_, _) =>
        {
            VpnNameEditor.IsVisible = false;
            OnVpnInputChanged();
        };
        VpnRename.Click += (_, _) =>
        {
            if (!VpnRename.IsEnabled || VpnManaged.SelectedItem is not WireGuardTunnel tunnel) return;
            VpnName.Text = tunnel.DisplayName;
            VpnNameEditor.IsVisible = true;
            OnVpnInputChanged();
            VpnName.Focus();
            VpnName.SelectAll();
        };
        VpnName.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty && VpnNameEditor.IsVisible) RenderVpn();
        };
        VpnCancelName.Click += (_, _) =>
        {
            VpnNameEditor.IsVisible = false;
            RenderVpn();
        };
        VpnStageName.Click += (_, _) =>
        {
            if (!VpnNameEditor.IsVisible || !VpnStageName.IsEnabled ||
                VpnManaged.SelectedItem is not WireGuardTunnel tunnel ||
                draft?.StageTunnelRename(tunnel.Name, VpnName.Text ?? "") != true) return;
            VpnNameEditor.IsVisible = false;
            OpenDraft();
        };
        ImportWireGuard.Click += async (_, _) => await PickWireGuardAsync();
        VpnPageButton.Click += (_, _) => ShowPage("vpn");
        VpnFrom.SelectionChanged += (_, args) => ChangeVpnDirection(VpnFrom, VpnTo, args);
        VpnTo.SelectionChanged += (_, args) => ChangeVpnDirection(VpnTo, VpnFrom, args);
        VpnSwap.Click += (_, _) =>
        {
            if (VpnSwap.IsEnabled) VpnFrom.SelectedItem = VpnTo.SelectedItem;
        };
        VpnManual.IsCheckedChanged += (_, _) => OnVpnInputChanged();
        VpnTemporaryProbe.IsCheckedChanged += (_, _) => OnVpnInputChanged();
        VpnHost.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBox.TextProperty) return;
            VpnTemporaryProbe.IsChecked = false;
            OnVpnInputChanged();
        };
        VpnStage.Click += async (_, _) => await PrepareVpnTransferAsync();
    }

    private void ArrangeVpnCards()
    {
        bool wide = VpnCards.Bounds.Width >= 800 && VpnImport.IsVisible;
        bool pendingFirst = !wide && VpnPendingDetails.IsVisible;
        Grid.SetColumnSpan(VpnManagementCard, wide ? 1 : 2);
        Grid.SetRow(VpnManagementCard, pendingFirst ? 1 : 0);
        Grid.SetColumnSpan(VpnImportCard, wide ? 1 : 2);
        Grid.SetColumn(VpnImportCard, wide ? 1 : 0);
        Grid.SetRow(VpnImportCard, wide || pendingFirst ? 0 : 1);
        VpnImportCard.Margin = !wide && !pendingFirst ? new(0, 16, 0, 0) : default;
        VpnManagementCard.Margin = pendingFirst ? new(0, 16, 0, 0) : default;
    }

    private void ToggleTunnel(object? sender, RoutedEventArgs args)
    {
        if (!VpnToggle.IsEnabled || VpnManaged.SelectedItem is not WireGuardTunnel { Enabled: bool enabled } tunnel ||
            draft is not { PlanCount: 0 }) return;
        if (draft.StageTunnelState(tunnel.Name, !enabled)) OpenDraft();
        else
        {
            vpnMessage = "VpnSwitchConflict";
            RenderVpn();
        }
    }

    private void DeleteTunnel(object? sender, RoutedEventArgs args)
    {
        if (!VpnDelete.IsEnabled || currentPage != "vpn" || VpnManaged.SelectedItem is not WireGuardTunnel tunnel ||
            draft is not { PlanCount: 0 } || !draft.Tunnels.Contains(tunnel)) return;
        var result = draft.StageTunnelRemoval(tunnel.Name);
        vpnMessage = result.Issue;
        vpnDetail = result.Count.ToString(culture);
        if (vpnMessage == null) OpenDraft();
        else RenderVpn();
    }

    private PlanRow FormatTunnelState(TunnelStateChange change) => new(0,
        $"{T(change.Enable ? "VpnEnable" : "VpnDisable")} · {change.Tunnel.Label}\n{T("VpnSwitchWarning")}",
        $"{change.Command}\n{T("WgSave")}\nsystem configuration save", T("Undo"));

    private PlanRow FormatTunnelRename(TunnelRename change) => new(0,
        $"{T("WgDescription")} · {change.Tunnel.Label} → {change.Title}",
        $"{change.Command}\n{T("WgSave")}\nsystem configuration save", T("Undo"));

    private void ChangeVpnDirection(ComboBox changed, ComboBox other, SelectionChangedEventArgs args)
    {
        if (updatingVpn) return;
        updatingVpn = true;
        try
        {
            // Выбор занятого туннеля разворачивает перенос. Если пары ещё нет, второе поле освобождается.
            if (changed.SelectedItem is WireGuardTunnel selected && other.SelectedItem == selected)
                other.SelectedItem = args.RemovedItems.OfType<WireGuardTunnel>().FirstOrDefault();
            VpnManual.IsChecked = false;
            VpnTemporaryProbe.IsChecked = false;
        }
        finally { updatingVpn = false; }
        OnVpnInputChanged();
    }

    private void OnVpnInputChanged()
    {
        if (updatingVpn) return;
        vpnProbe?.Cancel();
        vpnMessage = null;
        vpnDetail = null;
        RenderVpn();
    }

    private static readonly IBrush TunnelOnBrush = Brush.Parse("#08743F");
    private static readonly IBrush TunnelOffBrush = Brush.Parse("#B42318");
    private static readonly IBrush TunnelUnknownBrush = Brush.Parse("#52666B");

    private static IBrush TunnelStateBrush(bool? enabled) =>
        enabled switch { true => TunnelOnBrush, false => TunnelOffBrush, null => TunnelUnknownBrush };

    private void RenderTunnelState(TextBlock label, bool? enabled)
    {
        label.Text = T(enabled switch { true => "VpnEnabled", false => "VpnDisabled", null => "VpnUnknownState" });
        label.Foreground = TunnelStateBrush(enabled);
    }

    private string RetainedRoutesHint(string source, IReadOnlyList<string> networks) =>
        string.Format(culture, T("VpnRetained"), source, string.Join(", ", networks));

    private void RenderVpn()
    {
        VpnPageButton.Content = T("VpnTitle");
        if (updatingVpn) return;
        if (vpnSnapshot != draft)
        {
            updatingVpn = true;
            vpnSnapshot = draft;
            vpnProbe?.Cancel();
            vpnMessage = vpnDetail = null;
            var selected = (VpnManaged.SelectedItem as WireGuardTunnel)?.Name;
            VpnManaged.ItemsSource = draft?.Tunnels;
            VpnManaged.SelectedItem = draft?.Tunnels.FirstOrDefault(t => t.Name == selected) ?? draft?.Tunnels.FirstOrDefault();
            VpnFrom.ItemsSource = VpnTo.ItemsSource = draft?.Tunnels is { Count: >= 2 } tunnels ? tunnels : null;
            VpnFrom.SelectedItem = draft?.Tunnels.Count == 2
                ? draft.Tunnels.FirstOrDefault(t => draft.TunnelRoutes(t.Name, true).Count > 0) ?? draft.Tunnels[0]
                : null;
            VpnTo.SelectedItem = draft?.Tunnels.Count == 2 ? draft.Tunnels.First(t => t != VpnFrom.SelectedItem) : null;
            VpnManual.IsChecked = false;
            VpnTemporaryProbe.IsChecked = false;
            VpnHost.Text = "8.8.8.8";
            updatingVpn = false;
        }
        if (currentPage != "vpn") return;
        var online = connected && session != null && draft != null;
        var count = online ? draft!.Tunnels.Count : 0;
        VpnIntro.Text = T(!online ? "VpnOffline" : count switch { 0 => "VpnMissing", 1 => "VpnSingle", _ => "VpnIntro" });
        if (count > 1) VpnIntro.Text += $" · {count}";
        VpnSingle.IsVisible = count == 1;
        VpnSingle.Text = count == 1 ? draft!.Tunnels[0].ChoiceLabel : "";
        ToolTip.SetTip(VpnSingle, count == 1 ? draft!.Tunnels[0].Label : null);
        VpnManagement.IsVisible = count > 0;
        VpnManaged.IsVisible = count > 1;
        VpnManaged.IsEnabled = draft?.Removal == null;
        var managed = VpnManaged.SelectedItem as WireGuardTunnel;
        VpnInterfaceId.Text = managed?.ChoiceLabel != managed?.Label ? managed?.Name : "";
        var enabled = managed?.Enabled;
        VpnAccess.Text = T(managed?.InternetAccess == true ? "VpnInternetOn" : "VpnInternetOff") +
            (managed?.IgnoresDns == true ? " · " + T("VpnDnsOff") : "");
        RenderTunnelState(VpnState, enabled);
        VpnToggle.IsVisible = enabled.HasValue;
        VpnToggle.Content = T(enabled == true ? "VpnDisable" : "VpnEnable");
        var pending = online ? journalReview?.Tunnel : null;
        var resuming = pending != null;
        VpnImportTitle.Text = T(resuming ? "WgResumeTitle" : "VpnImportTitle");
        VpnPendingDetails.IsVisible = resuming;
        VpnPendingName.Text = pending?.Label ?? "";
        VpnPendingHint.Text = T(pending?.NeedsSetup == true ? "WgContinueHint" :
            pending?.RecordedImport == false ? "WgLegacyHint" : "WgResumeHint");
        VpnInternetOption.IsVisible = !resuming;
        InternetImportedLabel.Text = T("WgInternet");
        AutomationProperties.SetName(InternetImported, InternetImportedLabel.Text);
        VpnImport.IsVisible = online;
        VpnTransfer.IsVisible = count >= 2 && !resuming;
        ArrangeVpnCards();
        VpnTransferTitle.Text = T("VpnTransferTitle");
        VpnFrom.PlaceholderText = VpnTo.PlaceholderText = T("VpnChoose");
        ImportWireGuard.Content = T(resuming ? "WgResumeFile" : "WgImport");
        EnableImported.IsVisible = !resuming;
        EnableImported.Content = T("WgEnableOption");
        ToolTip.SetTip(ImportWireGuard, resuming ? VpnPendingHint.Text : T("WgImportHint"));
        ImportWireGuard.IsEnabled = connected && session != null && draft?.PlanCount == 0 && !openingFile &&
            connectionCancellation == null && applyCancellation == null && vpnProbe == null && (!JournalBlocked || resuming) &&
            !Observing && !recoveryPending && duplicatePreviews.Count == 0;
        VpnCancelImport.Content = T("WgCancelImport");
        VpnCancelImport.IsVisible = resuming;
        VpnCancelImport.IsEnabled = resuming && ImportWireGuard.IsEnabled;
        var editable = ImportWireGuard.IsEnabled && !JournalBlocked && !recoveryPending && !Observing;
        VpnToggle.IsEnabled = enabled.HasValue && editable && !VpnNameEditor.IsVisible;
        VpnRename.IsVisible = !VpnNameEditor.IsVisible;
        VpnRename.IsEnabled = editable && managed?.CanRename == true;
        VpnRename.Content = T(string.IsNullOrWhiteSpace(managed?.DisplayName) ? "VpnSetName" : "VpnRename");
        VpnDelete.Content = T("VpnDelete");
        VpnDelete.IsVisible = !VpnNameEditor.IsVisible;
        VpnDelete.IsEnabled = editable && managed != null && !VpnNameEditor.IsVisible;
        AutomationProperties.SetName(VpnDelete, $"{T("VpnConfirmDelete")} · {managed?.Label}");
        VpnNameLabel.Text = T("WgDescription");
        AutomationProperties.SetName(VpnName, VpnNameLabel.Text);
        VpnStageName.Content = T("VpnStageName");
        VpnCancelName.Content = T("Cancel");
        var title = VpnName.Text?.Trim() ?? "";
        var valid = TunnelRename.Valid(title);
        VpnNameError.IsVisible = title.Length > 0 && !valid;
        VpnNameError.Text = T("VpnNameError");
        VpnStageName.IsEnabled = VpnNameEditor.IsVisible && VpnRename.IsEnabled && valid && title != managed?.DisplayName;
        VpnFromLabel.Text = T("VpnFrom");
        VpnToLabel.Text = T("VpnTo");
        AutomationProperties.SetName(VpnFrom, VpnFromLabel.Text);
        AutomationProperties.SetName(VpnTo, VpnToLabel.Text);
        AutomationProperties.SetName(VpnSwap, T("VpnSwap"));
        ToolTip.SetTip(VpnSwap, T("VpnSwap"));
        VpnManual.Content = T("VpnManual");
        var source = VpnFrom.SelectedItem as WireGuardTunnel;
        var target = VpnTo.SelectedItem as WireGuardTunnel;
        var hasPair = source != null && target != null && source != target;
        VpnFromState.IsVisible = source?.Enabled != null;
        VpnToState.IsVisible = target?.Enabled != null;
        RenderTunnelState(VpnFromState, source?.Enabled);
        RenderTunnelState(VpnToState, target?.Enabled);
        VpnSwap.IsEnabled = hasPair;
        VpnHostLabel.Text = string.Format(culture, T("VpnHost"), target?.ChoiceLabel);
        bool includeManual = VpnManual.IsChecked == true;
        if (source != countedTunnel || target != countedTarget || includeManual != countedManual)
        {
            countedTarget = target;
            countedManual = includeManual;
            retainedNetworks = source != null && target != null
                ? draft!.ProtectedTunnelNetworks(source.Name, target.Name, includeManual) : [];
        }
        if (source != countedTunnel)
        {
            countedTunnel = source;
            managedRouteCount = source == null ? 0 : draft!.TunnelRoutes(source.Name, false).Count;
            manualRouteCount = source == null ? 0 : draft!.TunnelRoutes(source.Name, true).Count - managedRouteCount;
            VpnServices.ItemsSource = source == null ? null : draft!.ServicesOnTunnel(source.Name).ToArray();
        }
        var hasRoutes = managedRouteCount + manualRouteCount > 0;
        var transferCount = managedRouteCount + (includeManual ? manualRouteCount : 0) - retainedNetworks.Count;
        VpnRetained.IsVisible = retainedNetworks.Count > 0;
        VpnRetained.Text = source == null ? "" : RetainedRoutesHint(source.ChoiceLabel, retainedNetworks);
        VpnManual.IsVisible = manualRouteCount > 0;
        VpnCounts.IsVisible = source != null;
        VpnCounts.Text = hasRoutes
            ? string.Format(culture, T("VpnCounts"), managedRouteCount, manualRouteCount, transferCount) : T("VpnNoRoutes");
        VpnServices.IsVisible = VpnServices.ItemCount > 0;
        var canTest = VpnTransfer.IsVisible && hasRoutes && hasPair && target?.Enabled != false;
        VpnHostLabel.IsVisible = VpnHost.IsVisible = VpnStage.IsVisible = canTest;
        VpnTemporaryProbe.IsVisible = canTest && target?.Enabled == true;
        VpnTemporaryLabel.Text = T("VpnTemporaryLabel");
        AutomationProperties.SetName(VpnTemporaryProbe, VpnTemporaryLabel.Text);
        VpnStage.Content = T(VpnTemporaryProbe.IsChecked == true ? "VpnStageTemporary" : "VpnStage");
        VpnStage.IsEnabled = canTest && draft is { PlanCount: 0 } && connectionCancellation == null && applyCancellation == null &&
            !openingFile && vpnProbe == null &&
            transferCount > 0 && !string.IsNullOrWhiteSpace(VpnHost.Text);
        var state = !online ? null : vpnProbe != null ? "VpnProbing" :
            vpnMessage ?? (draft?.PlanCount > 0 ? "ServicePendingPlan" :
                hasPair && target?.Enabled == false ? "VpnEnableTarget" : null);
        var status = state switch
        {
            "VpnRenamed" or "VpnSwitchedOn" or "VpnSwitchedOff" or "VpnSwitchConflict" => VpnManagementStatus,
            "ServicePendingPlan" when draft?.Removal != null => VpnManagementStatus,
            _ when state?.StartsWith("VpnDelete", StringComparison.Ordinal) == true => VpnManagementStatus,
            "JournalReadFailed" or "ServicePendingPlan" => VpnStatus,
            _ when state?.StartsWith("Wg", StringComparison.Ordinal) == true => VpnStatus,
            _ => VpnTransferStatus
        };
        VpnStatus.IsVisible = state != null && status == VpnStatus;
        VpnManagementStatus.IsVisible = state != null && status == VpnManagementStatus;
        VpnTransferStatus.IsVisible = state != null && status == VpnTransferStatus;
        status.Text = state == null ? "" : string.Format(culture, T(state), state == "VpnEnableTarget" ? target?.ChoiceLabel : vpnDetail);
    }

    private async Task PickWireGuardAsync(PendingTunnel? cancel = null)
    {
        if (!ImportWireGuard.IsEnabled || draft == null) return;
        var snapshot = draft;
        bool enable = EnableImported.IsChecked == true;
        openingFile = true;
        UpdatePlanView();
        RenderVpn();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T(cancel != null ? "WgCancelImport" : journalReview?.Tunnel != null ? "WgResumeFile" : "WgImport"),
                FileTypeFilter = [new FilePickerFileType("WireGuard (*.conf)") { Patterns = ["*.conf"] }]
            });
            if (files.Count == 0) return;
            using var file = files[0];
            await using var stream = await file.OpenReadAsync();
            if (draft == snapshot) await StageWireGuardStreamAsync(stream, enable, file.Name, cancel);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            vpnMessage = "WgReadFailed";
        }
        finally { openingFile = false; UpdatePlanView(); RenderVpn(); }
    }

    internal async Task StageWireGuardStreamAsync(Stream stream, bool enable, string? fileName = null, PendingTunnel? cancel = null)
    {
        var snapshot = draft;
        if (snapshot == null) return;
        byte[] buffer = new byte[WireGuardImport.MaxFileBytes + 1];
        try
        {
            int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
            if (count == buffer.Length) { vpnMessage = "WgTooLarge"; return; }
            if (session == null || !connected || draft != snapshot || currentPage != "vpn") return;
            var pending = journalReview?.Tunnel;
            if (cancel != null && pending != cancel) return;
            string? running = null;
            var dns = dnsStatus;
            if (pending != null)
            {
                try { running = await session.ReadCurrentConfigurationAsync(CancellationToken.None); }
                catch (RouterException) { vpnMessage = "JournalReadFailed"; return; }
                catch (ObjectDisposedException) when (draft != snapshot || !connected) { return; }
                if (session == null || !connected || draft != snapshot || currentPage != "vpn" || journalReview?.Tunnel != pending) return;
            }
            if (cancel == null && LocalDns && snapshot.Baseline.Contains(" upstream ", StringComparison.Ordinal))
            {
                try { dns = await session.ReadDnsStatusAsync(snapshot, CancellationToken.None); }
                catch (RouterException ex) when (ex.Kind == RouterError.AuthenticationFailed)
                {
                    if (session != null && draft == snapshot) EndExpiredSession(session);
                    return;
                }
                catch (RouterException) { dns = null; }
                catch (ObjectDisposedException) when (draft != snapshot || !connected) { return; }
                if (session == null || !connected || draft != snapshot || currentPage != "vpn" || journalReview?.Tunnel != pending) return;
            }
            vpnMessage = snapshot.StageWireGuardFile(new UTF8Encoding(false, true).GetString(buffer, 0, count).TrimStart('\uFEFF'),
                enable && pending == null, cancel == null ? dns : null, fileName);
            if (vpnMessage == null && pending != null &&
                (cancel == null && dns?.Mode == DnsMode.Strict && !pending.IgnoreDns ||
                 !snapshot.Import!.Resume(pending, running!, new(snapshot.Baseline)) ||
                 cancel != null && !snapshot.StageImportCancellation(cancel)))
            {
                snapshot.Undo(0);
                vpnMessage = "WgResumeMismatch";
            }
            vpnDetail = null;
            if (vpnMessage == null) OpenDraft();
        }
        catch (WireGuardFileException ex)
        {
            vpnMessage = $"Wg{ex.Kind}";
            vpnDetail = ex.Field == null ? ex.Line.ToString(culture) : $"{ex.Line} ({ex.Field})";
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer); RenderVpn(); }
    }

    private PlanRow FormatImportRow(WireGuardImport profile)
    {
        if (profile.SaveOnly)
            return new PlanRow(0, $"{T("WgResumeTitle")} · {profile.Label}\n{profile.Address} → {profile.Endpoint}\n" +
                T("WgResumeSummary") + "\n" + string.Format(culture, T("WgResumePriority"), profile.InternetPriority) +
                (profile.IgnoreDns ? "\n" + T("VpnDnsOff") : ""), "system configuration save", T("Undo"));
        var continuing = profile.Pending?.NeedsSetup == true;
        var description = $"{T("Planned")} · {T(continuing ? "WgContinue" : "WgCreate")} · {profile.Label}\n{profile.Address} → {profile.Endpoint}\n" +
            T(continuing ? "WgContinueSummary" : profile.Enable ? "WgOnSummary" : "WgOffSummary") + "\n" + T("WgRoutesSummary");
        description += "\n" + string.Format(culture, T("WgInternetSummary"), profile.InternetPriority);
        if (profile.MayBecomePrimary) description += "\n" + T("WgPrimaryWarning");
        if (profile.Asc != null) description += "\n" + T(profile.Asc.Extended ? "WgExtended" : "WgBasic");
        if (profile.Dns != null) description += "\n" + string.Format(culture, T("WgDnsSummary"), profile.Dns);
        if (profile.IgnoreDns) description += "\n" + T(continuing ? "VpnDnsOff" : "WgIgnoreDns");
        if (draft?.Address?.Scheme == "http") description += "\n" + T("WgHttp");
        var commands = profile.Preview.Select(step => $"{T(step.Purpose)}\n{step.Command}");
        return new PlanRow(0, description, string.Join("\n", commands) + "\n" + T("WgSave") + "\nsystem configuration save", T("Undo"));
    }

    private async Task PrepareVpnTransferAsync()
    {
        var device = session;
        var snapshot = draft;
        if (device == null || snapshot == null || !VpnStage.IsEnabled || VpnFrom.SelectedItem is not WireGuardTunnel source ||
            VpnTo.SelectedItem is not WireGuardTunnel target) return;
        var text = VpnHost.Text?.Trim();
        bool includeManual = VpnManual.IsChecked == true;
        if (!IPAddress.TryParse(text, out var host) || host.AddressFamily != AddressFamily.InterNetwork || host.ToString() != text ||
            IPAddress.IsLoopback(host) || host.GetAddressBytes()[0] is 0 or >= 224 || snapshot.IsLocalAddress(host) ||
            !target.Covers(new IPNetwork(host, 32)))
        {
            vpnMessage = "VpnInvalidHost";
            RenderVpn();
            return;
        }
        void StageTransfer(bool temporary)
        {
            var plan = snapshot.StageTunnelTransfer(source.Name, target.Name, includeManual, host,
                temporaryProbe: temporary, retainProtected: true);
            vpnMessage = plan.Issue;
            vpnDetail = plan.Network;
            if (plan.Count > 0) OpenDraft();
            else RenderVpn();
        }
        if (VpnTemporaryProbe.IsVisible && VpnTemporaryProbe.IsChecked == true)
        {
            // До подтверждения не устанавливаем маршрут и не запускаем ping через другой интерфейс.
            StageTransfer(true);
            return;
        }
        using var request = new CancellationTokenSource();
        vpnProbe = request;
        RenderVpn();
        try
        {
            if (!await device.IsProbeRoutedThroughAsync(target, host, request.Token))
            {
                if (!request.IsCancellationRequested) vpnMessage = VpnTemporaryProbe.IsVisible ? "VpnOfferTemporary" : "VpnProbePath";
                return;
            }
            request.Token.ThrowIfCancellationRequested();
            bool replied = await device.ProbeTunnelAsync(target, host, request.Token);
            if (request.IsCancellationRequested || draft != snapshot || session != device || currentPage != "vpn" ||
                VpnFrom.SelectedItem != source || VpnTo.SelectedItem != target ||
                VpnHost.Text?.Trim() != text || (VpnManual.IsChecked == true) != includeManual) return;
            if (!replied) { vpnMessage = "VpnNoReply"; return; }
            StageTransfer(false);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (!request.IsCancellationRequested)
                vpnMessage = ex.Kind switch
                {
                    RouterError.Timeout => "TimeoutError",
                    RouterError.AuthenticationFailed => "ActiveLoginRequired",
                    RouterError.AccessDenied => "PermissionError",
                    RouterError.Unreachable => "NetworkError",
                    _ => "VpnProbeError"
                };
        }
        finally { vpnProbe = null; RenderVpn(); }
    }
}
