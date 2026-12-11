using KeeneticManager.Core;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? serviceRead;
    private ServiceProfile? serviceProfile;
    private string? serviceMessage;
    private string? conflictingNetwork;
    private readonly Dictionary<string, string> customProfiles = new(StringComparer.OrdinalIgnoreCase);
    private string? customMessage;
    private string ProfilesDirectory => addressFile + ".profiles";

    private RouteReport? serviceReport;
    private IReadOnlyList<SnapshotService> snapshotServices = [];

    private HashSet<string> coverageOwners = [];
    private bool calculatingCoverage;
    private (RouteReport Report, string Name, IReadOnlyList<CoverageRule> Before, IReadOnlyList<CoverageRule> After)? coverage;

    internal async Task CompareCoverageAsync()
    {
        if (calculatingCoverage || report is not { } snapshot || CatalogService.SelectedItem is not string name ||
            !coverageOwners.Contains(name)) return;
        calculatingCoverage = true;
        RenderCoverage();
        try
        {
            var result = await Task.Run(() => (snapshot, name, ServiceCoverage.Calculate(snapshot),
                ServiceCoverage.Calculate(snapshot, name)));
            if (ReferenceEquals(snapshot, report) && Equals(CatalogService.SelectedItem, name)) coverage = result;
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
        if (coverage is { } result && ReferenceEquals(report, result.Report) && name == result.Name)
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
            coverage = null;
            CoveragePanel.IsVisible = false;
            CoverageBefore.ItemsSource = CoverageAfter.ItemsSource = null;
        }
    }

    private void RefreshServiceNames()
    {
        var current = CatalogService.SelectedItem as string;
        try
        {
            customProfiles.Clear();
            if (Directory.Exists(ProfilesDirectory))
                foreach (var path in Directory.EnumerateFiles(ProfilesDirectory, "profile-*.txt"))
                    customProfiles.TryAdd(Path.GetFileNameWithoutExtension(path)[8..], path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { customMessage = "ProfileStorageError"; }
        var names = snapshotServices.Select(s => s.Name).Concat(ServiceProfile.Catalog).Concat(customProfiles.Keys.Order())
            .Distinct().ToArray();
        if (CatalogService.Items.Cast<string>().SequenceEqual(names)) return;
        CatalogService.ItemsSource = names;
        CatalogService.SelectedItem = current != null && names.Contains(current) ? current : names[0];
    }

    private void CreateCustomProfile()
    {
        var name = CustomName.Text?.Trim() ?? "";
        var content = CustomNetworks.Text ?? "";
        try
        {
            var profile = ServiceProfile.FromNetworks(name, content);
            RefreshServiceNames();
            if (CatalogService.Items.Cast<string>().Contains(name, StringComparer.OrdinalIgnoreCase))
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
            RefreshServiceNames();
            CatalogService.SelectedItem = name;
            serviceProfile = profile;
            customMessage = null;
            CustomName.Text = CustomNetworks.Text = "";
            CustomServiceEditor.IsExpanded = false;
        }
        catch (InvalidDataException) { customMessage = "ProfileInvalid"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { customMessage = "ProfileStorageError"; }
        RenderServices();
    }

    private void InitializeServices()
    {
        InitializeProfileComparison();
        CompareCoverage.Click += async (_, _) => await CompareCoverageAsync();
        ServicesPageButton.Click += (_, _) => { RefreshServiceNames(); ShowPage("services"); };
        CatalogService.ItemsSource = ServiceProfile.Catalog;
        CatalogService.SelectedIndex = 0;
        CatalogService.SelectionChanged += (_, _) =>
        {
            serviceRead?.Cancel();
            serviceProfile = null;
            serviceMessage = null;
            RenderServices();
        };
        ServiceExit.SelectionChanged += (_, _) => { serviceMessage = null; RenderServices(); };
        LoadService.Click += async (_, _) => await LoadServiceAsync();
        SaveCustomService.Click += (_, _) => CreateCustomProfile();
        AdoptService.Click += (_, _) =>
        {
            if (!CanEditServices || serviceProfile == null || ServiceExit.SelectedItem is not string target ||
                !ServiceProfile.Catalog.Contains(serviceProfile.Name)) return;
            var result = draft!.StageLegacyServiceLabels(serviceProfile, target);
            conflictingNetwork = result.Conflict;
            serviceMessage = result.Conflict != null ? "ServiceConflict" : result.Added == 0 ? "NoLegacyMatches" : null;
            RenderServices();
            if (result.Added > 0) OpenDraft();
        };
        DisableService.Click += (_, _) =>
        {
            if (!CanEditServices || CatalogService.SelectedItem is not string name || ServiceExit.SelectedItem is not string target)
                return;
            var result = draft!.StageServiceRemoval(name, target);
            conflictingNetwork = result.Conflict;
            serviceMessage = result.Conflict != null ? "ServiceConflict" : null;
            RenderServices();
            if (result.Added > 0) OpenDraft();
        };
        StageService.Click += (_, _) =>
        {
            if (draft == null || !connected || session == null || applyCancellation != null ||
                connectionCancellation != null || openingFile || serviceRead != null ||
                serviceProfile == null || ServiceExit.SelectedItem is not string target) return;
            var result = draft.StageService(serviceProfile, target);
            conflictingNetwork = result.Conflict;
            serviceMessage = result.Conflict != null ? "ServiceConflict" : result.Added == 0 ? "ServicePresent" : null;
            RenderServices();
            if (result.Added > 0) OpenDraft();
        };
    }

    private async Task LoadServiceAsync()
    {
        if (serviceRead != null || CatalogService.SelectedItem is not string name ||
            !ServiceProfile.Catalog.Contains(name) && !customProfiles.ContainsKey(name)) return;
        using var request = new CancellationTokenSource();
        serviceRead = request;
        serviceMessage = null;
        RenderServices();
        try
        {
            var profile = customProfiles.TryGetValue(name, out var path)
                ? ServiceProfile.FromNetworks(name, await File.ReadAllTextAsync(path, request.Token))
                : await downloadService(name, request.Token);
            if (!request.IsCancellationRequested) serviceProfile = profile;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!request.IsCancellationRequested)
                serviceMessage = customProfiles.ContainsKey(name) ? "ProfileStorageError" : "ServiceReadError";
        }
        finally
        {
            serviceRead = null;
            RenderServices();
        }
    }

    private bool CanEditServices => draft is { Import: null } && connected && session != null && applyCancellation == null &&
        connectionCancellation == null && !openingFile && serviceRead == null;

    private void RenderServices()
    {
        if (!ReferenceEquals(report, serviceReport))
        {
            serviceReport = report;
            ResetProfileComparison();
            coverageOwners = report?.Routes.SelectMany(r => r.Fields.ServiceOwners()).ToHashSet() ?? [];
            snapshotServices = report?.ReadServices() ?? [];
            RefreshServiceNames();
        }
        RenderCoverage();
        SnapshotServicesHeading.Text = T("SnapshotServicesHeading");
        SnapshotServicesHeading.IsVisible = SnapshotServicesText.IsVisible = report != null;
        SnapshotServicesText.Text = snapshotServices.Count == 0 ? T("NoSnapshotServices") :
            string.Join(Environment.NewLine, snapshotServices.Select(s =>
                string.Format(culture, T("SnapshotServiceRow"), s.Name, s.Exit, s.RouteCount)));
        ServicesPageButton.Content = T("Services");
        CatalogHeading.Text = T("CatalogHeading");
        ServiceExitTitle.Text = T("OutboundInterface");
        LoadService.Content = T(serviceRead == null ? "LoadService" : "ServiceLoading");
        var name = CatalogService.SelectedItem as string;
        LoadService.IsEnabled = serviceRead == null && name != null && (ServiceProfile.Catalog.Contains(name) || customProfiles.ContainsKey(name));
        CatalogSummary.Text = serviceProfile == null ? T(name == null || ServiceProfile.Catalog.Contains(name) ? "ServiceSourceHint" : customProfiles.ContainsKey(name) ? "CustomSourceHint" : "SnapshotSourceHint") :
            string.Format(culture, T("ServiceSnapshot"), serviceProfile.Networks.Count, serviceProfile.Fingerprint[..12]);
        ServiceExit.ItemsSource = draft?.Interfaces ?? fileComparisonExits;
        RenderProfileComparison();
        StageService.Content = T("StageService");
        DisableService.Content = T("DisableService");
        CustomServiceEditor.Header = T("CustomService");
        CustomServiceHint.Text = T("CustomServiceHint");
        CustomName.Watermark = T("ProfileName");
        CustomNetworks.Watermark = "192.0.2.0/24";
        SaveCustomService.Content = T("SaveCustomService");
        CustomStatus.Text = customMessage == null ? "" : T(customMessage);
        bool showCounts = currentPage == "services" && draft != null && name != null && ServiceExit.SelectedItem is string;
        int configured = 0, planned = 0;
        if (showCounts && ServiceExit.SelectedItem is string target)
        {
            configured = draft!.CountServiceRoutes(name!, target, false);
            planned = draft.CountServiceRoutes(name!, target, true);
        }
        ServiceCounts.IsVisible = showCounts;
        LegacyServiceActions.IsVisible = showCounts && draft!.HasLegacyLabels(name!, (string)ServiceExit.SelectedItem!);
        LegacyServiceHint.Text = T("LegacyServiceHint");
        AdoptService.Content = T("AdoptService");
        AdoptService.IsEnabled = CanEditServices && serviceProfile != null;
        ServiceCounts.Text = string.Format(culture, T("ServiceCounts"), configured, planned);
        DisableService.IsEnabled = CanEditServices && planned > 0;
        StageService.IsEnabled = CanEditServices && serviceProfile != null && ServiceExit.SelectedItem != null;
        ServiceStatus.Text = serviceMessage == null ? connected ? "" : T("ServiceNeedsRouter") :
            string.Format(culture, T(serviceMessage), conflictingNetwork);
    }
}
