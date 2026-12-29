using Avalonia.Controls;
using Avalonia.Interactivity;

namespace KeeneticManager.Desktop;

internal sealed record RouterTile(RouterProfile Profile, string Title, string Details, bool Active, bool Selected,
    bool Confirming, string SelectLabel, string EditLabel, string DeleteLabel, string Question, string CancelLabel)
{
    public bool CanSelect => !Active && !Selected;
}

public partial class MainWindow
{
    private RouterProfilesFile profilesFile = null!;
    private RouterProfile[] profiles = [];
    private RouterProfile? SelectedRouter { get; set; }
    private RouterProfile? beforeEdit;
    private (bool Remote, string? Address, string? Username) manualBeforeEdit;
    private bool editingProfile, returnToSession;
    private Guid? deletingProfile;
    private RouterProfile? activeRouter;
    private Guid? serviceWorkspace;
    private bool profileBusy, profileReadError;
    private readonly Dictionary<Guid, ReconnectStore> stores = [];

    // Без файла действует прежний выбор. «none» оставляет режим включённым без входа на другой роутер.
    private string LastRouterFile => addressFile + ".last-router";
    private string lastRouter = "none";
    private bool restoreLast;
    private RouterProfile? LastRouterProfile => profiles.FirstOrDefault(item => item.Id.ToString("N") == lastRouter);

    private string StartupRouterHint()
    {
        if (lastRouter == "remote") return T("RestoreLastRouterRemote");
        if (lastRouter == "local") return T("RestoreLastRouterLocal");
        if (LastRouterProfile is not { } profile) return T("RestoreLastRouterFirst");

        // Сохранённый пароль не гарантирует автовход после отключения вручную.
        var key = profile.Remember && StoreFor(profile).Exists ? "RestoreLastRouterHint" : "RestoreLastRouterLogin";
        return string.Format(culture, T(key), profile.Name);
    }

    private void InitializeStartupRouter()
    {
        try
        {
            var value = LocalTextFile.Read(LastRouterFile);
            if (value is not ("none" or "local" or "remote") && !Guid.TryParseExact(value, "N", out _))
                throw new InvalidDataException();
            lastRouter = value.ToLowerInvariant();
            restoreLast = true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception ex) when (ReconnectStore.IsStorageError(ex))
        {
            restoreLast = true;
            RestoreLastRouterWarning.IsVisible = true;
        }
        RestoreLastRouter.IsChecked = restoreLast;
        RestoreLastRouter.IsCheckedChanged += (_, _) =>
        {
            var enabled = RestoreLastRouter.IsChecked == true;
            if (enabled == restoreLast) return;
            SaveStartupRouter(enabled);
            RestoreLastRouter.IsChecked = restoreLast;
            RenderRouterProfiles();
        };
    }

    private void SaveStartupRouter(bool enabled)
    {
        try
        {
            if (enabled) PrivateFile.WriteText(LastRouterFile, lastRouter);
            else File.Delete(LastRouterFile);
            restoreLast = enabled;
            RestoreLastRouterWarning.IsVisible = false;
        }
        catch (Exception ex) when (ReconnectStore.IsStorageError(ex))
        {
            RestoreLastRouterWarning.IsVisible = true;
        }
    }

    private void RememberLastRouter(string target)
    {
        if (lastRouter == target && !RestoreLastRouterWarning.IsVisible) return;
        lastRouter = target;
        if (restoreLast) SaveStartupRouter(true);
    }

    private ReconnectStore StoreFor(RouterProfile profile)
    {
        if (!stores.TryGetValue(profile.Id, out var store))
            stores[profile.Id] = store = new ReconnectStore(addressFile + "." + profile.Id.ToString("N") + ".resume");
        return store;
    }

    internal static bool ValidProfileAddress(RouterProfile profile) =>
        TryAddress(profile.Address, out var uri) && uri!.Port != 0 &&
        profile.Address == uri.GetLeftPart(UriPartial.Authority) &&
        (!profile.Remote || TryRemoteAddress(profile.Address, out _));

