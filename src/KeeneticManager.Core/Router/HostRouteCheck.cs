using System.Net;
using System.Net.Sockets;

namespace KeeneticManager.Core.Router;

internal sealed record HostDestination(string Name, IPAddress? Address)
{
    internal static HostDestination? Parse(string input)
    {
        var host = input.Trim();
        if (host.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(host, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                uri.UserInfo.Length != 0 || host.Contains('\\') || host.Any(char.IsControl)) return null;
            host = uri.Host;
        }
        if (IPAddress.TryParse(host, out var ip))
            return ip.AddressFamily == AddressFamily.InterNetwork && host == ip.ToString() ? new(host, ip) : null;
        try { return new(CustomServiceSnapshot.Normalize(host), null); }
        catch (InvalidDataException) { return null; }
    }

    internal async Task<IPAddress[]> ResolveAsync(Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        CancellationToken token)
    {
        if (Address != null) return [Address];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var answer = await resolve(Name, deadline.Token);
            return answer.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork).Distinct().ToArray();
        }
        catch (SocketException) { return []; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return []; }
    }
}

internal sealed record HostDnsMatch(DnsRouteList List, string Entry, string? Exclusion, bool Cached = false);

internal sealed record HostPath(IPAddress Address, string Exit, ActiveRoute[] Routes, StaticRoute[] Saved, HostDnsMatch[] Dns)
{
    internal static string Resolve(ActiveRoute[] routes) => routes.Length == 0 ? "" :
        ServicePathIndex.Resolve(routes.TakeWhile(route => route.Network == routes[0].Network));

    internal string Without(string network) => Resolve(Routes.Where(route => route.Network != network).ToArray());
}

internal sealed record HostRouteCheck(string Host, HostDnsMatch[] Domains, HostPath[] Paths)
{
    internal static HostRouteCheck Build(HostDestination target, IPAddress[] addresses, RouteReport snapshot,
        DnsRouteTable? lists, IReadOnlyList<ActiveRoute> active, IReadOnlyDictionary<string, DnsListStatus>? cache)
    {
        var groups = lists?.Lists.ToArray() ?? [];
        string[] names = target.Address == null ? ServiceDnsIndex.Suffixes(target.Name).ToArray() : [];
        var domains = new List<HostDnsMatch>();
        foreach (var list in groups)
            if (names.FirstOrDefault(list.Includes.Contains) is { } entry)
                domains.Add(new(list, entry, names.FirstOrDefault(list.Excludes.Contains)));

        // Разбираем сеть один раз для всех адресов в ответе DNS.
        var routes = active.Select(route => (Route: route, Net: IPNetwork.Parse(route.Network))).ToArray();
        var saved = snapshot.Routes.Select(route => (Route: route, Net: IPNetwork.Parse(route.Network))).ToArray();
        HostPath Find(IPAddress ip)
        {
            var rows = routes.Where(row => row.Net.Contains(ip)).OrderByDescending(row => row.Net.PrefixLength)
                .ThenBy(row => row.Route.Metric).Select(row => row.Route).ToArray();
            var exit = HostPath.Resolve(rows);
            var rules = saved.Where(row => row.Net.Contains(ip)).OrderByDescending(row => row.Net.PrefixLength)
                .Select(row => row.Route).ToArray();
            var dns = new List<HostDnsMatch>();
            var address = ip.ToString();
            bool Covers(string text) => DnsRouteMove.TryNetwork(text, out var network) && network.Contains(ip);
            foreach (var list in groups)
            {
                var exclusion = list.Excludes.FirstOrDefault(Covers);
                foreach (var entry in list.Includes.Where(Covers)) dns.Add(new(list, entry, exclusion));
                // Один IP бывает в кэше другого домена. Это подсказка, а не доказательство выбора выхода.
                if (cache?.GetValueOrDefault(list.Id) is not { } status) continue;
                foreach (var item in status.Entries)
                    if (item.IPv4.Contains(address))
                        dns.Add(new(list, item.Domain, exclusion, true));
            }
            return new(ip, exit, rows, rules, dns.ToArray());
        }
        return new(target.Name, domains.ToArray(), addresses.Select(Find).ToArray());
    }
}
