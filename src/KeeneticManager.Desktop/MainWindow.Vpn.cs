using System.Net;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using System.Text;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? vpnProbe;
    private CancellationTokenSource? vpnStateRead;
    private Dictionary<string, TunnelStatus> vpnStates = [];
    private RouteDraft? vpnSnapshot;
    private bool updatingVpn;
    private bool vpnWizardOpen;
    private bool vpnImportOpen;
    private VpnTunnelCard? vpnNoticeTarget;
    private TunnelRemovalCheck vpnRemovalCheck;
    private string? vpnMessage;
    private string? vpnDetail;
    private WireGuardTunnel? countedTunnel;
    private WireGuardTunnel? previousTunnel;
    private bool showVpnProbe;
    private int managedRouteCount, manualRouteCount, dnsRouteCount;
    private readonly ComboBoxItem allVpnRoutes = new();
    private int SuggestedBatchSize => remoteSession ? TunnelTransfer.RemoteBatchSize : TunnelTransfer.DefaultBatchSize;
    private int? SelectedBatchSize => VpnBatch.IsChecked != true ? 1 :
        VpnBatchSize.SelectedItem == allVpnRoutes ? null : VpnBatchSize.SelectedItem as int? ?? SuggestedBatchSize;
    private bool CanStartVpnPlan => connected && session != null && draft?.PlanCount == 0 && !openingFile &&
        connectionCancellation == null && applyCancellation == null && vpnProbe == null &&
        !Observing && !recoveryPending && duplicatePreviews.Count == 0;

    private void InitializeVpn()
    {
        DeletePreviousTunnel.Click += async (_, _) =>
        {
            if (currentPage != "plan" || !DeletePreviousTunnel.IsEffectivelyVisible || !CanStartVpnPlan ||
                JournalBlocked || previousTunnel == null || !draft!.Tunnels.Contains(previousTunnel)) return;
            await PrepareTunnelRemovalAsync(previousTunnel);
        };
        VpnCards.SizeChanged += (_, _) => ArrangeVpnCards();
        VpnCancelImport.Click += async (_, _) =>
        {
            if (!VpnCancelImport.IsEnabled || journalReview?.Tunnel is not { } pending ||
                draft is not { PlanCount: 0 }) return;
            if (!pending.RecordedImport) await PickWireGuardAsync(pending);
            else if (draft.StageImportCancellation(pending)) OpenDraft();
        };
        VpnAddTunnel.Click += (_, _) =>
        {
            if (!VpnAddTunnel.IsEffectivelyVisible || !VpnAddTunnel.IsEnabled) return;
            vpnImportOpen = !vpnImportOpen;
            EnableImported.IsChecked = false;
            CloseVpnEditors();
            OnVpnInputChanged();
        };
        VpnToolbar.SizeChanged += (_, _) =>
        {
            bool narrow = VpnToolbar.Bounds.Width < 590;
            Grid.SetRow(VpnActions, narrow ? 1 : 0);
            Grid.SetColumn(VpnActions, narrow ? 0 : 1);
            Grid.SetColumnSpan(VpnActions, narrow ? 2 : 1);
            VpnActions.Margin = narrow ? new(0, 10, 0, 0) : default;
        };
        VpnSelectors.SizeChanged += (_, _) =>
        {
            bool stacked = VpnSelectors.Bounds.Width < 600;
            if (stacked == (VpnSelectors.ColumnDefinitions.Count == 2)) return;
            VpnSelectors.ColumnDefinitions = new ColumnDefinitions(stacked ? "*,Auto" : "*,Auto,*");
            VpnSelectors.RowDefinitions = new RowDefinitions(stacked ? "Auto,Auto,Auto,Auto" : "Auto,Auto");
            Grid.SetRow(VpnToHeader, stacked ? 2 : 0);
            Grid.SetRow(VpnTo, stacked ? 3 : 1);
            Grid.SetColumn(VpnToHeader, stacked ? 0 : 2);
            Grid.SetColumn(VpnTo, stacked ? 0 : 2);
            Grid.SetRowSpan(VpnSwap, stacked ? 3 : 1);
            VpnSwapIcon.RenderTransform = stacked ? new Avalonia.Media.RotateTransform(90) : null;
        };
        VpnStartTransfer.Click += (_, _) =>
        {
            if (VpnStartTransfer.IsEffectivelyVisible && VpnStartTransfer.IsEnabled) OpenVpnWizard();
        };
        ImportWireGuard.Click += async (_, _) => await PickWireGuardAsync();
        VpnPageButton.Click += (_, _) =>
        {
            if (vpnWizardOpen) ReturnToVpnOverview();
            else ShowPage("vpn");
        };
        VpnFrom.SelectionChanged += (_, args) => ChangeVpnDirection(VpnFrom, VpnTo, args);
        VpnTo.SelectionChanged += (_, args) => ChangeVpnDirection(VpnTo, VpnFrom, args);
        VpnSwap.Click += (_, _) =>
        {
            if (VpnSwap.IsEnabled) VpnFrom.SelectedItem = VpnTo.SelectedItem;
        };
        VpnTemporaryProbe.IsCheckedChanged += (_, _) => OnVpnInputChanged();
        object[] sizes = [.. TunnelTransfer.BatchSizes, allVpnRoutes];
        VpnBatchSize.ItemsSource = sizes;
        VpnBatchSize.SelectionChanged += (_, _) => OnVpnInputChanged();
        VpnBatch.IsCheckedChanged += (_, _) => OnVpnInputChanged();
        VpnUseStartup.IsCheckedChanged += (_, _) => OnVpnInputChanged();
        VpnHost.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBox.TextProperty) return;
            VpnTemporaryProbe.IsChecked = false;
            OnVpnInputChanged();
        };
        VpnStage.Click += async (_, _) => await PrepareVpnTransferAsync();
    }

    private void OfferPreviousTunnelRemoval(RouteDraft snapshot, TunnelTransfer? transfer)
    {
        // Предложение относится к проверенному снимку. Удаление всегда идёт отдельным планом.
        previousTunnel = transfer == null ? null : snapshot.Tunnels.FirstOrDefault(t =>
            t.Name == transfer.Source && TunnelRemoval.IsUnbound(snapshot, t));
    }

    private void ArrangeVpnCards()
    {
        int count = VpnCards.Children.Count;
        int columns = count > 1 && VpnCards.Bounds.Width >= 780 ? 2 : 1;
        int rows = (count + columns - 1) / columns;
        if (VpnCards.ColumnDefinitions.Count == columns && VpnCards.RowDefinitions.Count == rows) return;
        VpnCards.ColumnDefinitions = new ColumnDefinitions(columns == 2 ? "*,*" : "*");
        VpnCards.RowDefinitions.Clear();
        for (int i = 0; i < rows; i++) VpnCards.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (int i = 0; i < count; i++)
        {
            Grid.SetColumn(VpnCards.Children[i], i % columns);
            Grid.SetRow(VpnCards.Children[i], i / columns);
        }
    }

    private void CloseVpnEditors()
    {
        foreach (VpnTunnelCard card in VpnCards.Children) card.NameEditor.IsVisible = false;
    }

    private void AddTunnelCard(RouteDraft snapshot, WireGuardTunnel tunnel)
    {
        int dnsCount = snapshot.TunnelDnsRoutes(tunnel.Name).Count;
        int total = snapshot.TunnelRoutes(tunnel.Name).Count + dnsCount;
        var card = new VpnTunnelCard
        {
            DataContext = tunnel, RouteCount = total, DnsRouteCount = dnsCount,
            IsUnbound = total == 0 && TunnelRemoval.IsUnbound(snapshot, tunnel)
        };
        VpnCards.Children.Add(card);
        bool CanEdit() => currentPage == "vpn" && !vpnWizardOpen && CanStartVpnPlan && !JournalBlocked &&
            draft!.Tunnels.Contains(tunnel);

        card.Rename.Click += (_, _) =>
        {
            if (!CanEdit() || !card.Rename.IsEnabled) return;
            CloseVpnEditors();
            card.NewName.Text = tunnel.DisplayName;
            card.NameEditor.IsVisible = true;
            OnVpnInputChanged();
            card.NewName.Focus();
            card.NewName.SelectAll();
        };
        card.CancelName.Click += (_, _) =>
        {
            card.NameEditor.IsVisible = false;
            RenderVpn();
        };
        card.StageName.Click += (_, _) =>
        {
            if (!CanEdit() || !card.NameEditor.IsVisible || !card.StageName.IsEnabled ||
                draft?.StageTunnelRename(tunnel.Name, card.NewName.Text ?? "") != true) return;
            card.NameEditor.IsVisible = false;
            OpenDraft();
        };
        card.Toggle.Click += (_, _) =>
        {
            if (!CanEdit() || !card.Toggle.IsEffectivelyVisible || tunnel.Enabled is not bool enabled) return;
            if (draft!.StageTunnelState(tunnel.Name, !enabled)) OpenDraft();
            else
            {
                vpnNoticeTarget = card;
                vpnMessage = "VpnSwitchConflict";
                RenderVpn();
            }
        };
        card.Delete.Click += async (_, _) =>
        {
            if (!CanEdit() || !card.Delete.IsEffectivelyVisible || !card.Delete.IsEnabled) return;
            await PrepareTunnelRemovalAsync(tunnel, card);
        };
        card.ShowReference.Click += (_, _) =>
        {
            if (currentPage != "vpn" || !card.ShowReference.IsEffectivelyVisible || vpnNoticeTarget != card ||
                draft != snapshot || configurationText != snapshot.Baseline || !ConfigurationPageButton.IsEnabled ||
                vpnRemovalCheck.First?.Line is not int number) return;
            ShowPage("configuration");
            if (number < 1 || number > ConfigurationText.LineCount) return;
            // При первом открытии редактор ещё не знает размер видимой области для прокрутки.
            ConfigurationText.UpdateLayout();
            var line = ConfigurationText.Document.GetLineByNumber(number);
            ConfigurationText.Select(line.Offset, line.Length);
            ConfigurationText.ScrollToLine(number);
            ConfigurationText.TextArea.Focus();
        };
    }

    private async Task PrepareTunnelRemovalAsync(WireGuardTunnel tunnel, VpnTunnelCard? card = null)
    {
        if (session is not { } client || draft is not { } snapshot || vpnProbe != null) return;
        using var request = new CancellationTokenSource();
        var page = currentPage;
        bool Current() => session == client && draft == snapshot && currentPage == page &&
            !request.IsCancellationRequested && !JournalBlocked && snapshot.PlanCount == 0;
        TransferProtection mode;
        try
        {
            vpnProbe = request;
            DeletePreviousTunnel.IsEnabled = false;
            mode = await client.PlanTransferProtectionAsync(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (ObjectDisposedException) when (!Current()) { return; }
        catch (RouterException ex)
        {
            if (!Current()) return;
            var message = ex.Kind == RouterError.FailSafePending ? "FailSafePending" : "FailSafeUnavailable";
            if (card == null) planMessage = message;
            else vpnMessage = message;
            return;
        }
        finally
        {
            vpnProbe = null;
            UpdatePlanView();
            RenderVpn();
        }
        if (!Current() || !CanStartVpnPlan || card?.StateMismatch.IsVisible == true) return;
        vpnRemovalCheck = snapshot.StageTunnelRemoval(tunnel.Name, mode);
        vpnMessage = vpnRemovalCheck.Issue;
        vpnDetail = null;
        vpnNoticeTarget = card;
        if (vpnMessage != null) { RenderVpn(); return; }
        previousTunnel = null;
        journalReview = null;
        planOrigin = "vpn";
        OpenDraft();
    }

    private void OpenVpnWizard(TunnelTransfer? previous = null)
    {
        if (currentPage != "vpn" || !CanStartVpnPlan || JournalBlocked || draft is not { Tunnels.Count: >= 2 }) return;
        var tunnels = draft.Tunnels;
        var sources = VpnCards.Children.OfType<VpnTunnelCard>().Where(card => card.RouteCount > 0).ToArray();
        if (sources.Length == 0) return;
        CloseVpnEditors();
        vpnImportOpen = false;
        vpnWizardOpen = true;
        updatingVpn = true;
        try
        {
            VpnFrom.ItemsSource = VpnTo.ItemsSource = tunnels;
            // Направление однозначно только при единственном источнике и одном другом туннеле.
            var source = previous != null ? tunnels.Single(t => t.Name == previous.Source)
                : sources.Length == 1 ? sources[0].Tunnel : null;
            VpnFrom.SelectedItem = source;
            VpnTo.SelectedItem = previous != null ? tunnels.Single(t => t.Name == previous.Target)
                : source != null && tunnels.Count == 2 ? tunnels.First(t => t != source) : null;
            showVpnProbe = previous?.ProbeHost != null;
            VpnHost.Text = previous?.ProbeHost?.ToString() ?? "8.8.8.8";
            VpnTemporaryProbe.IsChecked = previous?.TemporaryRoute != null;
            VpnUseStartup.IsChecked = remoteSession && previous?.ReplaceStartup == true;
            if (previous == null) VpnAdvanced.IsExpanded = false;
            VpnBatch.IsChecked = previous?.Batched ?? true;
            VpnBatchSize.SelectedItem = previous is { BatchSize: null } ? allVpnRoutes :
                previous is { BatchSize: > 1 } ? previous.BatchSize.Value : SuggestedBatchSize;
        }
        finally { updatingVpn = false; }
        OnVpnInputChanged();
        VpnPage.ScrollToHome();
        (VpnFrom.SelectedItem == null ? VpnFrom : VpnTo).Focus();
    }

    private void ReturnToVpnDirection()
    {
        if (currentPage == "plan" && applyCancellation == null && draft?.Transfer is { } transfer)
        {
            // Убираем только предварительный план. При следующем переходе связь проверяется заново.
            draft.Undo(0);
            planMessage = lastCommand = null;
            UpdatePlanView();
            ShowPage("vpn");
            OpenVpnWizard(transfer);
        }
    }

    private void CloseVpnWizard()
    {
        vpnProbe?.Cancel();
        if (!vpnWizardOpen) return;
        vpnWizardOpen = false;
        vpnMessage = vpnDetail = null;
    }

    private void ReturnToVpnOverview()
    {
        CloseVpnWizard();
        RenderVpn();
        VpnPage.ScrollToHome();
        VpnStartTransfer.Focus();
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
            if (changed.SelectedItem is WireGuardTunnel selected)
            {
                if (other.SelectedItem == selected)
                    other.SelectedItem = args.RemovedItems.OfType<WireGuardTunnel>().FirstOrDefault();
                if (other.SelectedItem == null && draft?.Tunnels.Count == 2)
                    other.SelectedItem = draft.Tunnels.First(tunnel => tunnel != selected);
            }
            showVpnProbe = false;
            VpnTemporaryProbe.IsChecked = false;
        }
        finally { updatingVpn = false; }
        OnVpnInputChanged();
    }

    private void OnVpnInputChanged()
    {
        if (updatingVpn) return;
        vpnProbe?.Cancel();
        vpnNoticeTarget = null;
        vpnMessage = null;
        vpnDetail = null;
        RenderVpn();
    }

    private async Task RefreshVpnStatesAsync()
    {
        vpnStateRead?.Cancel();
        if (!connected || session is not { } client || draft is not { Tunnels.Count: > 0 } snapshot) return;
        using var request = new CancellationTokenSource();
        vpnStateRead = request;
        try
        {
            var states = await client.ReadTunnelStatesAsync(snapshot.Tunnels, request.Token);
            if (request.IsCancellationRequested || currentPage != "vpn" || draft != snapshot || session != client) return;
            vpnStates = states;
            RefreshVpnItemTemplate();
            RenderVpn();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (request.IsCancellationRequested || session != client) { }
        catch (RouterException ex)
        {
            if (ex.Kind == RouterError.AuthenticationFailed && !request.IsCancellationRequested && draft == snapshot)
                EndExpiredSession(client);
        }
        finally { if (vpnStateRead == request) vpnStateRead = null; }
    }

    private (string Label, bool? Color) TunnelDisplay(WireGuardTunnel tunnel) =>
        VpnTunnelCard.StateDisplay(tunnel.Enabled, vpnStates.GetValueOrDefault(tunnel.Name));

    private void RenderTunnelState(TextBlock label, WireGuardTunnel? tunnel)
    {
        label.IsVisible = tunnel != null;
        if (tunnel == null) return;
        var state = TunnelDisplay(tunnel);
        label.Text = T(state.Label);
        VpnTunnelCard.SetStateColor(label, state.Color);
    }

    private void RenderVpn()
    {
        VpnPageButton.Content = T("VpnTitle");
        if (updatingVpn) return;
        if (vpnSnapshot != draft)
        {
            updatingVpn = true;
            vpnStates.Clear();
            vpnSnapshot = draft;
            CloseVpnWizard();
            vpnImportOpen = false;
            vpnMessage = vpnDetail = null;
            vpnNoticeTarget = null;
            VpnFrom.ItemsSource = VpnTo.ItemsSource = null;
            VpnCards.Children.Clear();
            VpnCards.RowDefinitions.Clear();
            if (draft != null && connected)
                foreach (var tunnel in draft.Tunnels) AddTunnelCard(draft, tunnel);
            ArrangeVpnCards();
            updatingVpn = false;
        }
        if (currentPage != "vpn") return;
        var online = connected && session != null && draft != null;
        var count = online ? draft!.Tunnels.Count : 0;
        var pending = online ? journalReview?.Tunnel : null;
        var resuming = pending != null;
        if (count < 2 || resuming) CloseVpnWizard();
        VpnOverview.IsVisible = !vpnWizardOpen;
        VpnTransfer.IsVisible = vpnWizardOpen;
        VpnIntro.Text = T(!online ? "VpnOffline" : count switch { 0 => "VpnMissing", 1 => "VpnSingle", _ => "VpnIntro" });
        if (count > 1) VpnIntro.Text += $" · {count}";
        VpnCards.IsVisible = count > 0;
        VpnAddTunnel.IsVisible = count > 0 && !resuming;
        VpnAddTunnel.Content = T(vpnImportOpen ? "Cancel" : "VpnAddTunnel");
        VpnImportTitle.Text = T(resuming ? "WgResumeTitle" : "VpnImportTitle");
        VpnPendingDetails.IsVisible = resuming;
        VpnPendingName.Text = pending?.Label ?? "";
        VpnPendingHint.Text = T(pending?.NeedsSetup == true ? "WgContinueHint" :
            pending?.RecordedImport == false ? "WgLegacyHint" : "WgResumeHint");
        if (pending is { PolicyExclusions: > 0 })
            VpnPendingHint.Text += "\n" + string.Format(culture, T("WgPolicyExclusions"), pending.PolicyExclusions);
        VpnInternetOption.IsVisible = !resuming;
        InternetImportedLabel.Text = T("WgInternet");
        AutomationProperties.SetName(InternetImported, InternetImportedLabel.Text);
        VpnImport.IsVisible = online && !vpnWizardOpen && (count == 0 || resuming || vpnImportOpen);
        RenderBackButton();
        VpnActions.IsVisible = count > 0 && !resuming;
        VpnStartTransfer.Content = T("VpnStartTransfer");
        VpnStartTransfer.IsVisible = count >= 2 && !resuming;
        VpnTransferStep.Text = T("VpnTransferStep");
        VpnTransferTitle.Text = T("VpnTransferTitle");
        VpnFrom.PlaceholderText = VpnTo.PlaceholderText = T("VpnChoose");
        ImportWireGuard.Content = T(resuming ? "WgResumeFile" : "WgImport");
        EnableImported.IsVisible = !resuming;
        EnableImported.Content = T("WgEnableOption");
        ToolTip.SetTip(ImportWireGuard, resuming ? VpnPendingHint.Text : T("WgImportHint"));
        ImportWireGuard.IsEnabled = CanStartVpnPlan && (!JournalBlocked || resuming);
        VpnCancelImport.Content = T("WgCancelImport");
        VpnCancelImport.IsVisible = resuming;
        VpnCancelImport.IsEnabled = resuming && ImportWireGuard.IsEnabled;
        var editable = CanStartVpnPlan && !JournalBlocked;
        VpnAddTunnel.IsEnabled = editable;
        VpnStartTransfer.IsEnabled = VpnStartTransfer.IsVisible && editable &&
            VpnCards.Children.OfType<VpnTunnelCard>().Any(card => card.RouteCount > 0);
        foreach (VpnTunnelCard card in VpnCards.Children)
        {
            card.Render(T, culture, editable, vpnStates.GetValueOrDefault(card.Tunnel.Name),
                snapshotReady: online && !JournalBlocked && !recoveryPending);
            card.Notice.IsVisible = false;
            card.ShowReference.IsVisible = false;
        }
        RenderVpnTransfer(editable);
    }

    private void RenderVpnTransfer(bool editable)
    {
        VpnFromLabel.Text = T("VpnFrom");
        VpnToLabel.Text = T("VpnTo");
        AutomationProperties.SetName(VpnFrom, VpnFromLabel.Text);
        AutomationProperties.SetName(VpnTo, VpnToLabel.Text);
        AutomationProperties.SetName(VpnSwap, T("VpnSwap"));
        ToolTip.SetTip(VpnSwap, T("VpnSwap"));
        var source = VpnFrom.SelectedItem as WireGuardTunnel;
        var target = VpnTo.SelectedItem as WireGuardTunnel;
        var hasPair = source != null && target != null && source != target;
        RenderTunnelState(VpnFromState, source);
        RenderTunnelState(VpnToState, target);
        VpnSwap.IsEnabled = hasPair;
        VpnHostLabel.Text = string.Format(culture, T("VpnHost"), target?.ChoiceLabel);
        if (source != countedTunnel)
        {
            countedTunnel = source;
            var routes = source == null ? [] : draft!.TunnelRoutes(source.Name);
            managedRouteCount = routes.Count(route => RouteDraft.Owners(route).Length > 0);
            manualRouteCount = routes.Count - managedRouteCount;
            dnsRouteCount = source == null ? 0 : draft!.TunnelDnsRoutes(source.Name).Count;
        }
        var ipv4Count = managedRouteCount + manualRouteCount;
        var transferCount = ipv4Count + dnsRouteCount;
        VpnDirection.Text = hasPair ? $"{source!.ChoiceLabel}  →  {target!.ChoiceLabel}" :
            T(source == null ? "VpnChooseSource" : "VpnChooseTarget");
        VpnCounts.IsVisible = source != null;
        VpnCounts.Text = transferCount > 0
            ? string.Format(culture, T("VpnCounts"), managedRouteCount, manualRouteCount, dnsRouteCount, transferCount) : T("VpnNoRoutes");
        var liveEnabled = target == null ? null : vpnStates.GetValueOrDefault(target.Name).Enabled;
        var mismatch = liveEnabled.HasValue && target?.Enabled != null && target.Enabled != liveEnabled;
        var disabled = liveEnabled == false || target?.Enabled == false;
        var canTransfer = VpnTransfer.IsVisible && transferCount > 0 && hasPair && !disabled;
        VpnStage.IsVisible = canTransfer;
        VpnAdvanced.Header = T("VpnAdvanced");
        VpnFileChoice.IsVisible = canTransfer && remoteSession;
        VpnUseStartup.IsEnabled = editable && remoteSession;
        VpnFileOffer.Text = T("VpnFileOffer");
        VpnUseStartupLabel.Text = T("VpnUseStartup");
        var replaceStartup = remoteSession && VpnUseStartup.IsChecked == true;
        VpnAdvanced.IsVisible = VpnBatchOptions.IsVisible = canTransfer && ipv4Count > 1 && !replaceStartup;
        VpnBatch.IsEnabled = editable;
        VpnBatch.Content = T("VpnBatch");
        VpnBatchSizeLabel.Text = T("VpnBatchSize");
        AutomationProperties.SetName(VpnBatchSize, VpnBatchSizeLabel.Text);
        VpnBatchSize.IsEnabled = editable && VpnBatch.IsChecked == true;
        allVpnRoutes.Content = T("VpnBatchAll");
        int overlap = Math.Min(ipv4Count, SelectedBatchSize ?? ipv4Count);
        VpnBatchDetails.IsVisible = VpnBatchOptions.IsVisible;
        VpnBatchDetails.Text = string.Format(culture, T("VpnBatchDetails"), overlap);
        VpnBatchWarning.IsVisible = VpnBatchOptions.IsVisible && SelectedBatchSize == null && overlap > TunnelTransfer.DefaultBatchSize;
        VpnBatchWarning.Text = string.Format(culture, T("VpnBatchWarning"), SuggestedBatchSize);
        VpnDnsNotice.IsVisible = canTransfer && dnsRouteCount > 0 && !replaceStartup;
        VpnDnsNotice.Text = T(ipv4Count == 0 ? "VpnDnsOnlyNotice" : "VpnDnsNotice");
        VpnRemoteNotice.IsVisible = canTransfer && remoteSession;
        VpnRemoteNotice.Text = T(replaceStartup ? "VpnFileRisk" : "VpnRemoteNotice");
        VpnHostLabel.IsVisible = VpnHost.IsVisible = canTransfer && showVpnProbe;
        VpnTemporaryProbe.IsVisible = VpnHost.IsVisible && target?.Enabled == true && !replaceStartup;
        VpnTemporaryLabel.Text = T("VpnTemporaryLabel");
        AutomationProperties.SetName(VpnTemporaryProbe, VpnTemporaryLabel.Text);
        VpnStage.Content = T(replaceStartup ? "VpnFileStage" : !showVpnProbe ? "VpnStage" :
            VpnTemporaryProbe.IsChecked == true ? "VpnStageTemporary" : "VpnStageProbe");
        VpnStage.IsEnabled = canTransfer && editable;
        var state = !connected ? null : vpnWizardOpen && vpnProbe != null ? "VpnProbing" :
            vpnMessage ?? (draft?.PlanCount > 0 ? "ServicePendingPlan" :
                vpnWizardOpen && hasPair && disabled ? mismatch ? "VpnStateMismatch" : "VpnEnableTarget" : null);
        var status = vpnWizardOpen ? VpnTransferStatus :
            state == "VpnSwitchConflict" || state?.StartsWith("VpnDelete", StringComparison.Ordinal) == true
                ? vpnNoticeTarget?.Notice ?? VpnManagementStatus :
            VpnImport.IsVisible && (state == "JournalReadFailed" || state?.StartsWith("Wg", StringComparison.Ordinal) == true)
                ? VpnStatus : VpnManagementStatus;
        VpnStatus.IsVisible = VpnManagementStatus.IsVisible = VpnTransferStatus.IsVisible = false;
        status.IsVisible = state != null;
        if (state is "VpnDeleteReferences" or "VpnDeleteRoutes" && vpnRemovalCheck.First is { } first)
        {
            var location = string.Format(culture, T("SnapshotLine"), first.Line, SnapshotCommandLabel(first.Command));
            var key = (vpnRemovalCheck.Count, first.Command) switch
            {
                (1, "ip policy › no permit global") => "VpnDeletePolicyDenied",
                (1, "ip policy › permit global") => "VpnDeletePolicyAllowed",
                _ => state
            };
            status.Text = string.Format(culture, T(key), vpnRemovalCheck.Count, location);
            if (vpnNoticeTarget is { } card && status == card.Notice && configurationText == draft?.Baseline)
            {
                card.ShowReference.Content = T("VpnShowReference");
                card.ShowReference.IsVisible = true;
                card.ShowReference.IsEnabled = editable;
            }
        }
        else status.Text = state == null ? "" : string.Format(culture, T(state), state == "VpnEnableTarget" ? target?.ChoiceLabel : vpnDetail);
    }

    private async Task PickWireGuardAsync(PendingTunnel? cancel = null)
    {
        if (!VpnImport.IsVisible || !ImportWireGuard.IsEnabled || draft == null) return;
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
                (profile.IgnoreDns ? "\n" + T("VpnDnsOff") : "") +
                (profile.Pending is { PolicyExclusions: > 0 } pending ?
                    "\n" + string.Format(culture, T("WgPolicyExclusions"), pending.PolicyExclusions) : ""),
                "system configuration save", T("Undo"));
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
        if (!vpnWizardOpen || device == null || snapshot == null || !VpnStage.IsEnabled || VpnFrom.SelectedItem is not WireGuardTunnel source ||
            VpnTo.SelectedItem is not WireGuardTunnel target) return;
        using var request = new CancellationTokenSource();
        vpnProbe = request;
        RenderVpn();
        bool StillCurrent() => vpnWizardOpen && !request.IsCancellationRequested && draft == snapshot && session == device &&
            currentPage == "vpn" && VpnFrom.SelectedItem == source && VpnTo.SelectedItem == target;
        try
        {
            var status = await device.ReadTunnelStatusAsync(source.Name, target.Name, request.Token);
            if (!StillCurrent()) return;
            IPAddress? host = null;
            bool temporary = false;
            if (status.Online == null && showVpnProbe)
            {
                var text = VpnHost.Text?.Trim();
                if (!IPAddress.TryParse(text, out host) || host.ToString() != text || !snapshot.IsValidProbeHost(target, host))
                {
                    vpnMessage = "VpnInvalidHost";
                    return;
                }
                temporary = VpnTemporaryProbe.IsVisible && VpnTemporaryProbe.IsChecked == true;
                if (!temporary)
                {
                    if (!await device.IsProbeRoutedThroughAsync(target, host, request.Token))
                    {
                        if (StillCurrent()) vpnMessage = VpnTemporaryProbe.IsVisible ? "VpnOfferTemporary" : "VpnProbePath";
                        return;
                    }
                    if (!StillCurrent()) return;
                    var replied = await device.ProbeTunnelAsync(target, host, request.Token);
                    if (!StillCurrent()) return;
                    if (!replied) { vpnMessage = "VpnNoReply"; return; }
                }
            }
            showVpnProbe = status.Online == null;
            var protection = await device.PlanTransferProtectionAsync(request.Token);
            if (!StillCurrent()) return;
            var plan = snapshot.StageTunnelTransfer(source.Name, target.Name, status, host, temporary, SelectedBatchSize,
                protection, replaceStartup: remoteSession && VpnUseStartup.IsChecked == true);
            vpnMessage = plan.Issue;
            vpnDetail = plan.Network;
            if (plan.Count > 0) OpenDraft();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (!StillCurrent()) { }
        catch (RouterException ex)
        {
            if (StillCurrent())
                vpnMessage = ex.Kind switch
                {
                    RouterError.FailSafeUnavailable => "FailSafeUnavailable",
                    RouterError.FailSafePending => "FailSafePending",
                    RouterError.Timeout => "TimeoutError",
                    RouterError.AuthenticationFailed => "ActiveLoginRequired",
                    RouterError.AccessDenied => "PermissionError",
                    RouterError.NameResolutionFailed => "RouterDnsError",
                    RouterError.Unreachable => "NetworkError",
                    _ => showVpnProbe ? "VpnProbeError" : "VpnStatusError"
                };
        }
        finally { vpnProbe = null; RenderVpn(); }
    }
}
