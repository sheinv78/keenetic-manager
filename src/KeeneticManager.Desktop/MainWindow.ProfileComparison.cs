using Avalonia.Controls;
using Avalonia.Controls.Templates;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public sealed record ComparisonRangeRow(string Network, string Description, bool Selectable);

public sealed record DroppedBindingRow(int Line, string Owner, string Description, bool Selectable, bool Partial)
{
    public bool CanSelect => Selectable || Partial;
}

public partial class MainWindow
{
    private readonly Dictionary<string, AssignedProfile> assignments = new(StringComparer.Ordinal);
    private string[] fileComparisonExits = [];
    private int comparisonRevision;
    private bool comparingProfiles;
    private IReadOnlyList<ProfileRange>? profileDifferences;
    private IReadOnlyList<ProfileRange>? displayedDifferences;
    private string? comparisonLanguage;
    private IReadOnlyList<DroppedProfileRange> droppedRanges = [];

    private string? comparisonConflict;
    private PartialRoutePreview? partialPreview;
    private bool calculatingSplit;

    private Dictionary<string, ServiceProfile> localProfiles = [];
    private ServiceProfile? ComparisonProfile
    {
        get
        {
            if (ComparisonService.SelectedItem is not string name) return null;
            if (serviceProfile?.Name == name) return serviceProfile;
            return catalogProfiles.GetValueOrDefault(name) ?? localProfiles.GetValueOrDefault(name);
        }
    }

    private void InitializeProfileComparison()
    {
        ComparisonService.ItemTemplate = new FuncDataTemplate<string>((name, _) =>
            name == null ? null : new TextBlock { Text = ServiceProfile.DisplayLabel(name) });
        ComparisonService.SelectionChanged += (_, _) => RenderComparisonInputs();
        ComparisonResults.SelectionChanged += (_, _) => UpdateComparisonAction();
        DroppedRangesList.SelectionChanged += (_, _) =>
        {
            partialPreview = null;
            RenderSplitPreview();
            UpdateComparisonAction();
        };
        PreviewSplit.Click += async (_, _) => await PreviewSplitAsync();
        StageSplit.Click += (_, _) =>
        {
            UpdateComparisonAction();
            if (!StageSplit.IsEnabled || partialPreview is not { } preview || VisiblePlan is not { } plan) return;
            var result = plan.StagePartialRoute(preview.Source.Line, assignments.Values.ToArray());
            comparisonConflict = result.Conflict;
            if (result.Added == 0) RenderProfileComparison();
            else
            {
                DroppedRangesList.SelectedItems!.Clear();
                OpenDraft();
            }
        };
        StageDroppedBindings.Click += (_, _) =>
        {
            UpdateComparisonAction();
            if (!StageDroppedBindings.IsEnabled || VisiblePlan is not { } plan || !ReferenceEquals(plan.Report, report)) return;
            var keys = DroppedRangesList.SelectedItems!.Cast<DroppedBindingRow>().Select(r => (r.Line, r.Owner)).ToArray();
            var result = plan.StageDroppedBindings(assignments.Values.ToArray(), keys);
            comparisonConflict = result.Conflict;
            if (result.Added == 0) RenderProfileComparison();
            else
            {
                DroppedRangesList.SelectedItems!.Clear();
                OpenDraft();
            }
        };
        StageComparisonRanges.Click += (_, _) => StageComparisonSelection();
        AddComparisonProfile.Click += (_, _) =>
        {
            if (ComparisonProfile is not { } profile || ServiceExit.SelectedItem is not string exit || report == null) return;
            assignments[profile.Name] = new(profile, exit);
            UpdateComparisonSelection();
        };
        RemoveComparisonProfile.Click += (_, _) =>
        {
            if (ComparisonProfiles.SelectedItem is AssignedProfile selected && assignments.Remove(selected.Name))
                UpdateComparisonSelection();
        };
        ComparisonProfiles.SelectionChanged += (_, _) =>
            RemoveComparisonProfile.IsEnabled = ComparisonProfiles.SelectedItem is AssignedProfile;
        RunProfileComparison.Click += async (_, _) => await CompareProfilesAsync();
    }

    private void ResetProfileComparison()
    {
        assignments.Clear();
        fileComparisonExits = fileCommentPlan == null ? [] : fileCommentPlan.Interfaces
            .Concat(report!.Routes.Select(r => r.Fields.Exit.Split(' ')[^1]).Where(RouteDraft.IsInterface))
            .Distinct().Order().ToArray();
        UpdateComparisonSelection();
    }

