using System.Net;

namespace KeeneticManager.Core.Router;

public sealed record ServicePlanResult(int Added, string? Conflict);

public sealed class RouteChange
{
    internal RouteChange(StaticRoute route, string? target, bool isAddition = false,
        string? serviceParameters = null, IReadOnlyDictionary<string, string>? sources = null, IPAddress? probeHost = null, string? comment = null,
        IReadOnlyList<RouteChange>? splitAdditions = null)
    {
        Route = route;
        Target = target;
        IsAddition = isAddition;
        ServiceParameters = serviceParameters;
        Sources = sources;
        ProbeHost = probeHost;
        Comment = comment;
        SplitAdditions = splitAdditions ?? [];
    }

    public IReadOnlyList<RouteChange> SplitAdditions { get; }
    public IEnumerable<RouteChange> Steps() => SplitAdditions.Append(this);
    public StaticRoute Route { get; }
    public string? Target { get; }
    public string? Comment { get; }
    public IPAddress? ProbeHost { get; }
    public bool IsAddition { get; }
    internal string? ServiceParameters { get; }
    public IReadOnlyDictionary<string, string>? Sources { get; }
    public string? CatalogFingerprint => Sources?.Values.LastOrDefault();
    public string? RemoveCommand => IsAddition ? null : $"no ip route {Route.Network} {Route.Fields.Exit}";
    internal string? Replacement => Target == null ? null : ServiceParameters ?? Target + Route.Parameters[Route.Fields.Exit.Length..];
    public string? AddCommand => Replacement == null ? null : $"ip route {Route.Network} {Replacement}";
}

public sealed partial class RouteDraft
{
    private readonly Dictionary<int, StaticRoute> rows;
    private readonly HashSet<string> ambiguous;
    private readonly HashSet<string> existingNetworks;
    private readonly Dictionary<int, IPNetwork> splitNetworks = [];
    private int nextDraftLine;
    private readonly Dictionary<int, RouteChange> changes = [];

    public RouteDraft(Uri? address, string baseline)
    {
        Address = address;
        Tunnels = WireGuardTunnel.Read(baseline);
        Baseline = baseline;
        Report = RouteReport.Read(new StringReader(baseline));
        rows = Report.Routes.ToDictionary(r => r.Line);
        existingNetworks = Report.Routes.Select(r => r.Network).ToHashSet();
        ambiguous = Report.Routes.GroupBy(r => r.Network).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        Interfaces = baseline.ReplaceLineEndings("\n").Split('\n').Where(l => l.StartsWith("interface ", StringComparison.Ordinal))
            .Select(l => l[10..].Trim()).Where(IsInterface).Distinct().Order().ToArray();
    }

    public Uri? Address { get; }
    public RouteReport Report { get; }
    internal string Baseline { get; }
    public IReadOnlyList<string> Interfaces { get; }
    public IReadOnlyList<WireGuardTunnel> Tunnels { get; }
    public bool IsLocalAddress(IPAddress address)
    {
        if (Address?.Host == address.ToString()) return true;
        using var reader = new StringReader(Baseline);
        while (reader.ReadLine() is { } line)
        {
            var command = line.TrimStart();
            if (!command.StartsWith("ip address ", StringComparison.Ordinal)) continue;
            var value = command[11..].TrimStart().Split(' ', '/', '\t')[0];
            if (IPAddress.TryParse(value, out var local) && local.Equals(address)) return true;
        }
        return false;
    }
    public IReadOnlyCollection<RouteChange> Changes => changes.Values;
    public WireGuardImport? Import { get; private set; }
    public int PlanCount => changes.Count + (Import == null ? 0 : 1);
    public void Undo(int line)
    {
        if (line == 0) Import = null;
        else
        {
            changes.Remove(line);
            splitNetworks.Remove(line);
        }
    }

    private static bool Overlaps(IPNetwork first, IPNetwork second) =>
        first.Contains(second.BaseAddress) || second.Contains(first.BaseAddress);

    private bool OverlapsSplit(string cidr)
    {
        if (splitNetworks.Count == 0) return false;
        var network = IPNetwork.Parse(cidr);
        return splitNetworks.Values.Any(split => Overlaps(split, network));
    }

    public string? StageWireGuardFile(string text, bool enable)
    {
        if (PlanCount > 0) return "WgSeparate";
        int index = 0;
        while (Interfaces.Contains($"Wireguard{index}", StringComparer.OrdinalIgnoreCase)) index++;
        var profile = WireGuardImport.Parse(text, $"Wireguard{index}", enable);
        if (enable && HasTunnelAddressConflict(profile)) return "WgAddressConflict";
        Import = profile;
        return null;
    }