    private bool HasUnsavedProfile()
    {
        var name = RouterName.Text?.Trim() ?? "";
        return SelectedRouter is { } profile
            ? !MatchesInput(profile) || name != profile.Name || profile.Remember != RememberRouter.IsChecked ||
              profile.Primary != PrimaryRouter.IsChecked
            : name.Length != 0 || RememberRouter.IsChecked == true || PrimaryRouter.IsChecked == true;
    }

    private async Task EndRouterLoginAsync()
    {
        if (activeRouter == null)
        {
            if (!remoteSession) await ForgetConnectionAsync();
            return;
        }
        try { StoreFor(activeRouter).SetAutoRestore(false); }
        catch (Exception ex) when (ReconnectStore.IsStorageError(ex)) { reconnectStorageError = true; }
    }

    private bool MatchesInput(RouterProfile profile) => profile.Remote == IsRemote &&
        profile.Username == UserName.Text && TryInputAddress(out var uri) &&
        profile.Address == uri!.GetLeftPart(UriPartial.Authority);

    private void InitializeRouterProfiles()
    {
        profilesFile = new RouterProfilesFile(addressFile + ".routers.json");
        try { profiles = profilesFile.Read(); }
        catch (Exception ex) when (ReconnectStore.IsStorageError(ex))
        {
            profileReadError = true;
            connectionMessage = "RouterProfilesError";
        }
        InitializeStartupRouter();
        RouterPage.SizeChanged += (_, _) => ArrangeRouters();
        RouterProfiles.SizeChanged += (_, args) =>
        {
            if (RouterProfiles.ItemsPanelRoot is WrapPanel tiles && args.NewSize.Width > 0)
            {
                var width = args.NewSize.Width;
                tiles.ItemWidth = Math.Floor(width / Math.Max(1, (int)(width / 330)));
            }
        };
        ManualRouter.Click += (_, _) => SelectRouter(null);
        AddRouter.Click += (_, _) => BeginProfileEdit(null);
        CancelRouterEdit.Click += (_, _) => CancelProfileEdit();
        SaveRouter.Click += async (_, _) => await EditRouterAsync(SelectedRouter, delete: false);
    }

    private void ArrangeRouters()
    {
        var width = RouterPage.Bounds.Width;
        var wide = width >= 790 && RouterPicker.IsVisible;
        ConnectionPane.Width = wide ? Math.Clamp(width * .54, 440, 520) : Math.Min(width, 540);
        Grid.SetColumn(RouterPicker, wide ? 1 : 0);
        Grid.SetColumnSpan(RouterPicker, wide ? 1 : 2);
        Grid.SetRow(RouterPicker, wide ? 0 : 1);
        RouterPicker.Margin = wide ? new(18, 0, 0, 0) : new(0, 18, 0, 0);
    }

    private void ChooseRouterTile(object? sender, RoutedEventArgs args)
    {
        if (!RouterPicker.IsEnabled || sender is not Button { DataContext: RouterTile tile }) return;
        editingConnection = connected && !tile.Active;
        SelectRouter(tile.Profile);
        RouterPage.ScrollToHome();
        if (!tile.Active) Password.Focus();
    }

    private void EditRouterTile(object? sender, RoutedEventArgs args)
    {
        if (RouterPicker.IsEnabled && sender is Button { DataContext: RouterTile tile }) BeginProfileEdit(tile.Profile);
    }

    private void BeginProfileEdit(RouterProfile? profile)
    {
        if (editingProfile || !AddRouter.IsEnabled) return;
        beforeEdit = SelectedRouter;
        if (beforeEdit == null) manualBeforeEdit = (IsRemote, Address.Text, UserName.Text);
        returnToSession = connected && !editingConnection;
        editingConnection = connected;
        editingProfile = true;
        if (profile == null && SelectedRouter == null)
        {
            deletingProfile = null;
            connectionMessage = null;
            Password.Text = "";
            SetPasswordVisibility(false);
            Translate();
        }
        else SelectRouter(profile);
        RouterPage.ScrollToHome();
        RouterName.Focus();
    }