    private void UpdateComparisonSelection()
    {
        comparisonConflict = null;
        comparisonRevision++;
        profileDifferences = null;
        droppedRanges = [];
        partialPreview = null;
        ComparisonProfiles.ItemsSource = assignments.Values.OrderBy(a => a.Name).ToArray();
        RenderProfileComparison();
    }

    internal async Task CompareProfilesAsync()
    {
        if (report is not { } snapshot || comparingProfiles || assignments.Count == 0) return;
        comparisonConflict = null;
        int revision = comparisonRevision;
        var selected = assignments.Values.ToArray();
        comparingProfiles = true;
        RenderProfileComparison();
        try
        {
            var compared = await Task.Run(() => (Routes: ProfileRouteComparison.Compare(snapshot, selected),
                Dropped: ProfileRouteComparison.FindDroppedRanges(snapshot, selected)));
            if (revision == comparisonRevision && ReferenceEquals(report, snapshot))
            {
                profileDifferences = compared.Routes;
                droppedRanges = compared.Dropped;
            }
        }
        finally
        {
            comparingProfiles = false;
            RenderProfileComparison();
        }
    }

    internal async Task PreviewSplitAsync()
    {
        if (calculatingSplit || report is not { } snapshot || DroppedRangesList.SelectedItems is not
            [DroppedBindingRow { Partial: true } choice]) return;
        int revision = comparisonRevision;
        var selected = assignments.Values.ToArray();
        calculatingSplit = true;
        RenderSplitPreview();
        try
        {
            var preview = await Task.Run(() => PartialRoutePreview.Calculate(snapshot, choice.Line, selected));
            if (revision == comparisonRevision && ReferenceEquals(snapshot, report) &&
                DroppedRangesList.SelectedItems is [DroppedBindingRow current] && ReferenceEquals(choice, current))
                partialPreview = preview;
        }
        finally
        {
            calculatingSplit = false;
            RenderSplitPreview();
            UpdateComparisonAction();
        }
    }

    private void RenderSplitPreview()
    {
        PreviewSplit.IsVisible = DroppedRangesList.SelectedItems is [DroppedBindingRow { Partial: true }];
        PreviewSplit.IsEnabled = !calculatingSplit;
        PreviewSplit.Content = T(calculatingSplit ? "CoverageWorking" : "PreviewSplit");
        StageSplit.IsVisible = partialPreview is { Issue: null };
        StageSplit.Content = T("StageSplit");
        SplitResults.IsVisible = partialPreview != null;
        if (partialPreview is not { } preview) { SplitResults.ItemsSource = null; return; }
        var source = preview.Source;
        var lines = new List<string> { $"#{source.Line} · {source.Network} · {source.Parameters}" };
        if (preview.Issue is { } issue) lines.Add(T("SplitIssue" + issue));
        else
        {
            foreach (var part in preview.Parts)
                lines.Add(part.Owners.Length == 0 ? string.Format(culture, T("SplitRelease"), part.Network) :
                    $"{part.Network} · {preview.ParametersFor(part)}");
        }
        foreach (var rule in preview.Related)
            lines.Add(string.Format(culture, T("SplitExisting"), rule.Line, rule.Network, rule.Parameters));
        SplitResults.ItemsSource = lines;
    }

    private void UpdateComparisonAction()
    {
        var selected = ComparisonResults.SelectedItems;
        bool editable = VisiblePlan is { HasExclusivePlan: false } && !comparingProfiles && !Observing && !recoveryPending &&
            !openingFile && connectionCancellation == null && applyCancellation == null &&
            (fileCommentPlan != null || connected && session != null);
        StageSplit.IsEnabled = editable && !calculatingSplit && partialPreview is { Issue: null } preview &&
            ReferenceEquals(VisiblePlan?.Report, report) && DroppedRangesList.SelectedItems is [DroppedBindingRow choice] &&
            choice.Line == preview.Source.Line;
        StageDroppedBindings.IsEnabled = editable && DroppedRangesList.SelectedItems is { Count: > 0 } bindings &&
            bindings.Cast<DroppedBindingRow>().All(row => row.Selectable);
        StageComparisonRanges.IsEnabled = editable && selected is { Count: > 0 } && selected.Cast<ComparisonRangeRow>().All(row => row.Selectable);
    }

    private void StageComparisonSelection()
    {
        UpdateComparisonAction();
        if (!StageComparisonRanges.IsEnabled || VisiblePlan is not { } plan || !ReferenceEquals(plan.Report, report)) return;
        var networks = ComparisonResults.SelectedItems!.Cast<ComparisonRangeRow>().Select(r => r.Network).ToArray();
        var result = plan.StageProfileRanges(assignments.Values.ToArray(), networks);
        comparisonConflict = result.Conflict;
        if (result.Added > 0)
        {
            ComparisonResults.SelectedItems!.Clear();
            OpenDraft();
        }
        else RenderProfileComparison();
    }