    private bool HasTunnelAddressConflict(WireGuardImport profile)
    {
        var parts = profile.Address.Split('/');
        var subnet = new IPNetwork(IPAddress.Parse(parts[0]), int.Parse(parts[1]));
        if (IPAddress.TryParse(Address?.Host, out var router) && subnet.Contains(router) ||
            IPAddress.TryParse(profile.Endpoint.Split(':')[0], out var endpoint) && subnet.Contains(endpoint)) return true;
        using var reader = new StringReader(Baseline);
        while (reader.ReadLine() is { } line)
        {
            var command = line.TrimStart();
            if (!command.StartsWith("ip address ", StringComparison.Ordinal)) continue;
            var tokens = command[11..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || !IPAddress.TryParse(tokens[0].Split('/')[0], out var ip) ||
                ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
            if (subnet.Contains(ip)) return true;
            if (IPNetwork.TryParse(tokens[0], out var existing) && tokens[0].Contains('/') && existing.Contains(subnet.BaseAddress)) return true;
            if (tokens.Length > 1 && IPAddress.TryParse(tokens[1], out var mask) && mask.AddressFamily == ip.AddressFamily)
            {
                var prefix = System.Numerics.BitOperations.PopCount(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(mask.GetAddressBytes()));
                if (new IPNetwork(ip, prefix).Contains(subnet.BaseAddress)) return true;
            }
        }
        return false;
    }


    public IReadOnlyList<StaticRoute> TunnelRoutes(string source, bool includeManual) => Report.Routes.Where(r =>
        r.Fields.Exit == source && r.Network != "0.0.0.0/0" && (includeManual || Owners(r).Length > 0)).ToArray();

    public (int Count, string? Issue, string? Network) StageTunnelTransfer(string source, string target, bool includeManual, IPAddress probeHost)
    {
        if (Import != null) return (0, "WgSeparate", null);
        var tunnel = Tunnels.SingleOrDefault(t => t.Name == target);
        if (source == target || tunnel == null || !Tunnels.Any(t => t.Name == source)) return (0, "VpnSelect", null);
        if (probeHost.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || IPAddress.IsLoopback(probeHost) ||
            probeHost.GetAddressBytes()[0] is 0 or >= 224 || IsLocalAddress(probeHost) || !tunnel.Covers(new IPNetwork(probeHost, 32)))
            return (0, "VpnInvalidHost", null);
        var selected = TunnelRoutes(source, includeManual);
        if (selected.Count == 0) return (0, "VpnNoRoutes", null);
        var protectedAddresses = Tunnels.Where(t => t.Name == source || t == tunnel).SelectMany(t => t.Endpoints).ToList();
        if (IPAddress.TryParse(Address?.Host, out var router)) protectedAddresses.Add(router);
        foreach (var route in selected)
        {
            var network = IPNetwork.Parse(route.Network);
            if (protectedAddresses.Any(network.Contains)) return (0, "VpnProtected", route.Network);
            if (!tunnel.Covers(network)) return (0, "VpnCoverage", route.Network);
            if (changes.ContainsKey(route.Line) || !CanStage(route, target)) return (0, "VpnConflict", route.Network);
        }
        foreach (var route in selected)
            changes.Add(route.Line, new RouteChange(route, target, probeHost: probeHost));
        return (selected.Count, null, null);
    }

    public bool StageAddition(string destination, string target)
    {
        destination = destination.Trim();
        if (Import != null || !Interfaces.Contains(target) || destination.Length == 0 || destination.Any(char.IsWhiteSpace))
            return false;
        var parsed = RouteReport.Read(new StringReader($"ip route {destination} {target}")).Routes.SingleOrDefault();
        if (parsed == null || OverlapsSplit(parsed.Network) || existingNetworks.Contains(parsed.Network) || changes.Values.Any(c => c.Route.Network == parsed.Network))
            return false;
        var row = parsed with { Line = --nextDraftLine };
        changes[row.Line] = new RouteChange(row, target, isAddition: true);
        return true;
    }

    public bool CanStageComment(int line)
    {
        if (Import != null || changes.ContainsKey(line) || !rows.TryGetValue(line, out var route) ||
            OverlapsSplit(route.Network) || ambiguous.Contains(route.Network) || route.Network == "0.0.0.0/0" ||
            route.Fields.Comment.Length != 0) return false;
        if (Address == null ? !IsInterface(route.Fields.Exit) : !Interfaces.Contains(route.Fields.Exit)) return false;
        // Recreate only understood interface routes, preserving their original option text.
        var options = route.Fields.Options.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < options.Length; i++)
        {
            if (options[i] is "auto" or "reject") continue;
            if (options[i] != "metric" || ++i >= options.Length ||
                !uint.TryParse(options[i], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out _)) return false;
        }
        return true;
    }

    public bool StageMatchedComment(int line, ServiceProfile profile)
    {
        if (!CanStageComment(line) || !ServiceProfile.Catalog.Contains(profile.Name)) return false;
        var route = rows[line];
        var network = IPNetwork.Parse(route.Network);
        ulong total = 1UL << (32 - network.PrefixLength);
        ulong covered = profile.CoveredAddresses(network);
        if (covered == 0) return false;
        string label = covered == total ? profile.Name :
            FormattableString.Invariant($"{profile.Name} ({covered}/{total})");
        changes.Add(line, new RouteChange(route, route.Fields.Exit,
            serviceParameters: route.Parameters.TrimEnd('!').TrimEnd() + " !" + label, comment: label));
        return true;
    }

    public static bool IsInterface(string value) => value.Length > 0 && char.IsAsciiLetter(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    public bool Stage(IReadOnlyCollection<StaticRoute> selected, string? target)
    {
        if (Import != null || selected.Count == 0 || target != null && !Interfaces.Contains(target))
            return false;
        if (!selected.All(route => CanStage(route, target))) return false;
        foreach (var route in selected)
            changes[route.Line] = new RouteChange(route, target);
        return true;
    }

    private bool CanStage(StaticRoute route, string? target) =>
        rows.TryGetValue(route.Line, out var original) && original == route && !OverlapsSplit(route.Network) && !ambiguous.Contains(route.Network) &&
        Interfaces.Contains(route.Fields.Exit) && target != route.Fields.Exit &&
        (target == null || route.Fields.Options is "" or "auto" or "auto reject" &&
            route.Parameters.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '!' or '+' or ':'));
}
