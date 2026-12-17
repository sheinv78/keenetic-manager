using Avalonia.Controls;
using Avalonia.Interactivity;
using KeeneticManager.Core;

namespace KeeneticManager.Desktop;

public sealed record RouteAnalysisRow(int Line, string Command, string Network, string Policy, string Exit,
    string Metric, string Finding, string RelatedLine, string Matches = "",
    IReadOnlyList<RouteCommentChoice>? Choices = null, string? LookupCaption = null,
    string? RegistryText = null, string? DuplicateCaption = null)
{
    public bool CanPreviewDuplicate => DuplicateCaption != null;
    public bool CanLookup => LookupCaption != null;
    public bool HasRegistryText => RegistryText != null;
}

public sealed record RouteCommentChoice(int Line, ServiceProfile Profile, string Caption);

public partial class MainWindow
{
    private RouteAnalysis? routeAnalysis;
    private string? analysisSource;
    private bool analyzingRoutes;

    private CancellationTokenSource? matchingRequest;
    private Dictionary<string, List<(string Name, ulong Count, ulong Total)>>? matches;
    private bool matchFailed;
    private IReadOnlyDictionary<string, ServiceProfile>? matchedProfiles;

    private readonly Func<System.Net.IPNetwork, CancellationToken, Task<RipeNetworkInfo>> lookupNetwork;
    private readonly Dictionary<string, RipeNetworkInfo> registryResults = [];
    private CancellationTokenSource? registryRequest;
    private string? pendingNetwork, failedNetwork;

    private bool RegistryEligible(RouteAnalysisEntry entry) => !entry.HasComment && matches != null &&
        matches.TryGetValue(entry.Network, out var hits) && hits.Count == 0 &&
        System.Net.IPNetwork.TryParse(entry.Network, out var route) && RipeNetworkInfo.CanQuery(route);

