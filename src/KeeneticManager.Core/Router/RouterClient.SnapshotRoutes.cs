using System.Net;
using System.Net.Sockets;

namespace KeeneticManager.Core.Router;

[Flags]
internal enum SnapshotRouteChanges
{
    None = 0, SavedOnly = 1, RunningOnly = 2, Copies = 4, Exit = 8, Options = 16,
    Comment = 32, Format = 64, Multiple = 128
}

public sealed partial class RouterClient
{
    internal sealed partial class ConfigurationState
    {
        private Dictionary<string, string?>? gatewayAliases;

        // В startup-config встречается "ip route default <IPv4> <rename>", в RCI —
        // тот же шлюз и системное имя. Не переписываем команды, снимки или отпечатки.
        private (string Network, string Parameters) RouteKey((string Network, string Parameters) key)
        {
            if (key.Network != "0.0.0.0/0") return key;
            var tail = key.Parameters;
            int space = tail.IndexOf(' ');
            if (space <= 0 || !IPAddress.TryParse(tail.AsSpan(0, space), out var gateway) ||
                gateway.AddressFamily != AddressFamily.InterNetwork || gateway.ToString() != tail[..space])
                return key;
            var name = tail[(space + 1)..];
            static bool InterfaceName(string value) =>
                RouteDraft.IsInterface(value) && value is not ("auto" or "reject" or "metric");
            if (!InterfaceName(name)) return key;
            gatewayAliases ??= ReadAliases(other);
            if (gatewayAliases.GetValueOrDefault(name) is not { } id || !InterfaceName(id)) return key;
            var header = "interface " + id;
            if (other.Count(line => line == header) != 1) return key;
            return (key.Network, tail[..(space + 1)] + id);
        }

        private Dictionary<(string Network, string Parameters), int> ComparableRoutes()
        {
            Dictionary<(string Network, string Parameters), int>? resolved = null;
            foreach (var (key, count) in routes)
            {
                var canonical = RouteKey(key);
                if (canonical == key) continue;
                resolved ??= new(routes);
                resolved.Remove(key);
                resolved[canonical] = resolved.GetValueOrDefault(canonical) + count;
            }
            return resolved ?? routes;
        }

        private bool SameRoutes(ConfigurationState actual)
        {
            static bool Equal(Dictionary<(string, string), int> a, Dictionary<(string, string), int> b) =>
                a.Count == b.Count && a.All(pair => b.GetValueOrDefault(pair.Key) == pair.Value);
            if (Equal(routes, actual.routes)) return true;
            return Equal(ComparableRoutes(), actual.ComparableRoutes());
        }

        private SnapshotGroup? DescribeRoutes(ConfigurationState actual, RouteReport saved, RouteReport running)
        {
            var left = ComparableRoutes();
            var right = actual.ComparableRoutes();
            // Сначала вычитаем точные совпадения, включая повторы. Оставшиеся строки
            // сохраняют номера из исходного файла даже после отдельного разбора DNS.
            static List<StaticRoute> Unmatched(ConfigurationState state, RouteReport report,
                Dictionary<(string Network, string Parameters), int> opposite)
            {
                var remaining = new Dictionary<(string, string), int>(opposite);
                var result = new List<StaticRoute>();
                foreach (var route in report.Routes)
                {
                    var key = state.RouteKey((route.Network, route.Parameters));
                    if (remaining.GetValueOrDefault(key) > 0) remaining[key]--;
                    else result.Add(route);
                }
                return result;
            }
            var a = Unmatched(this, saved, right);
            var b = Unmatched(actual, running, left);
            if (a.Count == 0 && b.Count == 0) return null;

            var changes = SnapshotRouteChanges.None;
            var oldRoutes = a.ToLookup(r => r.Network);
            var newRoutes = b.ToLookup(r => r.Network);
            foreach (var network in oldRoutes.Select(g => g.Key).Union(newRoutes.Select(g => g.Key)))
            {
                var old = oldRoutes[network];
                var now = newRoutes[network];
                if (!old.Any() || !now.Any())
                {
                    foreach (var route in old)
                        changes |= right.ContainsKey(RouteKey((network, route.Parameters))) ?
                            SnapshotRouteChanges.Copies : SnapshotRouteChanges.SavedOnly;
                    foreach (var route in now)
                        changes |= left.ContainsKey(actual.RouteKey((network, route.Parameters))) ?
                            SnapshotRouteChanges.Copies : SnapshotRouteChanges.RunningOnly;
                }
                else if (old.Count() == 1 && now.Count() == 1)
                {
                    var from = old.Single().Fields;
                    var to = now.Single().Fields;
                    if (from.Exit != to.Exit) changes |= SnapshotRouteChanges.Exit;
                    if (from.Options != to.Options) changes |= SnapshotRouteChanges.Options;
                    if (from.Comment != to.Comment) changes |= SnapshotRouteChanges.Comment;
                    if (from == to) changes |= SnapshotRouteChanges.Format;
                }
                else changes |= SnapshotRouteChanges.Multiple;
            }
            return new("ip route", a.Count, b.Count, a.FirstOrDefault()?.Line, b.FirstOrDefault()?.Line,
                saved.Routes.Count, running.Routes.Count, changes);
        }
    }
}
