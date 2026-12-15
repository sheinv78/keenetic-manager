using KeeneticManager.Core;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private ServiceProfile? refreshSource;
    private CustomServiceSnapshot? refreshedAnswers;
    private ServiceProfile? refreshSelection;
    private readonly HashSet<string> refreshExcluded = [];
    private string? refreshLanguage;

    private void InitializeServiceRefresh()
    {
        RefreshServiceDns.Click += async (_, _) => await RefreshServiceDnsAsync();
        CancelServiceRefresh.Click += (_, _) => serviceRead?.Cancel();
        DiscardServiceRefresh.Click += (_, _) =>
        {
            ClearServiceRefresh();
            RenderServices();
        };
        SaveServiceRefresh.Click += (_, _) => SaveRefreshedProfile();
    }

    private void ClearServiceRefresh()
    {
        refreshSource = refreshSelection = null;
        refreshedAnswers = null;
        refreshExcluded.Clear();
        ServiceRefreshRows.Children.Clear();
        RefreshDiff.Text = "";
        refreshLanguage = null;
    }

    private async Task RefreshServiceDnsAsync()
    {
        if (!CanRefreshService || serviceProfile is not { Snapshot.Answers.Length: > 0 } source) return;
        ClearServiceRefresh();
        using var request = new CancellationTokenSource();
        serviceRead = request;
        refreshSource = source;
        serviceMessage = null;
        RenderServices();
        try
        {
            var result = await CustomServiceSnapshot.ResolveAsync(string.Join('\n', source.Domains),
                source.Snapshot.Networks, resolveDomain, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (refreshSource != source || serviceProfile != source) return;
            refreshExcluded.UnionWith(source.Snapshot.ExcludedAddresses);
            refreshedAnswers = result;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (InvalidDataException) { serviceMessage = "InvalidServiceInput"; }
        finally
        {
            if (refreshedAnswers == null) ClearServiceRefresh();
            serviceRead = null;
            RenderServices();
        }
    }

    private bool CanRefreshService => !Observing && serviceRead == null && applyCancellation == null &&
        draft is null or { PlanCount: 0 };

    private void RenderServiceRefresh()
    {
        if (refreshSource != null && refreshSource != serviceProfile) ClearServiceRefresh();
        var available = serviceProfile?.Snapshot?.Answers.Length > 0;
        var idle = CanRefreshService;
        RefreshServiceDns.IsVisible = available;
        RefreshServiceDns.IsEnabled = idle && refreshSource == null;
        RefreshServiceDns.Content = T("RefreshServiceDns");
        CancelServiceRefresh.IsVisible = refreshSource != null && refreshedAnswers == null;
        CancelServiceRefresh.Content = T("Cancel");
        RefreshPanel.IsVisible = refreshedAnswers != null;
        if (refreshSource == null || refreshedAnswers == null) return;
        CustomServiceDetails.IsExpanded = true;
        SaveServiceRefresh.Content = T("SaveServiceRefresh");
        DiscardServiceRefresh.Content = T("Cancel");
        if (refreshLanguage != culture.Name)
        {
            refreshLanguage = culture.Name;
            var networks = refreshedAnswers.Networks;
            var manual = string.IsNullOrWhiteSpace(networks) ? null : ServiceProfile.FromNetworks(refreshSource.Name, networks);
            BuildAddressRows(ServiceRefreshRows, refreshedAnswers, manual, refreshExcluded, UpdateRefreshSelection);
        }
        UpdateRefreshSelection();
    }

    private void UpdateRefreshSelection()
    {
        if (refreshSource == null || refreshedAnswers == null) return;
        var selected = refreshedAnswers.SelectAddresses(refreshExcluded);
        var complete = selected.Answers.All(answer => answer.Addresses.Length > 0);
        var content = selected.Serialize();
        refreshSelection = complete ? ServiceProfile.FromSavedProfile(refreshSource.Name, content) : null;
        SaveServiceRefresh.IsEnabled = complete && CanRefreshService && content != refreshSource.Snapshot!.Serialize();
        if (refreshSelection == null)
        {
            RefreshDiff.Text = T("IncompleteDns");
            return;
        }
        var added = refreshSelection.Networks.Except(refreshSource.Networks).ToArray();
        var removed = refreshSource.Networks.Except(refreshSelection.Networks).ToArray();
        RefreshDiff.Text = added.Length + removed.Length == 0 ? T("SameNetworks") :
            string.Join('\n', added.Select(network => "+ " + network).Concat(removed.Select(network => "− " + network)));
    }

    private bool IsCurrentProfile(ServiceProfile profile)
    {
        if (profile.IsCatalog) return catalogProfiles.GetValueOrDefault(profile.Name) == profile;
        try
        {
            if (customProfiles.TryGetValue(profile.Name, out var path) &&
                ServiceProfile.FromSavedProfile(profile.Name, LocalTextFile.Read(path)).Fingerprint == profile.Fingerprint)
                return true;
            serviceMessage = "ProfileChanged";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            serviceMessage = "ProfileStorageError";
        }
        return false;
    }

    private void SaveRefreshedProfile()
    {
        if (!SaveServiceRefresh.IsEnabled || refreshSource == null || refreshSource != serviceProfile ||
            refreshSelection?.Snapshot == null || !CanRefreshService) return;
        try
        {
            var temporary = Path.Combine(ProfilesDirectory, Path.GetRandomFileName());
            try
            {
                PrivateFile.WriteNewText(temporary, refreshSelection.Snapshot.Serialize());
                if (!IsCurrentProfile(refreshSource)) return;
                File.Replace(temporary, customProfiles[refreshSource.Name], null);
            }
            finally { File.Delete(temporary); }
            serviceProfile = refreshSelection;
            RefreshCoverage();
            localChanges.Remove(refreshSelection.Name);
            RenderUpdates();
            serviceMessage = "ProfileRefreshed";
            ClearServiceRefresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { serviceMessage = "ProfileStorageError"; }
        finally { RenderServices(); }
    }
}
