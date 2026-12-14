using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

internal sealed record UpdatePreferences(bool Background = false, int Hours = 24, DateTimeOffset? Last = null,
    DateTimeOffset? Success = null, int Failures = 0)
{
    public DateTimeOffset? Due => !Background || Hours == 0 ? null :
        Last == null ? DateTimeOffset.MinValue :
        Last.Value.AddMinutes(Failures == 0 ? Hours * 60 : Math.Min(Hours * 60, 5 << Math.Clamp(Failures - 1, 0, 6)));

    public UpdatePreferences Checked(DateTimeOffset time, bool failed) => this with
    {
        Last = time, Success = failed ? Success : time, Failures = failed ? Math.Min(Failures + 1, 7) : 0
    };
}

public partial class MainWindow
{
    private static readonly int[] Intervals = [0, 1, 6, 12, 24, 48, 168];
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private UpdatePreferences preferences = new();
    private bool renderingUpdates, updatesInitialized, updateStorageError, updatingAutomatically;
    private CancellationTokenSource? updateRequest;
    private bool checkingCatalogOnly, catalogCheckFailed;
    private RockBlackCatalog? pendingCatalog;
    private IReadOnlyList<ServiceDifference> catalogDifferences = [];
    private sealed record LocalChange(ServiceProfile Source, CustomServiceSnapshot Answers, ServiceDifference Difference);
    private readonly Dictionary<string, LocalChange> localChanges = [];
    private readonly List<string> updateFailures = [];
    private string CandidateFile => addressFile + ".candidate.zip";
    private string PreferenceFile => addressFile + ".updates.json";
    private string DomainOptIn => ProfilesDirectory + Path.DirectorySeparatorChar + "check-domains";
    private int differenceOffset;
    private const int DifferencePage = 100;
    private int UpdatesCount => catalogDifferences.Count + localChanges.Count;

