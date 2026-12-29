using System.Globalization;
using System.Resources;
using System.Text;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using KeeneticManager.Core;
using KeeneticManager.Core.Discovery;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow : Window
{
    internal static readonly ResourceManager Strings = new("KeeneticManager.Desktop.Strings", typeof(MainWindow).Assembly);
    private string LanguageFile => addressFile == AddressFile
        ? Path.Combine(Path.GetDirectoryName(AddressFile)!, "language.txt") : addressFile + ".language";
    private static readonly string AddressFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KeeneticManager", "router-address.txt");
    private readonly string addressFile;
    private readonly ThemePreference themePreference;
    private readonly Func<Uri, RouterClient> createClient;
    private readonly Func<CancellationToken, Task<RockBlackCatalog>> downloadCatalog;
    private readonly IReconnectStore? reconnectStore;
    private bool reconnectStorageError;
    private (Uri Address, string Username)? savedLoginIdentity;
    private CultureInfo culture = CultureInfo.CurrentUICulture;
    private RouteReport? report;
    private string fileName = "";
    private string? notice;
    private int repeatCount;
    private CancellationTokenSource? connectionCancellation;
    private int? downloadPercent;
    private CancellationTokenSource? discoveryCancellation;
    private bool connected;
    private string? connectionMessage;
    private string? snapshotMessage;
    private string? configurationText;
    private DateTimeOffset? snapshotTime;
    private string currentPage = "router";

    public MainWindow() : this(AddressFile, reconnectStore: new ReconnectStore(AddressFile + ".resume"),
        loadCatalogOnStartup: true, getLatestRelease: AppRelease.GetLatestAsync, checkFirmwareOnConnect: true)
    {
    }

    internal MainWindow(string addressFile, Func<Uri, RouterClient>? createClient = null, IReconnectStore? reconnectStore = null,
        Func<CancellationToken, Task<RockBlackCatalog>>? downloadCatalog = null,
        Func<string, CancellationToken, Task<System.Net.IPAddress[]>>? resolveDomain = null,
        Func<System.Net.IPNetwork, CancellationToken, Task<RipeNetworkInfo>>? lookupNetwork = null,
        bool loadCatalogOnStartup = false, Func<CancellationToken, Task<Version>>? getLatestRelease = null,
        bool checkFirmwareOnConnect = false)
    {
        this.addressFile = addressFile;
        this.checkFirmwareOnConnect = checkFirmwareOnConnect;
        this.lookupNetwork = lookupNetwork ?? RipeNetworkInfo.LookupAsync;
        this.resolveDomain = resolveDomain ?? ((domain, token) => System.Net.Dns.GetHostAddressesAsync(
            domain + ".", System.Net.Sockets.AddressFamily.InterNetwork, token));
        this.downloadCatalog = downloadCatalog ?? RockBlackCatalog.DownloadAsync;
        this.reconnectStore = reconnectStore;
        this.createClient = createClient ?? (address => new RouterClient(address));
        InitializeComponent();
        InitializeNavigation();
        Title = $"Keenetic Manager {AppRelease.DisplayVersion}";
        this.getLatestRelease = getLatestRelease;
        CheckAppRelease.Click += async (_, _) => await CheckAppReleaseAsync();
        int selectedLanguage = 0;
        try
        {
            var language = File.Exists(LanguageFile) ? LocalTextFile.Read(LanguageFile).Trim() : null;
            if (language is "en" or "ru")
            {
                culture = CultureInfo.GetCultureInfo(language);
                selectedLanguage = language == "ru" ? 2 : 1;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Language.ItemsSource = new[] { T("SystemLanguage"), "English", "Русский" };
        Language.SelectedIndex = selectedLanguage;
        Language.SelectionChanged += LanguageSelectionChanged;
        themePreference = new ThemePreference(addressFile == AddressFile
            ? Path.Combine(Path.GetDirectoryName(addressFile)!, "theme.txt") : addressFile + ".theme");
        themePreference.Attach(this, ThemePicker, T, failed => ThemeWarning.IsVisible = failed);
        OpenFile.Click += async (_, _) => await LoadFileAsync();
        RouterPageButton.Click += (_, _) => ShowPage("router");
        RoutesPageButton.Click += (_, _) => ShowPage("routes");
        ConfigurationPageButton.Click += (_, _) => ShowPage("configuration");
        InitializeRouteActions();
        InitializeActiveRoutes();
        InitializeDnsRoutes();
        InitializeRouteAnalysis();
        InitializeOptimization();
        CheckNested.Click += async (_, _) => await ToggleRangesAsync(adjacent: false);
        CheckAdjacent.Click += async (_, _) => await ToggleRangesAsync(adjacent: true);
        OnlyCandidates.IsCheckedChanged += (_, _) => RenderAnalysis();
        ReviewLabels.IsCheckedChanged += (_, _) => RenderAnalysis();
        SelectCleanup.Click += (_, _) => MarkCleanup(true);
        ClearCleanup.Click += (_, _) => MarkCleanup(false);
        PreviewCleanup.Click += (_, _) => PreviewSelectedCleanup();
        SuggestComments.Click += async (_, _) => await ToggleCommentsAsync();
        InitializeServices();
        InitializeZones();
        InitializeResolver();
        MatchChoice.SelectionChanged += (_, _) =>
        {
            if (MatchChoice.SelectedItem is string label) CommentInput.Text = label;
        };
        InitializeVpn();
        ExportConfiguration.Click += async (_, _) => await ExportConfigurationAsync();
        EditConfiguration.Click += async (_, _) => await EditConfigurationAsync();
        var syntax = ConfigColorizer.Install(ConfigurationText, ActualThemeVariant == ThemeVariant.Dark);
        ActualThemeVariantChanged += (_, _) => syntax.Theme(ConfigurationText, ActualThemeVariant == ThemeVariant.Dark);
        ConnectButton.Click += async (_, _) => await ConnectAsync();
        ConnectWithNdw2.Click += async (_, _) =>
        {
            if (AlternativeLogin.IsVisible && CanSelectNdw2) await ConnectAsync(useNdw2: true);
        };
        RefreshRouter.Click += async (_, _) => await RefreshRouterAsync();
        SnapshotRefresh.Click += async (_, _) => await RefreshRouterAsync();
        SnapshotToggle.Click += (_, _) =>
        {
            SnapshotDetails.IsVisible = !SnapshotDetails.IsVisible;
            SnapshotToggle.Content = T(SnapshotDetails.IsVisible ? "SnapshotHide" : "SnapshotShow");
        };
        SwitchRouter.Click += (_, _) => ShowConnectionForm(true);
        PasswordVisibilityButton.Click += (_, _) => SetPasswordVisibility(!Password.RevealPassword);
        CancelButton.Click += (_, _) => connectionCancellation?.Cancel();
        FindButton.Click += async (_, _) => await FindRoutersAsync();
        CancelSearchButton.Click += (_, _) => discoveryCancellation?.Cancel();
        Candidates.SelectionChanged += (_, _) =>
        {
            if (Candidates.SelectedItem is RouterCandidate candidate)
            {
                Address.Text = candidate.Address.OriginalString.TrimEnd('/');
                if (connectionMessage == "SearchComplete")
                {
                    connectionMessage = null;
                    RenderConnection();
                }
            }
        };
        Address.TextChanged += (_, _) => { UpdateTransportHint(); UpdatePasswordHint(); UpdatePendingNotice(); };
        UserName.TextChanged += (_, _) => UpdatePasswordHint();
        DisconnectButton.Click += async (_, _) => await DisconnectAsync();
        OpenRouteCache.Click += async (_, _) => await OpenRouteCacheAsync();
        Opened += OnFirstOpen;
        async void OnFirstOpen(object? sender, EventArgs args)
        {
            Opened -= OnFirstOpen;
            StartReleaseChecks();
            await RestoreConnectionOnOpenAsync();
            if (exiting || !CanCheck) return;
            if (preferences.Due <= DateTimeOffset.UtcNow)
                await CheckDueAsync();
            else if (loadCatalogOnStartup && (catalog == null || !preferences.Background && preferences.Hours != 0))
                await CheckUpdatesAsync(catalogOnly: true, automatic: true);
        }
        Closed += (_, _) =>
        {
            exiting = true;
            releaseTimer.Stop();
            releaseRequest?.Cancel();
            CancelFirmwareCheck();
            registryRequest?.Cancel();
            matchingRequest?.Cancel();
            CancelActiveRead();
            ResetHostCheck();
            CancelDnsListRead();
            labelRead?.Cancel();
            groupingRead?.Cancel();
            CancelGroupDestination();
            coverageRead?.Cancel();
            serviceRead?.Cancel();
            previewRequest?.Cancel();
            ClearDnsResults();
            rangeRead?.Cancel();
            optimizationRead?.Cancel();
            registryRead?.Cancel();
            commentRead?.Cancel();
            resolverRead?.Cancel();
            dnsInspection?.Cancel();
            zoneRead?.Cancel();
            vpnProbe?.Cancel();
            vpnStateRead?.Cancel();
            discoveryCancellation?.Cancel();
            if (applyCancellation != null)
                applyCancellation.Cancel();
            else if (connectionCancellation != null)
                connectionCancellation.Cancel();
            else
                session?.Dispose();
        };
        Search.TextChanged += (_, _) => RefreshRows();
        Duplicates.IsCheckedChanged += (_, _) => RefreshRows();
        InitializeRemoteRouters();
        Address.Text = "http://192.168.1.1";
        try
        {
            if (File.Exists(addressFile) && TryAddress(LocalTextFile.Read(addressFile).Trim(), out var savedAddress))
                Address.Text = savedAddress!.OriginalString.TrimEnd('/');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        manualAddress = Address.Text!;
        InitializeRouterProfiles();
        InitializeMaintenance();
        InitializeUpdates();
        Translate();
        ShowPage("router");
    }

    // Проверка распакованной сборки использует отдельное окно без профилей и сохранённых учётных данных.
    internal bool CheckStartup()
    {
        if (addressFile == AddressFile || session != null || Icon == null) return false;
        foreach (var language in new[] { "ru", "en" })
        {
            culture = CultureInfo.GetCultureInfo(language);
            Translate();
            if (T("Router") != (language == "ru" ? "Роутер" : "Router")) return false;
            foreach (var page in new[] { "router", "services", "vpn", "zones", "resolver", "routes", "configuration", "plan", "updates" })
            {
                ShowPage(page);
                UpdateLayout();
                if (string.IsNullOrWhiteSpace(Heading.Text)) return false;
            }
        }
        return !connected && draft == null && updateRequest == null;
    }

    private string T(string key) => Strings.GetString(key, culture) ?? throw new MissingManifestResourceException(key);

    private async Task RestoreConnectionOnOpenAsync()
    {
        if (profileReadError) return;
        RouterProfile? target;
        if (restoreLast)
        {
            if (lastRouter == "remote")
            {
                // Manual HTTPS sign-in only has address history. Never use a local password.
                RemoteMode.IsChecked = true;
                return;
            }
            target = LastRouterProfile;
            if (target == null && lastRouter != "local") return;
        }
        else target = profiles.FirstOrDefault(item => item.Primary);

        if (target != null)
        {
            SelectRouter(target);
            if (target.Remember && StoreFor(target).Exists) await ConnectAsync(restore: true);
        }
        else if (reconnectStore?.Exists == true)
            await ConnectAsync(restore: true);
    }

    private async Task ForgetConnectionAsync()
    {
        savedLoginIdentity = null;
        UpdatePasswordHint();
        if (reconnectStore?.Exists != true) return;
        try { await reconnectStore.ForgetAsync(); }
        catch (Exception ex) when (ReconnectStore.IsStorageError(ex)) { reconnectStorageError = true; }
    }

    private void LanguageSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        var index = Language.SelectedIndex;
        culture = index switch
        {
            1 => CultureInfo.GetCultureInfo("en"),
            2 => CultureInfo.GetCultureInfo("ru"),
            _ => CultureInfo.CurrentUICulture
        };
        Language.SelectionChanged -= LanguageSelectionChanged;
        try
        {
            PrivateFile.WriteText(LanguageFile, index == 0 ? "system" : culture.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notice = "SettingsError";
        }
        Language.ItemsSource = new[] { T("SystemLanguage"), "English", "Русский" };
        Language.SelectedIndex = index;
        Language.SelectionChanged += LanguageSelectionChanged;
        themePreference.Localize(ThemePicker, T);
        RefreshTileTemplate();
        Translate();
    }

    private void Translate()
    {
        if (!CanOpenPage(currentPage)) ShowPage("router");
        ThemeWarning.Text = T("ThemeError");
        Heading.Text = PageTitle(currentPage);
        RouterPageButton.Content = T("Router");
        RoutesPageButton.Content = T("Heading");
        ConfigurationPageButton.Content = T("Configuration");
        RenderConfiguration();
        UpdateTransportHint();
        RenderRouterProfiles();
        RemoteMode.Content = T("RemoteMode");
        RecentRouters.PlaceholderText = T("RecentRouters");
        ForgetRouter.Content = T("ForgetRouter");
        Address.Watermark = IsRemote ? "https://router.example.org:8443" : "http://192.168.1.1";
        RouterDescription.IsVisible = !editingProfile && SelectedRouter == null && (IsRemote || reconnectStore != null);
        RouterDescription.Text = T(IsRemote ? "RemoteDescription" : "RouterDescription");
        UpdateRemoteSelection();
        AddressLabel.Text = T("Address");
        UserLabel.Text = T("Username");
        PasswordLabel.Text = T("Password");
        UpdatePasswordHint();
        SetPasswordVisibility(Password.RevealPassword);
        ConnectButton.Content = T("Connect");
        CancelButton.Content = T("Cancel");
        FindButton.Content = T("FindRouters");
        FindButton.IsVisible = !IsRemote && discoveryCancellation == null;
        CancelSearchButton.Content = T("Cancel");
        CandidatesLabel.Text = T("Candidates");
        DisconnectButton.Content = T("Disconnect");
        RenderConnection();
        SnapshotLabel.Text = snapshotMessage == null ? "" : T(snapshotMessage) + " · " + fileName +
            (snapshotTime.HasValue ? " · " + snapshotTime.Value.ToString("g", culture) : "");
        UpdateReadProgress();
        OpenFile.Content = T("OpenFile");
        Search.Watermark = T("Search");
        Duplicates.Content = T("Duplicates");
        AnalysisTab.Header = T("CheckRoutes");
        AnalysisLine.Text = T("Line");
        AnalysisNetwork.Text = T("Network");
        AnalysisRouteTable.Text = T("RouteTable");
        AnalysisExit.Text = T("Exit");
        AnalysisMetric.Text = T("Metric");
        AnalysisReason.Text = T("Reason");
        RenderAnalysis();
        LineTitle.Text = T("Line");
        NetworkTitle.Text = T("Network");
        ParametersTitle.Text = T("Parameters");
        RepeatTitle.Text = T("First");
        TranslateRouteActions();
        RenderServices();
        RenderVpn();
        RenderZones();
        RenderResolver();
        RenderAppRelease();
        RenderUpdates();
        TranslateActiveRouteOrder();
        RenderActiveRoutes();
        RenderHostCheck();
        RenderDnsRoutes();
        RenderRouteAnalysis();
        RefreshRows();
    }

    private async Task LoadFileAsync()
    {
        if (Observing || openingFile || applyCancellation != null || connectionCancellation != null || (session != null || fileCommentPlan != null) && VisiblePlan?.PlanCount > 0)
            return;
        openingFile = true;
        UpdatePlanView();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = T("OpenFile") });
            if (files.Count == 0)
                return;
            using var file = files[0];
            notice = "Loading";
            UpdateReadProgress();
            Status.Text = T(notice);
            await using var stream = await file.OpenReadAsync();
            await ReadConfigurationAsync(file.Name, stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            notice = "Error";
        }
        finally
        {
            openingFile = false;
            UpdatePlanView();
            UpdateReadProgress();
            RefreshRows();
        }
    }

    internal async Task ReadConfigurationAsync(string name, Stream stream)
    {
        var (text, filePlan) = await Task.Run(() =>
        {
            using var reader = new StreamReader(stream, LocalTextFile.Utf8, true, 65536, true);
            var text = reader.ReadToEnd();
            return (text, new RouteDraft(null, text));
        });
        ResetRouteSession();
        fileCommentPlan = filePlan;
        var loaded = filePlan.Report;
        connected = false;
        await EndRouterLoginAsync();
        activeRouter = null;
        SwitchServiceWorkspace(null);
        connectionMessage = null;
        configurationText = text;
        snapshotTime = DateTimeOffset.Now;
        report = loaded;
        repeatCount = loaded.Routes.Count(r => r.FirstOccurrence.HasValue);
        fileName = name;
        notice = null;
        Search.Text = "";
        Duplicates.IsChecked = false;
        snapshotMessage = "FromFile";
        RefreshExitPickers();
        RouteTabs.SelectedIndex = 0;
        if (currentPage != "configuration") ShowPage("routes");
        Translate();
    }

    private void ShowPage(string page)
    {
        if (Observing && page != "services") return;
        if (page != currentPage) navigationRevision++;
        if (page != "plan") planOrigin = null;
        if (page != "services")
        {
            serviceRead?.Cancel();
            previewRequest?.Cancel();
            ClearDnsResults();
        }
        if (page != "routes")
        {
            CancelGroupDestination();
            if (planOrigin != "routes" || !RouteDiagnostics.IsVisible)
            {
                ResetRanges();
                ResetOptimization();
            }
            CloseCommentEditor();
            commentRead?.Cancel();
        }
        if (page != "resolver")
        {
            resolverRead?.Cancel();
            dnsInspection?.Cancel();
        }
        if (currentPage != page && currentPage is "services" or "zones") CancelActiveRead();
        if (page != "zones") zoneRead?.Cancel();
        if (currentPage == "vpn" && page != "vpn")
        {
            vpnStateRead?.Cancel();
            CloseVpnWizard();
        }
        if (currentPage == "routes" && page != "routes")
        {
            ResetHostCheck();
            ExitRouteSelection();
        }
        if (page != "routes" && RouteTabs.SelectedItem == ActiveTab)
            RouteTabs.SelectedIndex = 0;
        if (page != "router")
            SetPasswordVisibility(false);
        if (page == "router" && currentPage != "router")
        {
            RouterPage.ScrollToHome();
            RenderConnection();
        }
        currentPage = page;
        RenderMaintenance();
        UpdateJournalNotice();
        if (page != "router") deletingProfile = null;
        AddRouter.IsVisible = page == "router" && !editingProfile;
        if (page == "router") RenderRouterProfiles();
        UpdateReadProgress();
        RouterPage.IsVisible = page == "router";
        UpdatesPage.IsVisible = page == "updates";
        if (page == "updates") RenderUpdates();
        ResolverPage.IsVisible = page == "resolver";
        if (page == "resolver") _ = RefreshDnsAsync();
        ZonesPage.IsVisible = page == "zones";
        if (page == "zones")
        {
            if (connected && zoneRead == null) _ = LoadActiveRoutesAsync(page);
            RenderZones();
        }
        VpnPage.IsVisible = page == "vpn";
        if (page == "vpn")
        {
            vpnStates.Clear();
            RenderVpn();
            _ = RefreshVpnStatesAsync();
            if (journalReview?.Tunnel != null) VpnPage.ScrollToHome();
        }
        ServicesPage.IsVisible = page == "services";
        if (page == "services")
        {
            if (connected) _ = LoadActiveRoutesAsync(page);
            RenderServices();
        }
        RoutesPage.IsVisible = page == "routes";
        RenderDnsRoutes();
        if (page == "routes") UpdateGroupActions();
        if (page == "routes" && routeAnalysis != null) RenderRouteAnalysis();
        if (page == "routes" && RouteTabs.SelectedIndex == 2) RenderAnalysis();
        if (page == "routes" && RouteTabs.SelectedItem == HostCheckTab) RenderHostCheck();
        ConfigurationPage.IsVisible = page == "configuration";
        RenderConfiguration();
        PlanPage.IsVisible = page == "plan";
        JournalOpen.IsVisible = JournalConfirm.IsVisible && !PlanPage.IsVisible;
        Heading.Text = PageTitle(page);
        RenderBackButton();
    }

    private void SetPasswordVisibility(bool visible)
    {
        Password.RevealPassword = visible;
        PasswordVisibilityButton.Content = T(visible ? "HideSecret" : "ShowSecret");
        var action = T(visible ? "HidePassword" : "ShowPassword");
        Avalonia.Automation.AutomationProperties.SetName(PasswordVisibilityButton, action);
        ToolTip.SetTip(PasswordVisibilityButton, action);
    }

    private void UpdateReadProgress()
    {
        void ShowProgress(string label, int verified, int total)
        {
            Footer.IsVisible = ReadProgress.IsVisible = true;
            Footer.Text = string.Format(culture, T(label), verified, total);
            ReadProgress.IsIndeterminate = false;
            ReadProgress.Value = 100d * verified / total;
        }
        if (journalVerified != null && journalReview?.Confirmation != null)
        {
            Footer.IsVisible = false;
            ReadProgress.IsVisible = ReadProgress.IsIndeterminate = true;
            return;
        }
        if (journalVerified is int completed && JournalPreview is { Length: > 0 } commands)
        {
            ShowProgress(ResumingRoutes ? "JournalResumeProgress" : "JournalProgress", completed, commands.Length);
            return;
        }
        if (applyCancellation != null && planMessage == "Applying" && removalStage != null)
        {
            ReadProgress.IsVisible = ReadProgress.IsIndeterminate = Footer.IsVisible = true;
            Footer.Text = string.Format(culture, T("VpnRemoveElapsed"), removalElapsed.Elapsed);
            return;
        }
        if (applyCancellation != null && planMessage == "Applying" && transferProgress is { Total: > 0 } transfer)
        {
            if (transfer.AwaitingRemoval > 0)
            {
                ShowProgress("VpnTransferAdded", transfer.Verified + transfer.AwaitingRemoval, transfer.Total);
                ReadProgress.Value = 100d * (transfer.Verified + transfer.AwaitingRemoval / 2d) / transfer.Total;
                return;
            }
            ShowProgress(transfer.Failure == null ? "VpnTransferProgress" : "JournalProgress", transfer.Verified, transfer.Total);
            return;
        }
        var stage = connectionCancellation != null ? connectionMessage : notice == "Loading" ? "Loading" : null;
        Footer.IsVisible = currentPage is not ("router" or "updates") && !(currentPage == "plan" && JournalBlocked) ||
            stage != null || reconnectStorageError;
        ReadProgress.IsVisible = stage != null;
        ReadProgress.IsIndeterminate = stage != null && !downloadPercent.HasValue;
        ReadProgress.Value = downloadPercent ?? 0;
        Footer.Text = downloadPercent is int percent
            ? string.Format(culture, T("DownloadedPercent"), percent)
            : T(stage ?? (reconnectStorageError ? "ReconnectStorageError" : "ReadOnly"));
    }

    private static bool TryAddress(string? text, out Uri? address)
    {
        return Uri.TryCreate(text, UriKind.Absolute, out address)
            && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
            && string.IsNullOrEmpty(address.UserInfo)
            && address.AbsolutePath == "/"
            && string.IsNullOrEmpty(address.Query)
            && string.IsNullOrEmpty(address.Fragment);
    }

    private static bool SameRouter(Uri first, Uri second) => first.Scheme == second.Scheme && first.Port == second.Port &&
        string.Equals(first.DnsSafeHost, second.DnsSafeHost, StringComparison.OrdinalIgnoreCase);

    private void UpdatePasswordHint()
    {
        RenderCacheButton();
        if (offlineCachePath != null) RenderNavigation();
        var saved = SelectedRouter is { } profile
            ? profile.Remember && StoreFor(profile).Exists && MatchesInput(profile)
            : !IsRemote && savedLoginIdentity is { } identity && identity.Username == UserName.Text &&
              TryAddress(Address.Text?.Trim(), out var current) && SameRouter(current!, identity.Address);
        Password.Watermark = saved ? T("UseSavedPassword") : null;
    }

    private async Task ConnectAsync(bool restore = false, bool useNdw2 = false)
    {
        if (Observing || connectionCancellation != null || applyCancellation != null || openingFile || (session != null || fileCommentPlan != null) && VisiblePlan?.PlanCount > 0)
            return;
        var pending = PlanAwaitingLogin;
        if (useNdw2 && !CanSelectNdw2) return;
        var selectedLogin = useNdw2 ? alternativeLogin : null;
        ndw4Failure = null;
        connectionResponse = null;
        Uri? address = null;
        var username = UserName.Text;
        var password = Password.Text;
        var profile = SelectedRouter;
        if (profileBusy || editingProfile) return;
        if (HasUnsavedProfile())
        {
            beforeEdit = profile;
            editingProfile = true;
            returnToSession = false;
            SetPasswordVisibility(false);
            connectionMessage = "SaveProfileFirst";
            Translate();
            return;
        }
        bool remote = IsRemote;
        var store = profile != null ? (profile.Remember ? StoreFor(profile) : null) : remote ? null : reconnectStore;
        if ((!restore || profile != null) && !TryInputAddress(out address))
        {
            connectionMessage = remote ? "RemoteInvalid" : "InvalidAddress";
            Translate();
            return;
        }
        if (pending != null && (pending.Address != address || sessionUsername != username ||
            activeRouter?.Id != profile?.Id || remoteSession != remote))
        {
            connectionMessage = "PlanLoginMismatch";
            Translate();
            return;
        }
        bool useSaved = !useNdw2 && (restore || string.IsNullOrEmpty(password) && store?.Exists == true);
        if (!restore && (string.IsNullOrWhiteSpace(username) || !useSaved && string.IsNullOrEmpty(password)))
        {
            connectionMessage = "CredentialsRequired";
            Translate();
            return;
        }
        using var cancellation = new CancellationTokenSource();
        alternativeLogin = null;
        connectionCancellation = cancellation;
        SetPasswordVisibility(false);
        PasswordInput.IsEnabled = false;
        ConnectButton.IsEnabled = false;
        Address.IsEnabled = false;
        UserName.IsEnabled = false;
        OpenFile.IsEnabled = false;
        FindButton.IsEnabled = false;
        reconnectStorageError = false;
        connectionMessage = restore ? "Reconnecting" : "Connecting";
        Translate();
        bool attempted = false;
        try
        {
            if (useSaved)
            {
                var login = await store!.LoadAsync(cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (!TryAddress(login.Address, out var savedAddress) || string.IsNullOrWhiteSpace(login.Username) || string.IsNullOrEmpty(login.Password))
                    throw new InvalidDataException("Invalid reconnect profile.");
                if (profile == null) savedLoginIdentity = (savedAddress!, login.Username);
                if (restore && profile == null)
                {
                    address = savedAddress;
                    Address.Text = address!.OriginalString.TrimEnd('/');
                    UserName.Text = username = login.Username;
                    if (!store.AutoRestore)
                    {
                        connectionMessage = "SavedLoginReady";
                        return;
                    }
                }
                else if (!SameRouter(address!, savedAddress!) || username != login.Username)
                {
                    connectionMessage = "CredentialsRequired";
                    return;
                }
                if (restore && profile != null && !store.AutoRestore)
                {
                    connectionMessage = "SavedLoginReady";
                    return;
                }
                password = login.Password;
            }
            attempted = true;
            if (pending == null) ResetRouteSession();
            remoteSession = remote;
            connected = false;
            deletingProfile = null;
            RenderRouterProfiles();
            var client = createClient(address!);
            client.RemoteManagement = remote;
            client.SelectedNdw2 = selectedLogin;
            session = client;
            client.SessionExpired += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (applyCancellation == null && connectionCancellation == null) EndExpiredSession(client);
            });
            var configuration = await client.ReadStartupConfigurationAsync(username!, password!, cancellation.Token, ReadProgressFor(cancellation));
            await RestoreObservationAsync(client, configuration, cancellation.Token);
            ObservationHost.ItemsSource = null;
            ObservationIp.Text = "";
            observationMessage = null;
            connectionMessage = "ReadingRoutes";
            downloadPercent = null;
            UpdateReadProgress();
            if (pending != null && (draft != pending || !await Task.Run(() =>
                    new RouterClient.ConfigurationState(pending.SavedBaseline).Matches(configuration), cancellation.Token)))
            {
                connectionMessage = "PlanStale";
                return;
            }
            cancellation.Token.ThrowIfCancellationRequested();
            var (review, snapshot) = await Task.Run(() => ReadSessionSnapshotAsync(client, address!, configuration, cancellation.Token));
            if (pending != null && (draft != pending || !await Task.Run(() => pending.MatchesSnapshot(snapshot.Baseline), cancellation.Token)))
            {
                connectionMessage = "PlanStale";
                return;
            }
            var newDraft = pending ?? snapshot;
            cancellation.Token.ThrowIfCancellationRequested();
            if (store != null)
            {
                try
                {
                    if (useSaved)
                        store.SetAutoRestore(true);
                    else
                        await store.SaveAsync(new RouterLogin(address!.OriginalString, username!, password!), cancellation.Token);
                    if (profile == null) savedLoginIdentity = (address!, username!);
                }
                catch (Exception ex) when (ReconnectStore.IsStorageError(ex)) { reconnectStorageError = true; }
            }
            cancellation.Token.ThrowIfCancellationRequested();
            journalReview = review;
            activeRouter = profile;
            sessionUsername = username;
            SwitchServiceWorkspace(profile);
            connected = true;
            editingConnection = false;
            sessionCachePath = RouteCache.FileFor(addressFile, profile?.Id, address!, username!);
            SetRouterSnapshot(newDraft);
            planMessage = null;
            connectionMessage = null;
            try
            {
                if (profile == null && remote)
                {
                    var endpoint = address!.GetLeftPart(UriPartial.Authority);
                    SaveRemoteAddresses(remoteAddresses.Prepend(endpoint).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToArray());
                    Address.Text = endpoint;
                }
                else if (profile == null)
                {
                    manualAddress = address!.OriginalString.TrimEnd('/');
                    PrivateFile.WriteText(addressFile, manualAddress);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                connectionMessage = remote ? "HistoryError" : "AddressSaveError";
            }
            RememberLastRouter(reconnectStorageError || connectionMessage != null ? "none" :
                profile?.Id.ToString("N") ?? (remote ? "remote" : "local"));
            ShowPage(pending == null && review?.Resume == null ? "routes" : "plan");
        }
        catch (OperationCanceledException)
        {
            connectionMessage = "Cancelled";
        }
        catch (Exception ex) when (useSaved && ReconnectStore.IsStorageError(ex))
        {
            connectionMessage = "ReconnectLoginUnavailable";
        }
        catch (RouterException exception)
        {
            connected = false;
            // HTTP 401 при чтении может означать потерю сеанса уже после успешного входа.
            if (useSaved && exception is { Kind: RouterError.AuthenticationFailed, LoginStep: LoginStep.Submit })
            {
                if (profile == null) await ForgetConnectionAsync();
                else
                {
                    try { await store!.ForgetAsync(); }
                    catch (Exception ex) when (ReconnectStore.IsStorageError(ex)) { reconnectStorageError = true; }
                }
            }
            ndw4Failure = exception.Ndw4Failure;
            if (remote && exception.Ndw4Failure != null) alternativeLogin = session?.OfferedNdw2;
            connectionMessage = exception.Kind switch
            {
                RouterError.AuthenticationFailed when exception.LoginStep == LoginStep.Submit => "AuthError",
                RouterError.AuthenticationFailed when exception.LoginStep == LoginStep.Ndw2Selected => "AuthNdw2Selected",
                RouterError.InvalidResponse or RouterError.AuthenticationFailed when exception.Ndw4Failure?.Phase == 1 => "AuthNdw4Begin",
                RouterError.AuthenticationFailed when exception.LoginStep == LoginStep.Ndw4Signature => "AuthNdw4Signature",
                RouterError.AuthenticationFailed when exception.Ndw4Failure?.Phase == 3 => "AuthNdw4Confirm",
                RouterError.AuthenticationFailed when exception.LoginStep == LoginStep.Ndw4 => "AuthNdw4Rejected",
                RouterError.InvalidResponse when exception.LoginStep == LoginStep.Ndw4 => "AuthNdw4Invalid",
                RouterError.AuthenticationFailed when exception.LoginStep == LoginStep.Startup => "AuthStartup",
                RouterError.AuthenticationFailed => "SessionExpired",
                RouterError.CertificateError => remote ? "RemoteCertificate" : "CertificateError",
                RouterError.Timeout => "TimeoutError",
                RouterError.NameResolutionFailed => "RouterDnsError",
                RouterError.Unreachable => "NetworkError",
                _ => ResponseFailure(exception)
            };
        }
        finally
        {
            Password.Text = "";
            if (attempted && pending != null && !connected)
            {
                session?.Dispose();
                session = null;
            }
            if (attempted && draft == null)
            {
                connected = false;
                ResetRouteSession();
                activeRouter = null;
                SwitchServiceWorkspace(profile);
                try { store?.SetAutoRestore(false); }
                catch (Exception ex) when (ReconnectStore.IsStorageError(ex)) { reconnectStorageError = true; }
            }
            connectionCancellation = null;
            downloadPercent = null;
            PasswordInput.IsEnabled = true;
            ConnectButton.IsEnabled = true;
            Address.IsEnabled = true;
            UserName.IsEnabled = true;
            OpenFile.IsEnabled = true;
            FindButton.IsEnabled = true;
            Translate();
        }
        if (attempted && connected) CheckFirmwareAfterConnection();
    }

    private async Task DisconnectAsync()
    {
        if (Observing || !DisconnectButton.IsEnabled) return;
        ObservationHost.ItemsSource = null;
        ObservationIp.Text = "";
        observationMessage = null;
        ResetRouteSession();
        connected = false;
        SetPasswordVisibility(false);
        Password.Text = "";
        connectionMessage = null;
        Translate();
        await EndRouterLoginAsync();
        activeRouter = null;
        SwitchServiceWorkspace(SelectedRouter);
        UpdateReadProgress();
    }

    private void RenderConfiguration()
    {
        var available = configurationText != null;
        ExportConfiguration.Content = T("ExportConfiguration");
        ExportConfiguration.IsVisible = available;
        EditConfiguration.Content = T("EdOpen");
        EditConfiguration.IsVisible = available;
        ConfigurationHint.Text = T(available ? "ConfigurationHint" : "NoConfiguration");
        ConfigurationText.IsVisible = available;
        var source = currentPage == "configuration" ? configurationText : null;
        if (ReferenceEquals(source, displayedConfiguration)) return;
        displayedConfiguration = source;
        ConfigurationText.Text = source == null ? "" : ConfigurationLanguage.Mask(source);
    }

    private string? displayedConfiguration;

    private async Task EditConfigurationAsync()
    {
        if (configurationText is not { } original) return;
        var snapshot = draft;
        bool Current() => snapshot == draft && ReferenceEquals(configurationText, original) && CanStartRoutePlan;
        var editor = new ConfigurationEditor(original, Current() ? snapshot?.Address : null, T, Current, themePreference);
        var plan = await editor.ShowDialog<RouteDraft?>(this);
        if (plan == null) return;
        if (!Current())
        {
            ConfigurationHint.Text = T("EdStale");
            return;
        }
        draft = plan;
        OpenDraft();
    }

    private async Task ExportConfigurationAsync()
    {
        if (configurationText == null)
            return;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = T("ExportConfiguration"),
                SuggestedFileName = "startup-config.txt"
            });
            if (file == null)
                return;
            using (file)
            await using (var stream = await file.OpenWriteAsync())
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                await writer.WriteAsync(configurationText);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            connectionMessage = "ExportError";
            ShowPage("router");
            Translate();
        }
    }

    private void UpdateTransportHint()
    {
        TransportHint.IsVisible = !IsRemote && Address.Text?.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true;
        TransportHint.Text = T("HttpWarning");
    }

    private async Task FindRoutersAsync()
    {
        if (discoveryCancellation != null || IsRemote)
            return;
        ShowPage("router");
        using var cancellation = new CancellationTokenSource();
        discoveryCancellation = cancellation;
        FindButton.IsEnabled = false;
        ConnectButton.IsEnabled = false;
        CancelSearchButton.IsVisible = true;
        connectionMessage = "Searching";
        Translate();
        try
        {
            var candidates = await new RouterDiscovery().FindAsync(cancellation.Token);
            Candidates.ItemsSource = candidates;
            Candidates.IsVisible = candidates.Count > 0;
            CandidatesLabel.IsVisible = candidates.Count > 0;
            connectionMessage = candidates.Count > 0 ? "SearchComplete" : "NoCandidates";
        }
        catch (OperationCanceledException)
        {
            connectionMessage = "Cancelled";
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            connectionMessage = "SearchError";
        }
        finally
        {
            discoveryCancellation = null;
            FindButton.IsEnabled = true;
            ConnectButton.IsEnabled = true;
            CancelSearchButton.IsVisible = false;
            Translate();
        }
    }

    private void RefreshRows()
    {
        RenderRouteGroups();
        if (GroupView.IsVisible)
        {
            Routes.ItemsSource = report?.Routes;
            UpdateRouteButtons();
            return;
        }
        UpdateServiceGrouping();
        var term = Search.Text?.Trim() ?? "";
        var rows = report?.Routes;
        if (rows is not null && ServiceAddress() is { } address)
            rows = rows.Where(route => (Duplicates.IsChecked != true || route.FirstOccurrence.HasValue) &&
                System.Net.IPNetwork.Parse(route.Network).Contains(address)).ToArray();
        else if (rows is not null && (term.Length > 0 || Duplicates.IsChecked == true))
            rows = rows.Where(r => (Duplicates.IsChecked != true || r.FirstOccurrence.HasValue) &&
                (r.Network.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                 RouterText.MatchesSearch(r.Parameters, term) ||
                 RouteGroup.SelectedIndex == GroupByService && ServiceGroups(r).Any(group => group.Contains(term, StringComparison.OrdinalIgnoreCase)))).ToArray();
        SetRouteRows(rows);
        Status.Text = notice != null ? T(notice) : report == null ? T("Initial") :
            string.Format(culture, T("Result"), fileName, report.Routes.Count, repeatCount, report.Skipped, rows!.Count);
    }
}
