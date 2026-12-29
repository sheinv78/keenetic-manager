using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private RockBlackCatalog? catalog;
    private IReadOnlyDictionary<string, ServiceProfile> catalogProfiles = new Dictionary<string, ServiceProfile>();
    private IEnumerable<string> CatalogNames => catalog == null ? ServiceProfile.LegacyCatalogNames : catalogProfiles.Keys;
    private CancellationTokenSource? serviceRead;

    private string CatalogInfo => catalog == null ? T("CatalogHint") :
        string.Format(culture, T("CatalogInfo"), catalog.Profiles.Count, catalog.Date.ToString("d", culture), catalog.Revision[..12]);

    private void AcceptCatalog(RockBlackCatalog snapshot, bool persist = true)
    {
        try
        {
            if (persist)
            {
                snapshot.SaveCache(addressFile + ".catalog.zip");
                ClearCandidate();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            updateStorageError = true;
            if (catalog != null) return;
        }
        if (catalog != null) ResetComments();
        catalog = snapshot;
        catalogProfiles = snapshot.Profiles.ToDictionary(profile => profile.Name);
        catalogUnavailable = false;
        catalogCheckFailed = false;
        if (RouteTabs.SelectedItem == ActiveTab) RenderActiveRoutes();
        RefreshRows();
        RefreshServiceNames();
        if (CatalogService.SelectedItem is string selected && !customProfiles.ContainsKey(selected))
            serviceProfile = catalogProfiles.GetValueOrDefault(selected);
        RenderServices();
    }
    private ServiceProfile? serviceProfile;
    private string? serviceMessage;
    private string? conflictingNetwork;
    private readonly Dictionary<string, string> customProfiles = new(StringComparer.OrdinalIgnoreCase);
    private string? customMessage;
    private string ProfilesDirectory => serviceWorkspace is { } id
        ? Path.Combine(addressFile + ".profiles", id.ToString("N")) : addressFile + ".profiles";

    private IEnumerable<string> AllServiceNames => CatalogNames.Concat(customProfiles.Keys.Order())
        .Concat(boundServices).Distinct();

    private RouteReport? serviceReport;
    private IReadOnlyList<SnapshotService> snapshotServices = [];
    private HashSet<string> boundServices = [];

    private HashSet<string> coverageOwners = [];
    private bool calculatingCoverage;
    private (RouteReport Report, string Name, IReadOnlyList<CoverageRule> Before, IReadOnlyList<CoverageRule> After)? coveragePreview;

    internal async Task CompareCoverageAsync()
    {
        if (calculatingCoverage || ServiceReport is not { } snapshot || ComparisonService.SelectedItem is not string name ||
            !coverageOwners.Contains(name)) return;
        calculatingCoverage = true;
        RenderCoverage();
        try
        {
            var result = await Task.Run(() => (snapshot, name, Core.ServiceCoverage.Calculate(snapshot),
                Core.ServiceCoverage.Calculate(snapshot, name)));
            if (ReferenceEquals(snapshot, ServiceReport) && Equals(ComparisonService.SelectedItem, name)) coveragePreview = result;
        }
        finally
        {
            calculatingCoverage = false;
            RenderCoverage();
        }
    }

    private void RenderCoverage()
    {
        var name = ComparisonService.SelectedItem as string;
        CompareCoverage.IsVisible = name != null && coverageOwners.Contains(name);
        CompareCoverage.IsEnabled = !calculatingCoverage;
        CompareCoverage.Content = T(calculatingCoverage ? "CoverageWorking" : "CompareServiceCoverage");
        if (coveragePreview is { } result && ReferenceEquals(ServiceReport, result.Report) && name == result.Name)
        {
            CoveragePanel.IsVisible = true;
            CoverageHint.Text = T("CoverageHint");
            CoverageBeforeTitle.Text = string.Format(culture, T("CoverageBefore"), result.Before.Count);
            CoverageAfterTitle.Text = string.Format(culture, T("CoverageAfter"), name, result.After.Count);
            CoverageBefore.ItemsSource = result.Before;
            CoverageAfter.ItemsSource = result.After;
        }
        else
        {
            coveragePreview = null;
            CoveragePanel.IsVisible = false;
            CoverageBefore.ItemsSource = CoverageAfter.ItemsSource = null;
        }
    }

    private void RefreshServiceNames()
    {
        if (!ReferenceEquals(ServiceReport, serviceReport))
        {
            serviceReport = ServiceReport;
            ResetProfileComparison();
            coverageOwners = serviceReport?.Routes.SelectMany(RouteDraft.Owners).ToHashSet() ?? [];
            snapshotServices = serviceReport?.ReadServices() ?? [];
            boundServices = snapshotServices.Where(s => s.HasBinding).Select(s => s.Name).ToHashSet();
        }
        try
        {
            customProfiles.Clear();
            if (Directory.Exists(ProfilesDirectory))
                foreach (var path in Directory.EnumerateFiles(ProfilesDirectory, "profile-*.txt"))
                    customProfiles.TryAdd(Path.GetFileNameWithoutExtension(path)[8..], path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { customMessage = "ProfileStorageError"; }
        var selected = ComparisonService.SelectedItem;
        var names = AllServiceNames.ToArray();
        if (!ComparisonService.Items.Cast<string>().SequenceEqual(names))
        {
            ComparisonService.ItemsSource = names;
            ComparisonService.SelectedItem = selected is string name && names.Contains(name) ? name : names.FirstOrDefault();
        }
        RefreshCoverage();
        FilterServiceNames();
    }

    private void FilterServiceNames()
    {
        var current = CatalogService.SelectedItem as string;
        var query = CatalogSearch.Text?.Trim() ?? "";
        var names = AllServiceNames.Where(name =>
            ServiceProfile.DisplayLabel(name).Contains(query, StringComparison.OrdinalIgnoreCase) &&
            MatchesServiceFilter(name)).ToArray();
        if (CatalogService.Items.Cast<string>().SequenceEqual(names)) return;
        CatalogService.ItemsSource = names;
        CatalogService.SelectedItem = current != null && names.Contains(current) ? current : names.FirstOrDefault();
    }

    private void CreateCustomProfile()
    {
        var name = CustomName.Text?.Trim() ?? "";
        if (previewRequest != null) return;
        try
        {
            var content = CustomNetworks.Text ?? "";
            if (!string.IsNullOrWhiteSpace(CustomDomains.Text))
            {
                if (previewProfile?.Snapshot == null) return;
                content = previewProfile.Snapshot.Serialize();
            }
            else if (content.TrimStart().StartsWith('{')) throw new InvalidDataException();
            var profile = ServiceProfile.FromSavedProfile(name, content);
            RefreshServiceNames();
            if (AllServiceNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                customMessage = "ProfileNameUsed";
                RenderServices();
                return;
            }
            var path = Path.Combine(ProfilesDirectory, $"profile-{name}.txt");
            PrivateFile.WriteText(path, content, overwrite: false);
            ResetCatalogFilters();
            RefreshServiceNames();
            CatalogService.SelectedItem = name;
            serviceProfile = profile;
            customMessage = null;
            CustomName.Text = CustomNetworks.Text = CustomDomains.Text = "";
            ClearDnsResults();
            ManualNetworks.IsExpanded = ImportSources.IsExpanded = false;
            ShowServiceEditor(false);
        }
        catch (InvalidDataException) { customMessage = "ProfileInvalid"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { customMessage = "ProfileStorageError"; }
        RenderServices();
    }

    private void ShowServiceEditor(bool open)
    {
        if (!open && CustomServiceEditor.IsVisible)
        {
            StopObserving();
            previewRequest?.Cancel();
        }
        CustomServiceEditor.IsVisible = open;
        ServiceBrowser.IsVisible = !open;
        RenderBackButton();
        ServicesPage.ScrollToHome();
        if (open) CustomName.Focus();
    }

    private void ArrangeServices()
    {
        var size = ServicesPage.Bounds.Size;
        var wide = size.Width >= 820;
        Grid.SetColumn(ServicePane, wide ? 1 : 0);
        Grid.SetRow(ServicePane, wide ? 0 : 1);
        ServicePane.Margin = wide ? new(16, 0, 0, 0) : new(0, 12, 0, 0);
        ServicePane.Width = wide ? Math.Clamp(size.Width * 0.3, 360, 420) : double.NaN;
        ServicePane.MaxHeight = wide ? size.Height : double.PositiveInfinity;

        // Высота плитки вместе с отступами. В узком окне оставляем место под сведения о сервисе.
        int rowHeight = serviceDns.Count > 0 ? 88 : 70;
        var available = size.Deflate(CatalogPane.BorderThickness).Deflate(CatalogPane.Padding).Height -
            CatalogHeader.DesiredSize.Height;
        var rows = Math.Floor((wide ? available : available - 260) / rowHeight);
        CatalogService.MaxHeight = Math.Max(wide ? 1 : 2, rows) * rowHeight;
        ArrangeServiceNetworks();
    }

    private void InitializeServices()
    {
        InitializeProfileComparison();
        CompareCoverage.Click += async (_, _) => await CompareCoverageAsync();
        ServiceDetailsContent.SizeChanged += (_, _) => ArrangeServiceNetworks();
        ServicesPage.SizeChanged += (_, _) => ArrangeServices();
        CatalogHeader.SizeChanged += (_, _) => ArrangeServices();
        CatalogService.SizeChanged += (_, args) =>
        {
            if (CatalogService.ItemsPanelRoot is UniformGrid tiles)
                tiles.Columns = Math.Max(1, (int)(args.NewSize.Width / 190));
        };
        ServicesPageButton.Click += (_, _) => { RefreshServiceNames(); ShowPage("services"); };
        CreateService.Click += (_, _) => ShowServiceEditor(true);
        RefreshTileTemplate();
        CoverageFilter.SelectionChanged += (_, _) => FilterServiceNames();
        CatalogSearch.TextChanged += (_, _) => FilterServiceNames();
        CatalogService.ItemsSource = CatalogNames;
        CatalogService.SelectedIndex = 0;
        CatalogService.SelectionChanged += (_, _) =>
        {
            ServiceDetailsScroll.ScrollToHome();
            CustomServiceDetails.IsExpanded = false;
            if (currentPage == "services" && CatalogService.SelectedItem is string selected)
                ComparisonService.SelectedItem = selected;
            serviceProfile = CatalogService.SelectedItem is string key ? catalogProfiles.GetValueOrDefault(key) : null;
            serviceMessage = null;
            RenderServices();
        };
        ServiceExit.SelectionChanged += (_, _) => { serviceMessage = null; RenderServices(); };
        LoadService.Click += async (_, _) => await LoadServiceAsync();
        RefreshCatalog.Click += async (_, _) => await CheckUpdatesAsync(catalogOnly: true);
        InitializeServiceBuilder();
        InitializeServiceRefresh();
        SaveCustomService.Click += (_, _) => CreateCustomProfile();
        ServiceTunnel.SelectionChanged += (_, _) => { serviceMessage = null; RenderServices(); };
        ServiceProvider.SelectionChanged += (_, _) => { serviceMessage = null; RenderServices(); };
        ServiceByAddress.IsCheckedChanged += (_, _) => ChangeRoutingMode(ServiceByDns);
        ServiceByDns.IsCheckedChanged += (_, _) => ChangeRoutingMode(ServiceByAddress);
        EnterServiceDomains.Click += (_, _) =>
        {
            editingServiceDomains = !editingServiceDomains;
            RenderServices();
            if (editingServiceDomains) ServiceDomainInput.Focus();
        };
        ServiceDomainInput.TextChanged += (_, _) =>
        {
            if (serviceMessage is "ServiceInvalidDomains" or "ServiceSharedDns" or "DnsListDuplicate" ||
                editingServiceDomains && ServiceByDns.IsVisible != HasManualDomains)
            {
                serviceMessage = null;
                RenderServices();
            }
            else RenderServiceDestinations();
        };
        RouteViaTunnel.Click += async (_, _) => await RouteServiceAsync(ServiceTunnel);
        RouteDirect.Click += async (_, _) => await RouteServiceAsync(ServiceProvider);
        RouteAutomatic.Click += async (_, _) => await RouteServiceAsync(null);
        AddServiceToPlan.Click += (_, _) =>
        {
            ResetCatalogFilters();
            RefreshServiceNames();
            ShowPage("services");
            CatalogSearch.Focus();
        };
    }

    private static void SetServiceDestinations(ComboBox picker, IEnumerable<string>? choices)
    {
        var selected = picker.SelectedItem as string;
        var names = choices?.ToArray() ?? [];
        picker.ItemsSource = names;
        picker.SelectedItem = names.Length == 1 ? names[0] : selected != null && names.Contains(selected) ? selected : null;
    }

    private void RenderDestination(ComboBox picker, TextBlock caption, Button action, string title, string missing)
    {
        action.Content = T(title);
        picker.IsVisible = picker.ItemCount > 1;
        picker.PlaceholderText = T("ChooseExit");
        picker.IsEnabled = serviceRead == null;
        caption.IsVisible = !picker.IsVisible;
        caption.Text = picker.SelectedItem is string target ? ExitLabel(target) : T(missing);
        action.IsEnabled = CanChangeDestination() &&
            picker.SelectedItem != null && ServiceActions.IsVisible;
    }

    private void RenderServiceDestinations()
    {
        RenderDestination(ServiceTunnel, TunnelCaption, RouteViaTunnel, "RouteViaTunnel", "NoServiceTunnel");
        RenderDestination(ServiceProvider, ProviderCaption, RouteDirect, "RouteDirect", "NoServiceProvider");
        RouteAutomatic.IsEnabled = CanChangeDestination(reset: true) && (!UseServiceDns || coverageRead == null);
    }

    private string ServiceDestinationScope(string name)
    {
        // Выбор выхода использует профиль целиком. Без него доступны только привязки роутера.
        var profile = serviceProfile?.Name == name ? serviceProfile : localProfiles.GetValueOrDefault(name);
        if (profile != null)
            return $"{T(profile.IsCatalog ? "ServiceCatalogScope" : "ServiceLocalScope")} ({profile.Networks.Count})";
        if (customProfiles.ContainsKey(name)) return T("ServiceLocalScope");
        var count = routingIndex?.BoundNetworkCount(name);
        return T("ServiceSavedScope") + (count > 0 ? $" ({count})" : "");
    }

    private void ReturnToService(string name, bool applied)
    {
        RefreshServiceNames();
        if (!CatalogService.Items.Contains(name)) ResetCatalogFilters();
        CatalogService.SelectedItem = name;
        ShowPage("services");
        serviceMessage = applied ? "PlanApplied" : null;
        RenderServices();
    }

    private bool UseServiceAddresses => ServiceByAddress.IsChecked == true;
    private bool UseServiceDns => ServiceByDns.IsVisible && ServiceByDns.IsChecked == true;
    private bool editingServiceDomains;
    private bool HasManualDomains => editingServiceDomains && !string.IsNullOrWhiteSpace(ServiceDomainInput.Text);
    private bool settingRoutingMode;
    private (RouteDraft? Draft, string? Name, string? Domains) serviceDomainSource;

    private void ChangeRoutingMode(CheckBox other)
    {
        if (settingRoutingMode) return;
        if (!UseServiceAddresses && !UseServiceDns)
        {
            (ServiceByDns.IsVisible ? other : ServiceByAddress).IsChecked = true;
            return;
        }
        serviceMessage = null;
        RenderServices();
    }

    private void RenderServiceRouting(string? name)
    {
        ServiceByAddress.Content = T("ServiceByAddress");
        ServiceByDns.Content = T("ServiceByDns");
        ServiceRouting.IsEnabled = serviceRead == null && applyCancellation == null && draft?.DnsRoutes == null;
        if (!ServiceActions.IsVisible || name == null || draft == null)
        {
            serviceDomainSource = default;
            editingServiceDomains = false;
            ServiceByDns.IsVisible = EnterServiceDomains.IsVisible = false;
            ServiceDomainScope.IsVisible = ServiceDomainInput.IsVisible = false;
            ServiceDomainInput.Text = "";
            return;
        }
        var profile = serviceProfile?.Name == name ? serviceProfile : localProfiles.GetValueOrDefault(name);
        var domains = profile?.Domains is { Count: > 0 } names ? names : null;
        var list = domains == null ? draft.NamedServiceList(name) : null;
        var text = domains != null ? string.Join('\n', domains) : list != null ? string.Join('\n', list.Includes) : "";
        if (serviceDomainSource != (draft, name, text))
        {
            serviceDomainSource = (draft, name, text);
            editingServiceDomains = false;
            ServiceDomainInput.Text = text;
        }
        bool hasDomains = text.Length > 0 || HasManualDomains;
        settingRoutingMode = true;
        try
        {
            if (!hasDomains)
            {
                ServiceByAddress.IsChecked = true;
                ServiceByDns.IsChecked = false;
            }
            else if (HasManualDomains && !ServiceByDns.IsVisible) ServiceByDns.IsChecked = true;
            ServiceByDns.IsVisible = hasDomains;
        }
        finally { settingRoutingMode = false; }
        ServiceByDns.IsEnabled = ServiceByAddress.IsEnabled = hasDomains && (draft.PlanCount == 0 || UseServiceDns);
        EnterServiceDomains.IsVisible = !hasDomains && draft.PlanCount == 0;
        EnterServiceDomains.Content = T(editingServiceDomains ? "Cancel" : "EnterServiceDomains");
        ServiceScope.IsVisible = UseServiceAddresses;
        ServiceScope.Text = UseServiceAddresses ? ServiceDestinationScope(name) : "";
        ServiceDomainScope.IsVisible = ServiceDomainInput.IsVisible = UseServiceDns || editingServiceDomains && !hasDomains;
        ServiceDomainInput.IsReadOnly = text.Length > 0;
        ServiceDomainInput.Watermark = "example.org";
        ServiceDomainScope.Text = domains != null ? $"{T("ServiceProfileDomains")} ({domains.Count})" :
            list != null ? $"{T("ServiceListDomains")} ({list.Includes.Count})" : T("ServiceDomains");
    }

    // При сбросе снимаем только существующие правила выбранных типов.
    private bool ShouldChangeServiceDns(bool reset) => UseServiceDns &&
        (!reset || CatalogService.SelectedItem is string name && serviceDns.ContainsKey(name));

    private bool CanChangeDestination(bool reset = false) => !JournalBlocked && (draft is { PlanCount: 0 } ||
        !UseServiceDns && draft?.DnsRoutes == null && PendingServices.Count > 0) &&
        (!ShouldChangeServiceDns(reset) || !string.IsNullOrWhiteSpace(ServiceDomainInput.Text)) &&
        !Observing && !recoveryPending && connected && session != null && applyCancellation == null &&
        connectionCancellation == null && !openingFile && serviceRead == null && refreshSource == null && duplicatePreviews.Count == 0;

    private async Task RouteServiceAsync(ComboBox? picker)
    {
        bool reset = picker == null;
        if (!CanChangeDestination(reset) || draft is not { } selected || session is not { } router ||
            CatalogService.SelectedItem is not string name || currentPage != "services") return;
        var target = picker?.SelectedItem as string;
        if (!reset && target == null || reset && (!RouteAutomatic.IsVisible || !RouteAutomatic.IsEnabled)) return;
        if ((!reset || ShouldChangeServiceDns(reset)) && serviceProfile == null && customProfiles.ContainsKey(name))
        {
            await LoadServiceAsync();
            if (serviceProfile == null || !CanChangeDestination(reset) || selected != draft || router != session ||
                currentPage != "services" || !Equals(CatalogService.SelectedItem, name) || !Equals(picker?.SelectedItem, target)) return;
        }
        var source = serviceProfile;
        var byAddress = UseServiceAddresses;
        var byDns = ShouldChangeServiceDns(reset);
        var domains = ServiceDomainInput.Text ?? "";
        var choices = PendingServices.Where(s => s.Name != name).ToList();
        if (byAddress && target != null)
        {
            var profile = source ?? selected.AssignedProfileFor(name);
            if (profile == null || profile.Name != name) return;
            choices.Add(new(name, new(profile, target)));
        }
        else if (byAddress && boundServices.Contains(name)) choices.Add(new(name, null));

        if (!byDns && choices.Count == 0)
        {
            serviceMessage = null;
            selected.Undo(0);
            UpdatePlanView();
            RefreshTileTemplate();
            RenderServices();
            return;
        }
        using var request = new CancellationTokenSource();
        serviceRead = request;
        var previous = selected.Rebuild;
        serviceMessage = "ServiceLoading";
        RenderServices();
        try
        {
            var paths = choices.Count > 0 ? await router.ReadActiveRoutesAsync(request.Token) : [];
            serviceMessage = null;
            if (request.IsCancellationRequested || draft != selected || session != router || !connected ||
                !Equals(picker?.SelectedItem, target) || !Equals(CatalogService.SelectedItem, name) ||
                applyCancellation != null || previous != selected.Rebuild || serviceProfile != source ||
                byAddress != UseServiceAddresses || byDns != ShouldChangeServiceDns(reset) || byDns && domains != ServiceDomainInput.Text ||
                (picker != null || byDns) && source != null && !IsCurrentProfile(source)) return;
            var result = byDns
                ? selected.StageServiceWithDns(name, target, domains, choices.SingleOrDefault(), paths,
                    manualDomains: !ServiceDomainInput.IsReadOnly)
                : selected.StageServiceSelections(choices, paths);
            conflictingNetwork = result.Conflict;
            if (result.ConflictingServices is { } conflicts)
                conflictingNetwork += "\n" + string.Join("\n", conflicts.Select(c =>
                    $"{ServiceProfile.DisplayLabel(c.Name)} → {ExitLabel(c.Exit)}"));
            var manualOnly = !byDns && target != null && !boundServices.Contains(name) && !PendingServices.Any(s => s.Name == name);
            serviceMessage = result.Issue ?? (byAddress && selected.Report.Skipped != 0 ? "ServiceIncomplete" :
                result.ConflictingServices != null ? "SharedExitConflict" :
                result.Conflict != null ? "ServiceConflict" : manualOnly ? "ExistingServiceRoutes" :
                result.Added == 0 ? "ServicePresent" : null);
            if (result.Added > 0 && !manualOnly) OpenDraft();
            else if (previous != selected.Rebuild) UpdatePlanView();
            RefreshTileTemplate();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { serviceMessage = null; }
        catch (RouterException) { serviceMessage = request.IsCancellationRequested ? null : "ActiveReadError"; }
        finally
        {
            serviceRead = null;
            UpdateGroupActions();
            RenderServices();
        }
    }

    private async Task LoadServiceAsync()
    {
        var name = CatalogService.SelectedItem as string ?? "";
        if (serviceRead != null || !customProfiles.TryGetValue(name, out var path)) return;
        using var request = new CancellationTokenSource();
        serviceRead = request;
        serviceMessage = null;
        RenderServices();
        try
        {
            var profile = ServiceProfile.FromSavedProfile(name, await LocalTextFile.ReadAsync(path, request.Token));
            if (!request.IsCancellationRequested && Equals(CatalogService.SelectedItem, name))
            {
                serviceProfile = profile;
                RefreshCoverage();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (!request.IsCancellationRequested) serviceMessage = "ProfileStorageError";
        }
        finally
        {
            serviceRead = null;
            UpdateGroupActions();
            RenderServices();
        }
    }
    private bool CanEditServices => !Observing && !JournalBlocked && !recoveryPending && draft is { HasExclusivePlan: false } && connected && session != null && applyCancellation == null &&
        connectionCancellation == null && !openingFile && serviceRead == null;

    private void RenderServices()
    {
        if (!ReferenceEquals(ServiceReport, serviceReport)) RefreshServiceNames();
        if (currentPage == "services" && coverageReport != ServiceReport) RefreshCoverage();
        if (updatesInitialized)
        {
            RenderCatalogNotice();
            CheckUpdates.IsEnabled = CanCheck;
            if (trayCheck != null) trayCheck.IsEnabled = updateRequest == null;
            AcceptUpdates.IsEnabled = CanCheck && draft is null or { PlanCount: 0 };
            ReviewProfileUpdate.IsEnabled = CanCheck && CanRefreshService && refreshSource == null;
        }
        ServicesPageButton.Content = PageTitle("services");
        CreateService.Content = T("CreateService");
        ServiceExitTitle.Text = T("OutboundInterface");
        CatalogDetails.Text = CatalogInfo;
        var name = CatalogService.SelectedItem as string;
        RenderCoverage(name);
        CatalogSearch.Watermark = T("CatalogSearchHint");
        CatalogSearch.IsVisible = CoverageFilter.IsVisible || catalog != null || CatalogService.ItemCount > 4 || !string.IsNullOrEmpty(CatalogSearch.Text);
        CatalogSearch.IsEnabled = CatalogService.IsEnabled = !Observing && serviceRead == null;
        RefreshCatalog.IsEnabled = CanCheck;
        RefreshCatalog.Content = T(updateRequest != null || serviceRead != null ? "ServiceLoading" : catalog == null ? "GetCatalog" : "RefreshCatalog");
        LoadService.Content = T("LoadService");
        CatalogHeading.Text = name == null ? T("ServiceNotFound") : ServiceProfile.DisplayLabel(name);
        LoadService.IsVisible = name != null && customProfiles.ContainsKey(name);
        LoadService.IsEnabled = !Observing && serviceRead == null && LoadService.IsVisible;
        ServiceExit.PlaceholderText = T("ChooseExit");
        ShowAllServiceExits.IsEnabled = serviceRead == null;
        ShowAllServiceExits.IsVisible = VisiblePlan != null;
        CustomServiceDetails.Header = T("CustomServiceDetails");
        ServiceExit.IsEnabled = serviceRead == null;
        ServiceNetworks.IsVisible = name != null;
        ServiceActions.IsVisible = connected && draft != null && name != null &&
            (serviceProfile != null || customProfiles.ContainsKey(name) || boundServices.Contains(name));
        RenderServiceRouting(name);
        RenderServiceRefresh();
        RenderServiceDestinations();
        RouteAutomatic.Content = T("ResetServiceRule");
        var resetDns = ShouldChangeServiceDns(reset: true);
        ToolTip.SetTip(RouteAutomatic, T(resetDns ? "ServiceDnsResetHint" : "AutomaticHint"));
        RouteAutomatic.IsVisible = ServiceActions.IsVisible && name != null && (resetDns ||
            UseServiceAddresses && (boundServices.Contains(name) || PendingServices.Any(s => s.Name == name)));
        RenderServicePath(name);
        BuilderTitle.Text = T("BuilderTitle");
        CustomServiceHint.Text = T("CustomServiceHint");
        CustomName.Watermark = T("ProfileName");
        CustomNetworks.Watermark = "192.0.2.0/24";
        SaveCustomService.Content = T("SaveCustomService");
        RenderServiceBuilder();
        CustomStatus.Text = customMessage == null ? "" : T(customMessage);
        ServiceStatus.Text = serviceMessage != null ? string.Format(culture, T(serviceMessage), conflictingNetwork) :
            !connected ? T("ServiceNeedsRouter") : draft?.PlanCount > 0 && (PendingServices.Count == 0 || draft.DnsRoutes != null) ? T("ServicePendingPlan") :
            name != null && !ServiceActions.IsVisible && ServiceProfile.IsCatalogId(name) ? T("CatalogCoverageHint") : "";
        ServiceStatus.IsVisible = !string.IsNullOrEmpty(ServiceStatus.Text);
    }
}
