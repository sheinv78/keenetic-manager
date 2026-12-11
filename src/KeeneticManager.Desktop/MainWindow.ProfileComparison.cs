using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public sealed record ComparisonRangeRow(string Network, string Description, bool Selectable);

public partial class MainWindow
{
    private readonly Dictionary<string, AssignedProfile> assignments = new(StringComparer.Ordinal);
    private string[] fileComparisonExits = [];
    private int comparisonRevision;
    private bool comparingProfiles;
    private IReadOnlyList<ProfileRange>? profileDifferences;
    private IReadOnlyList<ProfileRange>? displayedDifferences;
    private string? comparisonLanguage;

    private string? comparisonConflict;

    private void InitializeProfileComparison()
    {
        ComparisonResults.SelectionChanged += (_, _) => UpdateComparisonAction();
        StageComparisonRanges.Click += (_, _) => StageComparisonSelection();
        AddComparisonProfile.Click += (_, _) =>
        {
            if (serviceProfile == null || ServiceExit.SelectedItem is not string exit || report == null) return;
            assignments[serviceProfile.Name] = new(serviceProfile, exit);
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
            var rows = await Task.Run(() => ProfileRouteComparison.Compare(snapshot, selected));
            if (revision == comparisonRevision && ReferenceEquals(report, snapshot)) profileDifferences = rows;
        }
        finally
        {
            comparingProfiles = false;
            RenderProfileComparison();
        }
    }

    private void UpdateComparisonAction()
    {
        var selected = ComparisonResults.SelectedItems;
        StageComparisonRanges.IsEnabled = VisiblePlan is { Import: null } && !comparingProfiles &&
            !openingFile && connectionCancellation == null && applyCancellation == null &&
            (fileCommentPlan != null || connected && session != null) &&
            selected is { Count: > 0 } && selected.Cast<ComparisonRangeRow>().All(row => row.Selectable);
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

    private void RenderProfileComparison()
    {
        ComparisonEditor.IsVisible = report != null;
        ComparisonEditor.Header = T("ProfileComparison");
        ComparisonHint.Text = T("ProfileComparisonHint");
        AddComparisonProfile.Content = T("AssignForComparison");
        AddComparisonProfile.IsEnabled = serviceProfile != null && ServiceExit.SelectedItem != null && serviceRead == null;
        RemoveComparisonProfile.Content = T("RemoveFromComparison");
        RemoveComparisonProfile.IsEnabled = ComparisonProfiles.SelectedItem is AssignedProfile;
        RunProfileComparison.Content = T(comparingProfiles ? "CoverageWorking" : "RunProfileComparison");
        RunProfileComparison.IsEnabled = !comparingProfiles && assignments.Count > 0;
        if (!ReferenceEquals(profileDifferences, displayedDifferences) || culture.Name != comparisonLanguage)
        {
            displayedDifferences = profileDifferences;
            comparisonLanguage = culture.Name;
            var pending = VisiblePlan?.Changes.Where(c => c.IsAddition).Select(c => c.Route.Network).ToHashSet() ?? [];
            ComparisonResults.ItemsSource = profileDifferences?.Select(row => new ComparisonRangeRow(row.Network,
                (pending.Contains(row.Network) ? T("Planned") + " · " : "") + $"{row.Network} · {T("Difference" + row.Difference)}\n" +
                string.Join(", ", row.Desired.Select(p => $"{p.Name} → {p.Exit}")) +
                (row.Saved.Count == 0 ? "" : "\n" + string.Join("\n", row.Saved.Select(r =>
                    $"#{r.Line} · {r.Network} · {r.Parameters}"))), row.NeedsDedicatedRoute && !pending.Contains(row.Network))).ToArray();
        }
        StageComparisonRanges.Content = T("StageComparisonRanges");
        StageComparisonRanges.IsVisible = profileDifferences != null;
        ComparisonStageMessage.IsVisible = comparisonConflict != null;
        ComparisonStageMessage.Text = comparisonConflict == null ? "" : string.Format(culture, T("ServiceConflict"), comparisonConflict);
        UpdateComparisonAction();
    }
}
