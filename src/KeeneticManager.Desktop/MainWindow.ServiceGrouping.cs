using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private const int GroupByService = 3;
    private CancellationTokenSource? groupingRead;
    private RouteReport? groupedReport;
    private RockBlackCatalog? groupedCatalog;
    private Dictionary<string, IReadOnlyList<ServiceMatch>> matchesByNetwork = [];

    private async void UpdateServiceGrouping()
    {
        bool visible = RouteGroup.SelectedIndex == GroupByService && report != null;
        ServiceGroupingHint.IsVisible = visible;
        if (!visible || catalog == null || report == null)
        {
            ServiceGroupingHint.Text = T("GroupCatalogHint");
            ServiceGroupingHint.IsVisible = visible && !CatalogNotice.IsVisible;
            return;
        }
        if (groupedReport == report && groupedCatalog == catalog)
        {
            ServiceGroupingHint.Text = groupingRead != null ? T("ServiceLoading") : T("GroupMatchHint");
            return;
        }
        groupingRead?.Cancel();
        using var request = new CancellationTokenSource();
        groupingRead = request;
        matchesByNetwork.Clear();
        var snapshot = groupedReport = report;
        var source = groupedCatalog = catalog;
        ServiceGroupingHint.Text = T("ServiceLoading");
        try
        {
            var index = await Task.Run(() =>
            {
                var results = new Dictionary<string, IReadOnlyList<ServiceMatch>>();
                foreach (var row in snapshot.Routes)
                {
                    request.Token.ThrowIfCancellationRequested();
                    if (row.Network != "0.0.0.0/0" && !results.ContainsKey(row.Network))
                        results.Add(row.Network, source.Match(row.Network));
                }
                return results;
            }, request.Token);
            if (!request.IsCancellationRequested) matchesByNetwork = index;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (groupingRead == request)
            {
                groupingRead = null;
                if (!request.IsCancellationRequested && RouteGroup.SelectedIndex == GroupByService) RefreshRows();
            }
        }
    }

    private System.Net.IPAddress? ServiceAddress()
    {
        var value = Search.Text?.Trim();
        return RouteGroup.SelectedIndex == GroupByService && System.Net.IPAddress.TryParse(value, out var address) &&
            address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && address.ToString() == value ? address : null;
    }

    private IEnumerable<string> ServiceGroups(StaticRoute route)
    {
        var owners = ServiceAddress() is { } address
            ? ServiceOwnership.OwnersAt(route, address) : RouteDraft.Owners(route);
        foreach (var owner in owners.Distinct())
        {
            var label = ServiceProfile.IsCatalogId(owner) ? ServiceProfile.DisplayLabel(owner) + " · RockBlack" : owner;
            yield return string.Format(culture, T("OwnerGroup"), label);
        }
        if (owners.Length != 0) yield break;
        if (route.Network == "0.0.0.0/0")
        {
            yield return T("ActiveDefault");
            yield break;
        }
        if (!matchesByNetwork.TryGetValue(route.Network, out var matches) || matches.Count == 0)
        {
            var label = route.Fields.DisplayComment;
            yield return !ServiceOwnership.IsManaged(route.Fields.Comment) && !label.All(char.IsAsciiDigit)
                ? $"{T("ActiveLabel")} · {label}" : T("NoOwner");
            yield break;
        }
        var filter = ServiceAddress();
        bool any = false;
        foreach (var match in matches)
        {
            if (filter != null && !match.Networks.Any(network => network.Contains(filter))) continue;
            any = true;
            yield return string.Format(culture, T(match.Kind == CoverageKind.PartialCoverage ? "PartialGroup" : "SuggestedGroup"), match.Name);
        }
        if (!any) yield return T("NoOwner");
    }
}
