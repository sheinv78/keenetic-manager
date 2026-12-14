using System.Net;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public sealed record ActiveRouteRow(ActiveRoute Route, string Purpose, string Source, string Details)
{
    public string? ServiceSummary { get; private init; }
    public bool Shared => ServiceSummary != null;
    public string? Hint => Shared ? null : Details;

    private readonly record struct CatalogHits(string Full, int FullCount, string Partial, int PartialCount);

    public bool Matches(string term) =>
        Route.Network.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        RouterText.MatchesSearch(Route.Exit, term) || RouterText.MatchesSearch(Route.Gateway, term) ||
        Purpose.Contains(term, StringComparison.OrdinalIgnoreCase) || Details.Contains(term, StringComparison.OrdinalIgnoreCase);

    internal static ActiveRouteRow[] Build(IReadOnlyList<ActiveRoute> routes, RouteReport report,
        RockBlackCatalog? catalog, Func<string, string> text, CancellationToken token)
    {
        var configured = report.Routes.ToLookup(route => route.Network);
        var cache = new Dictionary<string, CatalogHits>();
        var rows = new ActiveRouteRow[routes.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var route = routes[i];
            var saved = configured[route.Network].Where(rule => SamePath(rule, route)).ToArray();
            var notes = new List<string>();
            var purpose = "";
            var serviceCount = 0;
            var source = "—";
            if (route.Network == "0.0.0.0/0")
            {
                purpose = text("ActiveDefault");
                notes.Add(text("ActiveDefaultHint"));
            }
            // A repeated prefix can point at several exits or have competing rules on one exit.
            if (saved.Length == 1)
            {
                var rule = saved[0];
                var owners = ServiceOwnership.Read(rule);
                var comment = rule.Fields.DisplayComment;
                if (owners.Count > 0)
                {
                    var names = owners.Select(part => ServiceProfile.DisplayLabel(part.Owner)).Distinct().ToArray();
                    purpose = string.Join(", ", names);
                    serviceCount = names.Length;
                    source = text("ActiveBinding");
                    notes.AddRange(owners.Select(part => $"{source} · {ServiceProfile.DisplayLabel(part.Owner)} · {part.Network}"));
                }
                else if (comment.Length > 0 && !ServiceOwnership.IsManaged(rule.Fields.Comment))
                {
                    notes.Add($"{text("Comment")} · {comment}");
                    if (purpose.Length == 0 && !comment.All(char.IsAsciiDigit))
                    {
                        purpose = comment;
                        source = text("ActiveLabel");
                    }
                }
            }
            else if (saved.Length > 1) notes.Add(text("ActiveAmbiguous"));

            if (catalog != null && route.Network != "0.0.0.0/0")
            {
                if (!cache.TryGetValue(route.Network, out var hits))
                {
                    hits = MatchCatalog(catalog, IPNetwork.Parse(route.Network));
                    cache.Add(route.Network, hits);
                }
                if (hits.Full.Length > 0) notes.Add($"RockBlack · {hits.Full}");
                if (hits.Partial.Length > 0) notes.Add($"{text("ActivePartial")} · {hits.Partial}");
                if (purpose.Length == 0 && (hits.Full.Length > 0 || hits.Partial.Length > 0))
                {
                    (purpose, serviceCount, source) = hits.FullCount > 0
                        ? (hits.Full, hits.FullCount, "RockBlack")
                        : (hits.Partial, hits.PartialCount, text("ActivePartial"));
                }
            }
            if (purpose.Length == 0)
            {
                purpose = text("ActiveUnknown");
                notes.Add(text(catalog == null ? "ActiveNoCatalog" : "ActiveNoMatch"));
            }
            rows[i] = new(route, purpose, source, string.Join(Environment.NewLine, notes))
            {
                ServiceSummary = serviceCount > 1 ? $"{text("Services")} · {serviceCount}" : null
            };
        }
        return rows;
    }

    private static bool SamePath(StaticRoute rule, ActiveRoute route)
    {
        var exit = rule.Fields.Exit;
        var space = exit.IndexOf(' ');
        if (space >= 0)
            return exit[..space] == route.Gateway && exit[(space + 1)..] == route.Exit;
        return exit.Length > 0 && exit == (IPAddress.TryParse(exit, out _) ? route.Gateway : route.Exit);
    }

    private static CatalogHits MatchCatalog(RockBlackCatalog catalog, IPNetwork network)
    {
        var full = new List<string>();
        var partial = new List<string>();
        ulong size = 1UL << (32 - network.PrefixLength);
        foreach (var profile in catalog.Profiles)
        {
            ulong count = profile.CoveredAddresses(network);
            if (count == size) full.Add(profile.DisplayName);
            else if (count > 0) partial.Add(profile.DisplayName);
        }
        return new(string.Join(", ", full), full.Count, string.Join(", ", partial), partial.Count);
    }
}