    private void InitializeUpdates()
    {
        try
        {
            if (File.Exists(PreferenceFile))
            {
                var loaded = JsonSerializer.Deserialize<UpdatePreferences>(LocalTextFile.Read(PreferenceFile));
                if (loaded != null && Intervals.Contains(loaded.Hours) && loaded.Failures is >= 0 and <= 7 &&
                    !(loaded.Last > DateTimeOffset.UtcNow)) preferences = loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { updateStorageError = true; }
        try
        {
            if (File.Exists(addressFile + ".catalog.zip"))
                AcceptCatalog(RockBlackCatalog.LoadCache(addressFile + ".catalog.zip"), persist: false);
            if (catalog != null && File.Exists(CandidateFile))
            {
                var candidate = RockBlackCatalog.LoadCache(CandidateFile);
                catalogDifferences = ServiceDifference.CompareCatalogs(catalog, candidate);
                if (catalogDifferences.Count > 0) pendingCatalog = candidate;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { updateStorageError = true; }
        BackgroundMode.IsChecked = preferences.Background;
        CheckDomains.IsChecked = File.Exists(DomainOptIn);
        UpdateNotice.Click += (_, _) => ShowPage("updates");
        UpdatesPageButton.Click += (_, _) => ShowPage("updates");
        CheckUpdates.Click += async (_, _) => await CheckUpdatesAsync();
        RetryCatalog.Click += async (_, _) => await CheckUpdatesAsync(catalogOnly: true);
        CancelUpdates.Click += (_, _) => updateRequest?.Cancel();
        AcceptUpdates.Click += (_, _) =>
        {
            if (!AcceptUpdates.IsEnabled || pendingCatalog == null || draft?.PlanCount > 0) return;
            AcceptCatalog(pendingCatalog);
            RenderUpdates();
        };
        ReviewProfileUpdate.Click += (_, _) => ReviewLocalUpdate();
        BackgroundMode.IsCheckedChanged += (_, _) =>
        {
            if (renderingUpdates) return;
            preferences = preferences with { Background = BackgroundMode.IsChecked == true };
            if (!preferences.Background && updatingAutomatically) updateRequest?.Cancel();
            ConfigureBackground();
            SavePreferences();
            RenderUpdates();
        };
        CheckDomains.IsCheckedChanged += (_, _) =>
        {
            if (renderingUpdates) return;
            updateRequest?.Cancel();
            localChanges.Clear();
            try
            {
                if (CheckDomains.IsChecked == true)
                {
                    Directory.CreateDirectory(ProfilesDirectory);
                    File.WriteAllText(DomainOptIn, "1");
                }
                else if (File.Exists(DomainOptIn)) File.Delete(DomainOptIn);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                updateStorageError = true;
                renderingUpdates = true;
                CheckDomains.IsChecked = File.Exists(DomainOptIn);
                renderingUpdates = false;
            }
            RenderUpdates();
        };
        CheckFrequency.SelectionChanged += (_, _) =>
        {
            if (renderingUpdates || CheckFrequency.SelectedIndex < 0) return;
            preferences = preferences with { Hours = Intervals[CheckFrequency.SelectedIndex] };
            if (preferences.Hours == 0 && updatingAutomatically) updateRequest?.Cancel();
            updateTimer.IsEnabled = preferences.Background && preferences.Hours != 0;
            SavePreferences();
            RenderUpdates();
        };
        ChangedServices.SelectionChanged += (_, _) =>
        {
            if (!renderingUpdates) { differenceOffset = 0; RenderDifference(); }
        };
        PreviousChanges.Click += (_, _) => { differenceOffset -= DifferencePage; RenderDifference(); };
        NextChanges.Click += (_, _) => { differenceOffset += DifferencePage; RenderDifference(); };
        updateTimer.Tick += async (_, _) => await CheckDueAsync();
        updatesInitialized = true;
        InitializeTray();
        Closed += (_, _) =>
        {
            updateTimer.Stop();
            updateRequest?.Cancel();
            DisposeTray();
        };
    }

    private void ClearCandidate()
    {
        pendingCatalog = null;
        catalogDifferences = [];
        try { if (File.Exists(CandidateFile)) File.Delete(CandidateFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { updateStorageError = true; }
    }

    private void ResetWorkspaceUpdates()
    {
        if (!updatesInitialized) return;
        if (!checkingCatalogOnly) updateRequest?.Cancel();
        localChanges.Clear();
        updateFailures.Clear();
        renderingUpdates = true;
        CheckDomains.IsChecked = File.Exists(DomainOptIn);
        renderingUpdates = false;
        RenderUpdates();
    }

    private void SavePreferences()
    {
        var temporary = PreferenceFile + "." + Path.GetRandomFileName();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(PreferenceFile))!);
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(preferences));
                File.Move(temporary, PreferenceFile, true);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { updateStorageError = true; }
    }

    private bool CanCheck => !exiting && updateRequest == null && commentRead == null && serviceRead == null && matchingRequest == null &&
        !Observing && applyCancellation == null && connectionCancellation == null && !openingFile;

    internal Task CheckDueAsync() => preferences.Due <= DateTimeOffset.UtcNow && CanCheck ?
        CheckUpdatesAsync(automatic: true) : Task.CompletedTask;

    internal async Task CheckUpdatesAsync(bool catalogOnly = false, bool automatic = false)
    {
        if (!CanCheck) return;
        using var request = new CancellationTokenSource();
        var token = request.Token;
        updateRequest = request;
        checkingCatalogOnly = catalogOnly;
        updatingAutomatically = automatic;
        if (catalogOnly && !automatic || serviceMessage == "CatalogUnavailable") serviceMessage = null;
        var errors = new List<string>();
        RenderUpdates();
        RenderServices();
        if (catalog == null && RouteTabs.SelectedItem == ActiveTab) RenderActiveRoutes();
        try
        {
            try
            {
                var next = await downloadCatalog(token);
                token.ThrowIfCancellationRequested();
                var prior = catalog;
                var differences = prior == null ? [] : await Task.Run(() =>
                    ServiceDifference.CompareCatalogs(prior, next), token);
                token.ThrowIfCancellationRequested();
                if (catalog != prior) return;
                catalogCheckFailed = false;
                if (differences.Count == 0)
                {
                    if (prior?.Revision != next.Revision) AcceptCatalog(next);
                    else ClearCandidate();
                }
                else
                {
                    try { next.SaveCache(CandidateFile); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { updateStorageError = true; }
                    pendingCatalog = next;
                    catalogDifferences = differences;
                    if (catalogOnly && !automatic && currentPage == "services") ShowPage("updates");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or
                InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                errors.Add("RockBlack");
                catalogCheckFailed = true;
                if (catalogOnly && !automatic) serviceMessage = "CatalogUnavailable";
            }
            if (!catalogOnly && CheckDomains.IsChecked == true && !Observing)
                await CheckLocalProfilesAsync(errors, token);
            token.ThrowIfCancellationRequested();
            updateFailures.Clear();
            updateFailures.AddRange(errors);
            if (!catalogOnly || CheckDomains.IsChecked != true)
                preferences = preferences.Checked(DateTimeOffset.UtcNow, errors.Count > 0);
            SavePreferences();
            differenceOffset = 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            updateRequest = null;
            checkingCatalogOnly = false;
            updatingAutomatically = false;
            RenderUpdates();
            RenderServices();
            if (catalog == null && RouteTabs.SelectedItem == ActiveTab) RenderActiveRoutes();
        }
    }

    private async Task CheckLocalProfilesAsync(List<string> errors, CancellationToken token)
    {
        var directory = ProfilesDirectory;
        string[] files;
        try { files = Directory.GetFiles(directory, "profile-*.txt"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { errors.Add(T("CustomService")); return; }
        var changes = new Dictionary<string, LocalChange>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(file)[8..];
            try
            {
                var source = ServiceProfile.FromSavedProfile(name, await LocalTextFile.ReadAsync(file, token));
                if (source.Domains.Count == 0) continue;
                var old = source.Snapshot!;
                var answers = await CustomServiceSnapshot.ResolveAsync(string.Join('\n', source.Domains),
                    old.Networks, resolveDomain, token);
                var selected = answers.SelectAddresses(old.ExcludedAddresses.ToHashSet());
                var updated = ServiceProfile.FromSavedProfile(name, selected.Serialize());
                if (old.Serialize() != selected.Serialize())
                    changes[name] = new(source, answers, ServiceDifference.Compare(source, updated));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                errors.Add(name);
                if (localChanges.TryGetValue(name, out var previous)) changes[name] = previous;
            }
        }
        token.ThrowIfCancellationRequested();
        localChanges.Clear();
        foreach (var change in changes) localChanges.Add(change.Key, change.Value);
    }

    private void ReviewLocalUpdate()
    {
        if (!ReviewProfileUpdate.IsEnabled || SelectedDifference() is not { } difference ||
            !localChanges.TryGetValue(difference.Name, out var update)) return;
        ResetCatalogFilters();
        RefreshServiceNames();
        if (!IsCurrentProfile(update.Source))
        {
            ShowPage("services");
            return;
        }
        ShowServiceEditor(false);
        CatalogService.SelectedItem = difference.Name;
        serviceProfile = update.Source;
        ClearServiceRefresh();
        refreshSource = update.Source;
        refreshExcluded.UnionWith(refreshSource.Snapshot!.ExcludedAddresses);
        refreshedAnswers = update.Answers;
        ShowPage("services");
    }
}
