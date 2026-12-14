using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private RouterProfilesFile profilesFile = null!;
    private RouterProfile[] profiles = [];
    private RouterProfile? SelectedRouter => RouterProfiles.SelectedItem as RouterProfile;
    private RouterProfile? activeRouter;
    private Guid? serviceWorkspace;
    private bool profileBusy, profileReadError, confirmingDelete;
    private readonly Dictionary<Guid, ReconnectStore> stores = [];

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
        RouterProfiles.ItemsSource = profiles;
        RouterProfiles.SelectionChanged += (_, _) =>
        {
            if (SelectedRouter is { } selected) SelectRouter(selected);
        };
        ManualRouter.Click += (_, _) => SelectRouter(null);
        SaveRouter.Click += async (_, _) => await EditRouterAsync(false);
        DeleteRouter.Click += async (_, _) => await EditRouterAsync(true);
        RouterEditor.Collapsed += (_, _) => { confirmingDelete = false; DeleteRouter.Content = T("DeleteRouter"); };
    }

    private void SelectRouter(RouterProfile? profile)
    {
        confirmingDelete = false;
        if (profile == null) RouterProfiles.SelectedIndex = -1;
        RouterEditor.IsExpanded = false;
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
        if (!connected && session == null) SwitchServiceWorkspace(profile);
        RouterName.Text = profile?.Name ?? "";
        RememberRouter.IsChecked = profile?.Remember ?? false;
        PrimaryRouter.IsChecked = profile?.Primary ?? false;
        connectionMessage = null;
        Translate();
    }

    private string manualAddress = "http://192.168.1.1";

    private void RenderRouterProfiles()
    {
        RouterPicker.IsVisible = profiles.Length > 0;
        ManualRouter.IsVisible = SelectedRouter != null;
        RouterProfiles.PlaceholderText = T("ManualConnection");
        RouterProfiles.ItemTemplate = new FuncDataTemplate<RouterProfile>((item, _) =>
        {
            var title = item == null ? T("ManualConnection") : (item.Primary ? "★ " : "") + item.Name + " · " +
                T(item.Remote ? "RemoteMode" : "LocalRouter");
            var label = new TextBlock { Text = title, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(label, title);
            return label;
        });
        ManualRouter.Content = T("ManualRouter");
        RouterEditor.Header = T(SelectedRouter == null ? "CreateRouterProfile" : "RouterEditor");
        RouterName.Watermark = T("RouterName");
        RememberRouter.Content = T("RememberRouter");
        PrimaryRouter.Content = T("PrimaryRouter");
        ProfileHint.Text = T("ProfileHint");
        SaveRouter.Content = T("SaveRouter");
        DeleteRouter.Content = T(confirmingDelete ? "ConfirmDeleteRouter" : "DeleteRouter");
        DeleteRouter.IsVisible = SelectedRouter != null;
    }

    private async Task EditRouterAsync(bool delete)
    {
        if (profileBusy || !RouterEditor.IsEnabled) return;
        var prior = SelectedRouter;
        if (delete && prior == null) return;
        if (delete && !confirmingDelete)
        {
            confirmingDelete = true;
            DeleteRouter.Content = T("ConfirmDeleteRouter");
            return;
        }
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
            if (prior != null && activeRouter?.Id == prior.Id && next?.Address == prior.Address)
                activeRouter = next;
            var password = Password.Text;
            RouterProfiles.ItemsSource = profiles;
            if (next == null) SelectRouter(null);
            else
            {
                RouterProfiles.SelectedItem = next;
                if (prior == null || prior.Address == next.Address && prior.Username == next.Username && prior.Remote == next.Remote)
                    Password.Text = password;
            }
            confirmingDelete = false;
            if (prior != null && (next == null || !next.Remember || prior.Address != next.Address ||
                prior.Username != next.Username || prior.Remote != next.Remote))
                await StoreFor(prior).ForgetProfileAsync();
            RouterEditor.IsExpanded = false;
            connectionMessage = delete ? "RouterRemoved" : "RouterSaved";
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