    private async void LookupRegistry(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RouteAnalysisRow row }) await LookupRegistryAsync(row.Line, row.Network);
    }

    internal async Task LookupRegistryAsync(int line, string network)
    {
        var entry = routeAnalysis?.Entries.FirstOrDefault(e => e.Line == line && e.Network == network);
        if (registryRequest != null || matchingRequest != null || entry == null || !RegistryEligible(entry) ||
            registryResults.ContainsKey(network) || !ReferenceEquals(analysisSource, configurationText)) return;
        using var request = new CancellationTokenSource();
        registryRequest = request;
        pendingNetwork = network;
        failedNetwork = null;
        RenderRouteAnalysis();
        try
        {
            var result = await lookupNetwork(System.Net.IPNetwork.Parse(network), request.Token);
            if (!request.IsCancellationRequested) registryResults[network] = result;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or
            System.Text.Json.JsonException or OperationCanceledException)
        {
            if (!request.IsCancellationRequested) failedNetwork = network;
        }
        finally
        {
            registryRequest = null;
            pendingNetwork = null;
            RenderRouteAnalysis();
        }
    }

    private string? RegistryText(string network)
    {
        if (network == pendingNetwork) return T("RegistryLoading");
        if (network == failedNetwork) return T("RegistryFailed");
        if (!registryResults.TryGetValue(network, out var result)) return null;
        var observation = result.Prefix == null ? T("RegistryUnannounced") :
            $"{result.Prefix} · " + (result.Asns.Count == 0 ? T("RegistryNoAsn") :
                string.Join(", ", result.Asns.Select(asn => $"AS{asn}")));
        return $"RIPEstat · {result.Retrieved.ToLocalTime().ToString("g", culture)}\n{result.Address} → {observation}";
    }

    private void InitializeRouteAnalysis()
    {
        MatchRoutes.Click += async (_, _) => await MatchRoutesAsync();
        AnalyzeRoutesButton.Click += async (_, _) => await AnalyzeRoutesAsync();
    }

    internal async Task AnalyzeRoutesAsync()
    {
        var source = configurationText;
        if (source == null || analyzingRoutes) return;
        var revision = navigationRevision;
        analyzingRoutes = true;
        RenderRouteAnalysis();
        try
        {
            await Task.Yield();
            if (revision != navigationRevision || !ReferenceEquals(source, configurationText)) return;
            var result = await Task.Run(() => RouteAnalysis.Read(new StringReader(source)));
            if (revision != navigationRevision || !ReferenceEquals(source, configurationText)) return;
            routeAnalysis = result;
            analysisSource = source;
            RenderRouteAnalysis();
            RouteTabs.SelectedItem = DetailedAnalysisTab;
        }
        finally
        {
            analyzingRoutes = false;
            RenderRouteAnalysis();
        }
    }

    internal async Task MatchRoutesAsync()
    {
        var analysis = routeAnalysis;
        if (analysis == null || matchingRequest != null || catalog == null && updateRequest != null) return;
        using var request = new CancellationTokenSource();
        matchingRequest = request;
        matchFailed = false;
        RenderRouteAnalysis();
        try
        {
            var snapshot = catalog ?? await downloadCatalog(request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (catalog == null) AcceptCatalog(snapshot);
            var profiles = snapshot.Profiles;
            var result = await Task.Run(() =>
            {
                var found = new Dictionary<string, List<(string, ulong, ulong)>>();
                foreach (var prefix in analysis.Entries.Where(e => !e.HasComment).Select(e => e.Network).Distinct())
                {
                    request.Token.ThrowIfCancellationRequested();
                    var network = System.Net.IPNetwork.Parse(prefix);
                    ulong total = 1UL << (32 - network.PrefixLength);
                    var hits = new List<(string, ulong, ulong)>();
                    foreach (var profile in profiles)
                    {
                        ulong count = profile.CoveredAddresses(network);
                        if (count > 0) hits.Add((profile.Name, count, total));
                    }
                    found.Add(prefix, hits);
                }
                return found;
            }, request.Token);
            if (analysis == routeAnalysis && !request.IsCancellationRequested)
            {
                matchedProfiles = profiles.ToDictionary(p => p.Name);
                matches = result;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            if (analysis == routeAnalysis && !request.IsCancellationRequested) matchFailed = true;
        }
        finally
        {
            matchingRequest = null;
            RenderServices();
            RenderRouteAnalysis();
        }
    }

    private string FormatMatches(RouteAnalysisEntry entry)
    {
        if (entry.HasComment || matches == null || !matches.TryGetValue(entry.Network, out var hits)) return "";
        if (hits.Count == 0) return T("NoRockBlackMatch");
        return string.Join(Environment.NewLine, hits.Select(hit => hit.Count == hit.Total
            ? string.Format(culture, T("FullRockBlackMatch"), hit.Name)
            : string.Format(culture, T("PartialRockBlackMatch"), hit.Name, hit.Count, hit.Total)));
    }

    private IReadOnlyList<RouteCommentChoice>? CommentChoices(RouteAnalysisEntry entry)
    {
        if (entry.HasComment || matchingRequest != null || matchedProfiles == null || matches == null ||
            !matches.TryGetValue(entry.Network, out var hits) || hits.Count == 0 ||
            VisiblePlan?.CanStageComment(entry.Line) != true || draft != null && !connected) return null;
        return hits.Select(hit => new RouteCommentChoice(entry.Line, matchedProfiles[hit.Name],
            string.Format(culture, T("StageCommentChoice"), hit.Name))).ToArray();
    }

    private void PreviewDuplicate(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: RouteAnalysisRow row } || routeAnalysis == null ||
            !ReferenceEquals(analysisSource, configurationText) || VisiblePlan == null ||
            openingFile || connectionCancellation != null || applyCancellation != null) return;
        var duplicate = routeAnalysis.Entries.FirstOrDefault(e => e.Line == row.Line && e.Command == row.Command);
        if (duplicate?.Kind != RouteFindingKind.ExactDuplicate || duplicate.RelatedLine is not int firstLine) return;
        var keep = routeAnalysis.Entries.First(e => e.Line == firstLine);
        duplicatePreviews[duplicate.Line] = (keep, duplicate);
        RenderRouteAnalysis();
        OpenDraft();
    }

    private void StageAnalysisComment(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: RouteCommentChoice choice } ||
            matchingRequest != null || applyCancellation != null || connectionCancellation != null || openingFile ||
            !ReferenceEquals(analysisSource, configurationText) || draft != null && (!connected || session == null) ||
            matchedProfiles?.GetValueOrDefault(choice.Profile.Name) != choice.Profile ||
            VisiblePlan?.StageMatchedComment(choice.Line, choice.Profile) != true) return;
        RenderRouteAnalysis();
        OpenDraft();
    }

    private void RenderRouteAnalysis()
    {
        if (routeAnalysis != null && !ReferenceEquals(analysisSource, configurationText))
        {
            registryRequest?.Cancel();
            registryResults.Clear();
            pendingNetwork = failedNetwork = null;
            matchingRequest?.Cancel();
            matches = null;
            matchedProfiles = null;
            matchFailed = false;
            routeAnalysis = null;
            analysisSource = null;
            if (RouteTabs.SelectedItem == DetailedAnalysisTab) RouteTabs.SelectedIndex = 0;
        }
        AnalyzeRoutesButton.Content = T("AnalyzeRoutes");
        AnalyzeRoutesButton.IsEnabled = configurationText != null && !analyzingRoutes;
        MatchRoutes.Content = T(matchingRequest == null ? "MatchRockBlack" : "MatchingRockBlack");
        MatchRoutes.IsEnabled = matchingRequest == null && (catalog != null || updateRequest == null) &&
            routeAnalysis?.Entries.Any(e => !e.HasComment) == true;
        AnalysisMatchesTitle.Text = "RockBlack / RIPEstat";
        DetailedAnalysisTab.Header = T("AnalysisTitle");
        DetailedAnalysisTab.IsVisible = DetailedAnalysisTab.IsEnabled = routeAnalysis != null;
        AnalysisDescription.Text = T("AnalysisDescription");
        AnalysisLineTitle.Text = T("Line");
        AnalysisNetworkTitle.Text = T("Network");
        AnalysisPolicyTitle.Text = T("AnalysisPolicy");
        AnalysisExitTitle.Text = T("Exit");
        AnalysisMetricTitle.Text = T("AnalysisMetric");
        AnalysisFindingTitle.Text = T("AnalysisFinding");
        AnalysisRelatedTitle.Text = T("AnalysisRelated");
        AnalysisCommandTitle.Text = T("AnalysisCommand");
        DetailedAnalysisRows.ItemsSource = routeAnalysis?.Entries.Select(entry => new RouteAnalysisRow(
            entry.Line, entry.Command, entry.Network,
            entry.Policy.Length == 0 ? T("AnalysisGlobal") : entry.Policy,
            entry.Exit, entry.Metric?.ToString(culture) ?? "—", T("Analysis" + entry.Kind),
            entry.RelatedLine?.ToString(culture) ?? "—", FormatMatches(entry), CommentChoices(entry),
            registryRequest == null && matchingRequest == null && !registryResults.ContainsKey(entry.Network) &&
                RegistryEligible(entry) ? string.Format(culture, T("RegistryLookup"), entry.Network.Split('/')[0]) : null,
            entry.HasComment ? null : RegistryText(entry.Network),
            entry.Kind == RouteFindingKind.ExactDuplicate && VisiblePlan != null && !duplicatePreviews.ContainsKey(entry.Line)
                ? T("PreviewDuplicate") : null)).ToArray();
        DetailedAnalysisStatus.Text = matchFailed ? T("MatchRockBlackError") : analyzingRoutes ? T("AnalysisWorking") : routeAnalysis == null ? "" :
            string.Format(culture, T("AnalysisResult"), routeAnalysis.Entries.Count, routeAnalysis.Skipped);
    }
}