    private DroppedBindingRow[] DescribeDroppedBindings()
    {
        var parts = from range in droppedRanges
                    from source in range.Sources
                    let address = System.Net.IPNetwork.Parse(range.Network).BaseAddress
                    from owner in ServiceOwnership.OwnersAt(source, address).Intersect(range.DroppedOwners)
                    group range by (Source: source, Owner: owner);
        return parts.Select(binding =>
        {
            var (source, owner) = binding.Key;
            var profile = assignments[owner].Profile;
            // Предпросмотр разделения рассчитан на общее владение всей исходной сетью.
            bool partial = !ServiceOwnership.IsSplit(source.Fields.Comment) &&
                profile.CoveredAddresses(System.Net.IPNetwork.Parse(source.Network)) > 0;
            bool selectable = VisiblePlan?.CanDropBinding(source.Line, profile) == true;
            var detail = binding.Select(range => range.Network + " · " +
                (range.RetainedOwners.Count == 0 ? T("NoRetainedOwners") :
                    string.Format(culture, T("RetainedOwners"), string.Join(", ", range.RetainedOwners))) +
                (range.Requested.Count == 0 ? "" : "\n" + string.Format(culture, T("RequestedBindings"),
                    string.Join(", ", range.Requested.Select(a => $"{a.Name} → {a.Exit}")))));
            var description = $"#{source.Line} · {source.Network} · {source.Parameters}\n" +
                string.Format(culture, T("DroppedOwners"), owner) + "\n" +
                (partial ? T("PartialBindingPreview") + "\n" : "") + string.Join("\n", detail);
            return new DroppedBindingRow(source.Line, owner, description, selectable, partial);
        }).ToArray();
    }

    private void RenderProfileComparison()
    {
        ComparisonEditor.IsVisible = ServiceReport != null &&
            (catalogProfiles.Count > 0 || customProfiles.Count > 0 || boundServices.Count > 0 || assignments.Count > 0);
        ComparisonEditor.Header = T("ProfileComparison");
        ComparisonHint.Text = T("ProfileComparisonHint");
        AddComparisonProfile.Content = T("AssignForComparison");
        AddComparisonProfile.IsEnabled = ComparisonProfile != null && ServiceExit.SelectedItem != null && serviceRead == null;
        RemoveComparisonProfile.Content = T("RemoveFromComparison");
        RemoveComparisonProfile.IsEnabled = ComparisonProfiles.SelectedItem is AssignedProfile;
        RunProfileComparison.Content = T(comparingProfiles ? "CoverageWorking" : "RunProfileComparison");
        RunProfileComparison.IsEnabled = !comparingProfiles && assignments.Count > 0;
        if (!ReferenceEquals(profileDifferences, displayedDifferences) || culture.Name != comparisonLanguage)
        {
            displayedDifferences = profileDifferences;
            comparisonLanguage = culture.Name;
            DroppedRangesHeading.IsVisible = DroppedRangesList.IsVisible = droppedRanges.Count > 0;
            DroppedRangesHeading.Text = T("DroppedRangesHeading");
            DroppedRangesList.ItemsSource = DescribeDroppedBindings();
            var pending = VisiblePlan?.Changes.SelectMany(c => c.Steps()).Where(c => c.IsAddition).Select(c => c.Route.Network).ToHashSet() ?? [];
            ComparisonResults.ItemsSource = profileDifferences?.Select(row => new ComparisonRangeRow(row.Network,
                (pending.Contains(row.Network) ? T("Planned") + " · " : "") + $"{row.Network} · {T("Difference" + row.Difference)}\n" +
                string.Join(", ", row.Desired.Select(p => $"{p.Name} → {p.Exit}")) +
                (row.Saved.Count == 0 ? "" : "\n" + string.Join("\n", row.Saved.Select(r =>
                    $"#{r.Line} · {r.Network} · {r.Parameters}"))), row.NeedsDedicatedRoute && !pending.Contains(row.Network))).ToArray();
        }
        RenderSplitPreview();
        StageDroppedBindings.IsVisible = droppedRanges.Count > 0;
        StageDroppedBindings.Content = T("StageDroppedBindings");
        StageComparisonRanges.Content = T("StageComparisonRanges");
        StageComparisonRanges.IsVisible = profileDifferences != null;
        ComparisonStageMessage.IsVisible = comparisonConflict != null;
        ComparisonStageMessage.Text = comparisonConflict == null ? "" : string.Format(culture, T("ServiceConflict"), comparisonConflict);
        UpdateComparisonAction();
    }
}
