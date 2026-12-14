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
        if (calculatingCoverage || ServiceReport is not { } snapshot || CatalogService.SelectedItem is not string name ||
            !coverageOwners.Contains(name)) return;
        calculatingCoverage = true;
        RenderCoverage();
        try
        {
            var result = await Task.Run(() => (snapshot, name, Core.ServiceCoverage.Calculate(snapshot),
                Core.ServiceCoverage.Calculate(snapshot, name)));
            if (ReferenceEquals(snapshot, ServiceReport) && Equals(CatalogService.SelectedItem, name)) coveragePreview = result;
        }
        finally
        {
            calculatingCoverage = false;
            RenderCoverage();
        }
    }

    private void RenderCoverage()
    {
        var name = CatalogService.SelectedItem as string;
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
            coverageOwners = serviceReport?.Routes.SelectMany(r => r.Fields.ServiceOwners()).ToHashSet() ?? [];
            snapshotServices = serviceReport?.ReadServices() ?? [];
            boundServices = snapshotServices.Where(s => s.HasBinding).Select(s => s.Name).ToHashSet();
            SnapshotLabels.IsExpanded = false;
        }
        try
        {
            customProfiles.Clear();
            if (Directory.Exists(ProfilesDirectory))
                foreach (var path in Directory.EnumerateFiles(ProfilesDirectory, "profile-*.txt"))
                    customProfiles.TryAdd(Path.GetFileNameWithoutExtension(path)[8..], path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { customMessage = "ProfileStorageError"; }
        RefreshCoverage();
        FilterServiceNames();
    }

    private void FilterServiceNames()
    {
        var current = CatalogService.SelectedItem as string;
        var query = CatalogSearch.Text?.Trim() ?? "";
        var names = AllServiceNames.Where(name =>
            ServiceProfile.DisplayLabel(name).Contains(query, StringComparison.OrdinalIgnoreCase) &&
            (CoverageFilter.SelectedIndex <= 0 || CoverageFilter.SelectedIndex == (int)CoverageOf(name))).ToArray();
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
            Directory.CreateDirectory(ProfilesDirectory);
            var path = Path.Combine(ProfilesDirectory, $"profile-{name}.txt");
            var temp = Path.Combine(ProfilesDirectory, Path.GetRandomFileName());
            try
            {
                File.WriteAllText(temp, content);
                File.Move(temp, path);
            }
            finally { File.Delete(temp); }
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
        const int rowHeight = 70;
        var available = size.Deflate(CatalogPane.BorderThickness).Deflate(CatalogPane.Padding).Height -
            CatalogHeader.DesiredSize.Height - SnapshotLabels.DesiredSize.Height;
        var rows = Math.Floor((wide ? available : available - 260) / rowHeight);
        CatalogService.MaxHeight = Math.Max(wide ? 1 : 2, rows) * rowHeight;
    }

    private void InitializeServices()
    {
        InitializeProfileComparison();
        CompareCoverage.Click += async (_, _) => await CompareCoverageAsync();
        ServicesPage.SizeChanged += (_, _) => ArrangeServices();
        CatalogHeader.SizeChanged += (_, _) => ArrangeServices();
        SnapshotLabels.SizeChanged += (_, _) => ArrangeServices();
        CatalogService.SizeChanged += (_, args) =>
        {
            if (CatalogService.ItemsPanelRoot is UniformGrid tiles)
                tiles.Columns = Math.Max(1, (int)(args.NewSize.Width / 190));
        };
        ServicesPageButton.Click += (_, _) => { RefreshServiceNames(); ShowPage("services"); };
        CreateService.Click += (_, _) => ShowServiceEditor(true);
        BackToServices.Click += (_, _) => ShowServiceEditor(false);
        RefreshTileTemplate();
        CoverageFilter.SelectionChanged += (_, _) => FilterServiceNames();
        CatalogSearch.TextChanged += (_, _) => FilterServiceNames();
        CatalogService.ItemsSource = CatalogNames;
        CatalogService.SelectedIndex = 0;
        CatalogService.SelectionChanged += (_, _) =>
        {
            ServiceDetailsScroll.ScrollToHome();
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
        AdoptService.Click += (_, _) =>
        {
            if (!CanEditServices || serviceProfile == null || ServiceExit.SelectedItem is not string target ||
                !serviceProfile.IsCatalog) return;
            var result = draft!.StageLegacyServiceLabels(serviceProfile, target);
            conflictingNetwork = result.Conflict;
            serviceMessage = result.Conflict != null ? "ServiceConflict" : result.Added == 0 ? "NoLegacyMatches" : null;
            RenderServices();
            if (result.Added > 0) OpenDraft();
        };
        OptimizeServices.Click += async (_, _) =>
        {
            if (ServiceExit.SelectedItem is string target) await PrepareServiceRangesAsync(target, null);
        };
        DisableService.Click += async (_, _) =>
        {
            if (!CanEditServices || CatalogService.SelectedItem is not string name || ServiceExit.SelectedItem is not string target)
                return;
            if (draft!.RequiresSplit(name, target))
            {
                await PrepareServiceRangesAsync(target, name);
                return;
            }
            var result = draft.StageServiceRemoval(name, target);
            conflictingNetwork = result.Conflict;
            serviceMessage = result.Conflict != null ? "ServiceConflict" : null;
            RenderServices();
            if (result.Added > 0) OpenDraft();
        };
        StageService.Click += (_, _) =>
        {
            if (!CanEditServices || draft == null ||
                serviceProfile == null || ServiceExit.SelectedItem is not string target) return;
            var result = draft.StageService(serviceProfile, target);
            conflictingNetwork = result.Conflict;
            serviceMessage = result.Conflict != null ? "ServiceConflict" : result.Added == 0 ? "ServicePresent" : null;
            RenderServices();
            if (result.Added > 0) OpenDraft();
        };
    }

    private async Task PrepareServiceRangesAsync(string target, string? disable, ServiceProfile? update = null)
    {
        if (!CanEditServices || session == null || draft == null) return;
        using var request = new CancellationTokenSource();
        var selected = draft;
        serviceRead = request;
        serviceMessage = null;
        RenderServices();
        try
        {
            var paths = await session.ReadActiveRoutesAsync(request.Token);
            if (request.IsCancellationRequested || draft != selected || !connected ||
                !Equals(ServiceExit.SelectedItem, target) || applyCancellation != null) return;
            if (update != null && (serviceProfile != update || !IsCurrentProfile(update))) return;
            var result = update != null ? selected.StageServiceUpdate(update, target, paths) :
                disable == null ? selected.StageServiceOptimization(target, paths) :
                selected.StageServiceRemoval(disable, target, paths);
            conflictingNetwork = result.Conflict;
            serviceMessage = result.Conflict != null ? "RebuildConflict" : result.Added == 0 ?
                update == null ? "NoServiceSavings" : "ServicePresent" : null;
            if (result.Added > 0) OpenDraft();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException) { if (!request.IsCancellationRequested) serviceMessage = "ActiveReadError"; }
        finally
        {
            serviceRead = null;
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
            RenderServices();
        }
    }
    private bool CanEditServices => !Observing && !recoveryPending && draft is { HasExclusivePlan: false } && connected && session != null && applyCancellation == null &&
        connectionCancellation == null && !openingFile && serviceRead == null;

    private void RenderServices()
    {
        if (!ReferenceEquals(ServiceReport, serviceReport)) RefreshServiceNames();
        RenderCoverage();
        SnapshotLabels.IsVisible = snapshotServices.Any(s => s.CommentCount > 0);
        SnapshotLabels.Header = T("SnapshotServicesHeading");
        SnapshotLabelsHint.Text = T("SnapshotLabelsHint");
        SnapshotServicesText.Text = string.Join(Environment.NewLine, snapshotServices.Select(s =>
            string.Format(culture, T("SnapshotServiceRow"), ServiceProfile.DisplayLabel(s.Name), ExitLabel(s.Exit), s.RouteCount)));
        if (currentPage == "services" && coverageReport != ServiceReport) RefreshCoverage();
        if (updatesInitialized)
        {
            RenderCatalogNotice();
            CheckUpdates.IsEnabled = CanCheck;
            if (trayCheck != null) trayCheck.IsEnabled = updateRequest == null;
            AcceptUpdates.IsEnabled = CanCheck && draft is null or { PlanCount: 0 };
            ReviewProfileUpdate.IsEnabled = CanCheck && CanRefreshService && refreshSource == null;
        }
        ServicesPageButton.Content = T("Services");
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
        CatalogSummary.Text = serviceProfile == null ? T("CustomSourceHint") :
            string.Format(culture, T("ServiceSnapshot"), serviceProfile.Networks.Count, serviceProfile.Fingerprint[..12]) +
            (serviceProfile.Domains.Count > 0 && serviceProfile.IsCatalog ? string.Format(culture, T("DomainCount"), serviceProfile.Domains.Count) : "");
        ServiceExit.PlaceholderText = T("ChooseExit");
        ShowAllServiceExits.IsEnabled = serviceRead == null;
        if (fileCommentPlan != null) ServiceExit.ItemsSource = fileComparisonExits;
        ExitPicker.IsVisible = name != null && (serviceProfile != null || boundServices.Contains(name)) &&
            (connected && draft != null || fileCommentPlan != null);
        ShowAllServiceExits.IsVisible = draft != null;
        RenderProfileComparison();
        ServiceExit.IsEnabled = serviceRead == null;
        OptimizeServices.Content = T("OptimizeServices");
        OptimizeServices.IsEnabled = CanEditServices && ServiceExit.SelectedItem != null;
        StageService.Content = T("StageService");
        DisableService.Content = T("DisableService");
        BuilderTitle.Text = T("BuilderTitle");
        BackToServices.Content = T("CustomService");
        CustomServiceHint.Text = T("CustomServiceHint");
        CustomName.Watermark = T("ProfileName");
        CustomNetworks.Watermark = "192.0.2.0/24";
        SaveCustomService.Content = T("SaveCustomService");
        RenderServiceBuilder();
        CustomStatus.Text = customMessage == null ? "" : T(customMessage);
        bool showCounts = currentPage == "services" && draft != null && ExitPicker.IsVisible && ServiceExit.SelectedItem is string;
        int configured = 0, planned = 0;
        if (showCounts && ServiceExit.SelectedItem is string target)
        {
            configured = draft!.CountServiceRoutes(name!, target, false);
            planned = draft.CountServiceRoutes(name!, target, true);
        }
        ServiceRanges.IsVisible = false;
        if (showCounts && ServiceExit.SelectedItem is string selectedExit)
        {
            var ranges = draft!.Report.Routes.Where(route => route.Fields.Exit == selectedExit &&
                ServiceOwnership.IsSplit(route.Fields.Comment)).SelectMany(ServiceOwnership.Read)
                .Where(part => part.Owner == name).Select(part => part.Network.ToString()).ToArray();
            ServiceRanges.IsVisible = ranges.Length != 0;
            ServiceRanges.Text = T("OwnedRanges") + " · " + string.Join(", ", ranges);
        }
        ServiceCounts.IsVisible = showCounts;
        LegacyServiceActions.IsVisible = showCounts && draft!.HasLegacyLabels(name!, (string)ServiceExit.SelectedItem!);
        LegacyServiceHint.Text = T("LegacyServiceHint");
        AdoptService.Content = T("AdoptService");
        AdoptService.IsEnabled = CanEditServices && serviceProfile != null;
        ServiceCounts.Text = string.Format(culture, T("ServiceCounts"), configured, planned);
        DisableService.IsVisible = planned > 0;
        DisableService.IsEnabled = CanEditServices && planned > 0;
        OptimizeServices.IsVisible = showCounts;
        StageService.IsVisible = draft != null && ExitPicker.IsVisible && serviceProfile != null;
        CatalogSummary.IsVisible = name != null && (serviceProfile != null || customProfiles.ContainsKey(name));
        StageService.IsEnabled = CanEditServices && serviceProfile != null && ServiceExit.SelectedItem != null;
        RenderServiceRefresh(configured);
        ServiceActions.IsVisible = StageService.IsVisible || SyncService.IsVisible || DisableService.IsVisible || OptimizeServices.IsVisible;
        ServiceStatus.Text = serviceMessage == null ? connected || coverageReport == null ? "" : T("ServiceNeedsRouter") :
            string.Format(culture, T(serviceMessage), conflictingNetwork);
        ServiceStatus.IsVisible = !string.IsNullOrEmpty(ServiceStatus.Text);
    }
}