    private void CancelProfileEdit()
    {
        if (!editingProfile || profileBusy) return;
        editingProfile = false;
        if (returnToSession && connected) ShowConnectionForm(false);
        else
        {
            SelectRouter(beforeEdit);
            if (beforeEdit == null)
            {
                RemoteMode.IsChecked = manualBeforeEdit.Remote;
                Address.Text = manualBeforeEdit.Address;
                UserName.Text = manualBeforeEdit.Username;
            }
        }
        RouterPage.ScrollToHome();
    }

    private void DeleteRouterTile(object? sender, RoutedEventArgs args)
    {
        if (!RouterPicker.IsEnabled || sender is not Button { DataContext: RouterTile tile }) return;
        deletingProfile = tile.Profile.Id;
        RenderRouterProfiles();
    }

    private void CancelRouterDeletion(object? sender, RoutedEventArgs args)
    {
        deletingProfile = null;
        RenderRouterProfiles();
    }

    private async void ConfirmRouterDeletion(object? sender, RoutedEventArgs args)
    {
        if (!RouterPicker.IsEnabled || sender is not Button { DataContext: RouterTile tile } ||
            tile.Profile.Id != deletingProfile || !tile.Confirming) return;
        await EditRouterAsync(tile.Profile, delete: true);
    }

    private void SelectRouter(RouterProfile? profile)
    {
        alternativeLogin = null;
        deletingProfile = null;
        SelectedRouter = profile;
        Password.Text = "";
        SetPasswordVisibility(false);
        RemoteMode.IsChecked = profile?.Remote ?? false;
        if (profile != null)
        {
            Address.Text = profile.Address;
            UserName.Text = profile.Username;
        }
        else
        {
            Address.Text = manualAddress;
            UserName.Text = savedLoginIdentity?.Username ?? "admin";
        }
        if (!editingProfile && !connected && session == null) SwitchServiceWorkspace(profile);
        RouterName.Text = profile?.Name ?? "";
        RememberRouter.IsChecked = profile?.Remember ?? false;
        PrimaryRouter.IsChecked = profile?.Primary ?? false;
        connectionMessage = null;
        Translate();
    }

    private string manualAddress = "http://192.168.1.1";

    private void RenderRouterProfiles()
    {
        RouterPicker.IsVisible = profiles.Length > 0 || restoreLast;
        ArrangeRouters();
        SavedRoutersHeading.Text = T("SavedRouters");
        RestoreLastRouterLabel.Text = T("RestoreLastRouter");
        RestoreLastRouterHint.IsVisible = restoreLast && !profileReadError && !RestoreLastRouterWarning.IsVisible;
        RestoreLastRouterHint.Text = RestoreLastRouterHint.IsVisible ? StartupRouterHint() : "";
        RestoreLastRouterWarning.Text = T("RestoreLastRouterWarning");
        AddRouter.Content = T("AddRouter");
        AddRouter.IsVisible = currentPage == "router" && !editingProfile;
        ProfileSelection.IsVisible = !editingProfile && SelectedRouter != null;
        SelectedRouterName.Text = SelectedRouter?.Name;
        ManualRouter.Content = T("ManualRouter");
        RouterEditor.IsVisible = ProfileNameInput.IsVisible = editingProfile;
        LoginActions.IsVisible = PasswordInput.IsVisible = !editingProfile;
        ProfileEditorHeading.Text = T(SelectedRouter == null ? "NewRouter" : "EditRouter");
        RouterName.Watermark = T("RouterName");
        RememberRouter.Content = T("RememberRouter");
        PrimaryRouter.Content = T("PrimaryRouter");
        ProfileHint.Text = T(restoreLast ? "LastRouterProfileHint" : "ProfileHint");
        SaveRouter.Content = T("SaveRouter");
        CancelRouterEdit.Content = T("Cancel");

        var tiles = profiles.Select(profile =>
        {
            bool active = connected && activeRouter?.Id == profile.Id && draft?.Address?.GetLeftPart(UriPartial.Authority) == profile.Address &&
                remoteSession == profile.Remote && sessionUsername == profile.Username;
            bool selected = (!connected || editingConnection) && SelectedRouter?.Id == profile.Id;
            return new RouterTile(profile, (profile.Primary ? "★ " : "") + profile.Name,
                T(profile.Remote ? "RemoteMode" : "LocalNetwork") + " · " + profile.Username, active, selected,
                deletingProfile == profile.Id, T(active ? "Connected" : selected ? "SelectedRouter" : "ChooseRouter"),
                T("EditRouterAction"), T("DeleteRouter"), T(active ? "DeleteActiveRouter" : "ConfirmDeleteRouter"), T("Cancel"));
        }).ToArray();
        if (RouterProfiles.ItemsSource is not RouterTile[] old || !old.SequenceEqual(tiles))
            RouterProfiles.ItemsSource = tiles;
    }

    private async Task EditRouterAsync(RouterProfile? prior, bool delete)
    {
        if (profileBusy || !SaveRouter.IsEnabled || prior != null && !profiles.Contains(prior) ||
            (delete ? prior == null || prior.Id != deletingProfile : !editingProfile)) return;
        var name = RouterName.Text?.Trim() ?? "";
        var username = UserName.Text?.Trim() ?? "";
        if (!delete && (name.Length == 0 || username.Length == 0 || profiles.Any(item =>
            item.Id != prior?.Id && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase))))
        {
            connectionMessage = "InvalidRouterProfile";
            Translate();
            return;
        }
        RouterProfile? next = null;
        if (!delete)
        {
            if (!TryInputAddress(out var endpoint) || endpoint!.Port == 0)
            {
                connectionMessage = IsRemote ? "RemoteInvalid" : "InvalidAddress";
                Translate();
                return;
            }
            next = new(prior?.Id ?? Guid.NewGuid(), name, endpoint.GetLeftPart(UriPartial.Authority),
                username, IsRemote, RememberRouter.IsChecked == true, PrimaryRouter.IsChecked == true);
        }
        var updated = profiles.Where(item => item.Id != prior?.Id)
            .Select(item => next?.Primary == true ? item with { Primary = false } : item).ToList();
        if (next != null) updated.Add(next);
        profileBusy = true;
        UpdatePlanView();
        try
        {
            var items = updated.OrderBy(item => item.Remote).ThenBy(item => item.Name).ToArray();
            profilesFile.Write(items);
            profiles = items;
            deletingProfile = null;
            editingProfile = false;
            var sameAccount = prior != null && next != null && prior.Address == next.Address &&
                prior.Username == next.Username && prior.Remote == next.Remote;
            if (prior != null && !sameAccount && lastRouter == prior.Id.ToString("N"))
                RememberLastRouter("none");
            if (next != null)
            {
                if (sameAccount && activeRouter?.Id == next.Id) activeRouter = next;
                if (returnToSession && sameAccount && activeRouter?.Id == next.Id) editingConnection = false;
                SelectRouter(next);
            }
            else if (SelectedRouter?.Id == prior?.Id) SelectRouter(null);
            if (prior != null && (!sameAccount || next?.Remember != true))
                await StoreFor(prior).ForgetProfileAsync();
            connectionMessage = delete ? "RouterRemoved" : connected && !editingConnection ? null : "RouterSaved";
            RouterPage.ScrollToHome();
        }
        catch (Exception ex) when (ReconnectStore.IsStorageError(ex)) { connectionMessage = "RouterProfilesError"; }
        finally { profileBusy = false; Translate(); }
    }

    private void SwitchServiceWorkspace(RouterProfile? profile)
    {
        if (serviceWorkspace == profile?.Id) return;
        serviceWorkspace = profile?.Id;
        ResetWorkspaceUpdates();
        serviceRead?.Cancel();
        serviceProfile = null;
        customMessage = serviceMessage = null;
        ClearDnsResults();
        InvalidateServicePreview();
        CustomName.Text = CustomNetworks.Text = CustomDomains.Text = "";
        // Refresh the snapshot before changing selection. SelectionChanged renders the current list.
        RefreshServiceNames();
        ResetCatalogFilters();
        ServiceExit.SelectedIndex = -1;
        ShowServiceEditor(false);
        ImportSources.IsExpanded = ManualNetworks.IsExpanded = false;
        CatalogService.SelectedIndex = -1;
        if (CatalogService.ItemCount > 0) CatalogService.SelectedIndex = 0;
    }
}
