using System.Net;

namespace KeeneticManager.Core.Router;

public sealed record ServicePlanResult(int Added, string? Conflict)
{
    internal string? Issue { get; init; }
    public IReadOnlyList<(string Name, string Exit)>? ConflictingServices { get; init; }
}

// null — все выбранные маршруты за один проход, 1 — одиночные команды.
internal sealed record TunnelTransfer(string Source, string Target, bool RequiresIndependentPath,
    IPAddress? ProbeHost, StaticRoute? TemporaryRoute, int? BatchSize, IReadOnlyList<TunnelDnsChange> Dns,
    TransferProtection Protection = TransferProtection.None, bool ReplaceStartup = false)
{
    internal const int DefaultBatchSize = 32;
    internal const int RemoteBatchSize = 128;
    internal static IReadOnlyList<int> BatchSizes { get; } = [16, DefaultBatchSize, 64, RemoteBatchSize];
    internal bool Batched => BatchSize != 1;
}

internal sealed record TunnelDnsChange(string Id, string Name, DnsRouteBinding Before, DnsRouteBinding After)
{
    internal RouterClient.DnsTransferStep Remove => new(Id, Before, false);
    internal RouterClient.DnsTransferStep Add => new(Id, After, true);
}

public sealed class RouteChange
{
    internal RouteChange(StaticRoute route, string? target, bool isAddition = false,
        string? serviceParameters = null, IReadOnlyDictionary<string, string>? sources = null, string? comment = null,
        IReadOnlyList<RouteChange>? splitAdditions = null)
    {
        Route = route;
        Target = target;
        IsAddition = isAddition;
        ServiceParameters = serviceParameters;
        Sources = sources;
        Comment = comment;
        SplitAdditions = splitAdditions ?? [];
    }

    public IReadOnlyList<RouteChange> SplitAdditions { get; }
    internal IPAddress? ExcludedHost { get; init; }
    internal bool? SetExclusive { get; init; }
    public IEnumerable<RouteChange> Steps() => SplitAdditions.Append(this);
    public StaticRoute Route { get; }
    public string? Target { get; }
    public string? Comment { get; }
    public bool IsAddition { get; }
    internal string? ServiceParameters { get; }
    public IReadOnlyDictionary<string, string>? Sources { get; }
    public string? CatalogFingerprint => Sources?.Values.LastOrDefault();
    public bool IsCommentOnly => SetExclusive == null && Target == Route.Fields.Exit && ServiceParameters != null && Sources == null && !IsAddition;
    public string? RemoveCommand => IsAddition ? null : $"no ip route {Route.Network} {Route.Fields.Exit}";
    public StaticRoute? Result => Replacement is { } value ? new StaticRoute(Route.Line, Route.Network, value, null) : null;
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
    private readonly HashSet<int> internetPriorities;

    public RouteDraft(Uri? address, string baseline) : this(address, baseline, RouteReport.Read(new StringReader(baseline))) { }

    private RouteDraft(Uri? address, string baseline, RouteReport report)
    {
        Address = address;
        SavedBaseline = baseline;
        Tunnels = WireGuardTunnel.Read(baseline);
        Baseline = baseline;
        Report = report;
        rows = Report.Routes.ToDictionary(r => r.Line);
        existingNetworks = Report.Routes.Select(r => r.Network).ToHashSet();
        ambiguous = Report.Routes.GroupBy(r => r.Network).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var exits = ReadInterfaces(baseline, Report);
        internetPriorities = exits.Values.Where(info => info.Priority.HasValue).Select(info => info.Priority!.Value).ToHashSet();
        Interfaces = exits.Keys.Order().ToArray();
        OutboundInterfaces = Interfaces.Where(name => exits[name].IsOutbound).ToArray();
        InterfaceLabels = exits.ToDictionary(pair => pair.Key, pair => pair.Value.Label);
    }

    public IReadOnlyList<string> OutboundInterfaces { get; }
    public IReadOnlyDictionary<string, string> InterfaceLabels { get; }
    public Uri? Address { get; }
    public RouteReport Report { get; }
    internal string Baseline { get; }
    // У каждого источника свой исходный снимок. Исходное расхождение блокирует запись.
    internal string SavedBaseline { get; private set; }
    internal SnapshotDifference? InitialDifference { get; private set; }
    internal IReadOnlyList<SnapshotGroup> InitialGroups { get; private set; } = [];

    // Подсказка для повторного чтения. Отчёт по группам не доказывает совпадение снимков.
    internal bool HasExtraClientRows => InitialGroups.Any(g => g.Command == "known host") &&
        InitialGroups.All(g => g.SavedOnly == 0 && g.RunningOnly > 0 &&
            (g.Command == "known host" || g.Command.StartsWith("ip hotspot › ", StringComparison.Ordinal)));

    internal string? ClientMacSuffix { get; private set; }
    internal bool CanSaveClientRegistration => ClientMacSuffix != null && PlanCount == 0;
    internal bool CanPrepareClientSave => Address is { IsAbsoluteUri: true } && PlanCount > 0 &&
        InitialDifference != null && ClientMacSuffix != null && PendingImport == null;

    // У предварительного сохранения свой журнал. В этот снимок команды плана не попадают.
    internal RouteDraft ClientRegistrationSnapshot()
    {
        if (!CanPrepareClientSave) throw ClientSaveMismatch();
        var snapshot = FromRouter(Address!, SavedBaseline, Baseline);
        if (!snapshot.CanSaveClientRegistration) throw ClientSaveMismatch();
        return snapshot;
    }

    internal void AcceptClientSave(RouteDraft confirmed)
    {
        if (!CanPrepareClientSave || Address != confirmed.Address || confirmed.PlanCount != 0 ||
            confirmed.InitialDifference != null) throw ClientSaveMismatch();
        var expected = new RouterClient.ConfigurationState(Baseline, Transfer is { Dns.Count: > 0 });
        if (!expected.Matches(confirmed.SavedBaseline) || !expected.Matches(confirmed.Baseline))
            throw ClientSaveMismatch();

        // Номера строк в плане относятся к Baseline. Оставляем его и сам план без изменений.
        // Перед первой командой плана VerifySnapshotAsync заново проверит оба источника.
        SavedBaseline = confirmed.SavedBaseline;
        InitialDifference = null;
        InitialGroups = [];
        ClientMacSuffix = null;
    }

    private static RouterException ClientSaveMismatch() =>
        new(RouterError.StateMismatch, "Cannot verify the client settings for this plan.");

    internal static RouteDraft FromRouter(Uri address, string saved, string running)
    {
        if (saved == running) return new(address, saved);
        var stored = new RouterClient.ConfigurationState(saved, out var savedReport);
        var current = new RouterClient.ConfigurationState(running, out var runningReport);
        bool matches = stored.Matches(current);
        var groups = matches ? [] : stored.DescribeGroups(current, savedReport, runningReport);
        var draft = new RouteDraft(address, running, runningReport)
        {
            SavedBaseline = saved,
            InitialDifference = matches ? null : stored.DescribeDifference(current, groups.FirstOrDefault(g => g.RouteChanges != null)),
            InitialGroups = groups
        };
        if (draft.HasExtraClientRows && stored.OnlyNewClient(saved, running, groups, out var suffix))
            draft.ClientMacSuffix = suffix;
        return draft;
    }

    public bool MatchesSnapshot(string configuration) => new RouterClient.ConfigurationState(Baseline).Matches(configuration);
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
    public IReadOnlyCollection<RouteChange> Changes => Rebuild == null ? changes.Values : Rebuild.Steps;
    public WireGuardImport? Import { get; private set; }
    internal PendingTunnel? DiscardImport { get; private set; }
    internal PendingTunnel? PendingImport => DiscardImport ?? Import?.Pending;
    public TunnelStateChange? TunnelState { get; private set; }
    public TunnelRename? Rename { get; private set; }
    internal TunnelRemoval? Removal { get; private set; }
    internal TransferProtection? Protection => Transfer?.Protection ?? Removal?.Protection;
    public RouteMerge? Merge { get; private set; }
    public RouteCleanup? Cleanup { get; private set; }
    public bool IsTunnelTransfer => Transfer != null;
    internal TunnelTransfer? Transfer { get; private set; }
    private bool HasTunnelEdit => TunnelState != null || Rename != null || Removal != null || DiscardImport != null;
    private bool HasDnsChange => Resolver != null || Zone != null || DnsRoutes != null;
    public bool HasExclusivePlan => HasDnsChange || IsTunnelTransfer || Rebuild != null || Import != null || HasTunnelEdit ||
        Merge != null || Cleanup != null || changes.Count == 1 && changes.Values.First().ExcludedHost != null;
    internal bool BatchRoutes { get; set; }
    internal bool OnlyExclusivityChanges => Changes.Count > 0 && Changes.All(c => c.SetExclusive.HasValue);
    internal int RoutesPerRequest => OnlyExclusivityChanges ? TunnelTransfer.DefaultBatchSize / 2 : TunnelTransfer.DefaultBatchSize;
    internal bool CanBatchRoutes
    {
        get
        {
            if (Changes.Count < 2 || HasExclusivePlan && Rebuild == null) return false;
            if (OnlyExclusivityChanges) return Changes.All(CanBatchRoute);
            int additions = 0;
            foreach (var change in Changes)
            {
                if (!change.IsAddition && change.Target != null || !CanBatchRoute(change)) return false;
                if (change.IsAddition) additions++;
            }
            if (additions == 0 || additions == Changes.Count) return true;
            // Только оптимизация проверила неизменность путей на всех интервалах адресов.
            return Rebuild is { VerifiedIntervals: > 0 } && (additions > 1 || Changes.Count - additions > 1);
        }
    }

    private static bool CanBatchRoute(RouteChange change)
    {
        var route = change.Result ?? change.Route;
        return change.SplitAdditions.Count == 0 && route.Network != "0.0.0.0/0" &&
            route.Fields.Options is "" or "auto" or "auto reject" &&
            new RouterClient.TransferStep(route, change.IsAddition).Reversible;
    }

    internal IEnumerable<RouterClient.TransferStep[]> RouteBatches()
    {
        if (!BatchRoutes || !CanBatchRoutes) yield break;
        if (OnlyExclusivityChanges)
        {
            // Сразу после снятия каждого правила возвращаем его с новыми флагами.
            foreach (var group in Changes.Chunk(RoutesPerRequest))
                yield return group.SelectMany(c => new RouterClient.TransferStep[]
                    { new(c.Route, false), new(c.Result!, true) }).ToArray();
            yield break;
        }
        // Роутер должен подтвердить новые маршруты до удаления исходных.
        foreach (var adding in new[] { true, false })
        foreach (var group in Changes.Where(c => c.IsAddition == adding).Chunk(TunnelTransfer.DefaultBatchSize))
            yield return group.Select(c => new RouterClient.TransferStep(c.Result ?? c.Route, adding)).ToArray();
    }

    public int PlanCount => Rebuild != null ? 1 : changes.Count + (Transfer?.Dns.Count ?? 0) +
        (!HasDnsChange && Import == null && !HasTunnelEdit && Merge == null ? 0 : 1);

    public bool StageCleanup(IReadOnlyCollection<int> lines, IReadOnlyList<ActiveRoute> active, bool includeParentLabels = false)
    {
        if (PlanCount != 0 || lines.Any(line => !rows.TryGetValue(line, out var route) || !CanStage(route, null)))
            return false;
        var preview = RouteCleanup.Simulate(Baseline, lines, active, includeParentLabels);
        if (preview == null) return false;
        foreach (var item in preview.Items)
            changes.Add(item.Route.Line, new RouteChange(item.Route, null));
        Cleanup = preview;
        return true;
    }

    public void CancelCleanup()
    {
        if (Cleanup == null) return;
        changes.Clear();
        Cleanup = null;
    }

    public bool StageMerge(RouteMerge proposal, IReadOnlyList<ActiveRoute> active)
    {
        if (PlanCount != 0 || proposal.Reason != MergeReason.MergeCandidate || proposal.Policy != null ||
            proposal.Metric == null || proposal.Gateway == null || proposal.Sources.Count < 2 ||
            !Interfaces.Contains(proposal.Sources[0].Fields.Exit)) return false;

        // Подтверждаем состав по исходному снимку. Действующие пути перечитываются перед записью.
        var verified = AdjacentRouteReport.Read(new StringReader(Baseline), active).Rows
            .SingleOrDefault(row => row.Network == proposal.Network && row.Reason == MergeReason.MergeCandidate);
        if (verified == null || verified.Gateway != proposal.Gateway || verified.Metric != proposal.Metric ||
            !verified.Sources.SequenceEqual(proposal.Sources)) return false;
        Merge = verified with { Sources = Array.AsReadOnly(verified.Sources.ToArray()) };
        return true;
    }

    public IReadOnlyList<RouteChange> MergeSteps => Merge == null ? [] : BuildMergeSteps(Merge);

    internal static RouteChange[] BuildMergeSteps(RouteMerge merge)
    {
        var source = merge.Sources[0];
        var combined = new StaticRoute(0, merge.Network, source.Parameters, null);
        return [new RouteChange(combined, source.Fields.Exit, isAddition: true, serviceParameters: source.Parameters),
            .. merge.Sources.Select(route => new RouteChange(route, null))];
    }
    public void Undo(int line)
    {
        if (IsTunnelTransfer)
        {
            if (line == 0 || changes.ContainsKey(line))
            {
                changes.Clear();
                Transfer = null;
            }
            return;
        }
        if (line == 0)
        {
            Rebuild = null;
            DnsServiceName = null;
            PreviousResolvers = [];
            DnsPlan = null;
            Zone = null;
            DnsRoutes = null;
            Import = null;
            DiscardImport = null;
            TunnelState = null;
            Rename = null;
            Removal = null;
            Merge = null;
        }
        else if (Cleanup != null && changes.ContainsKey(line))
        {
            var remaining = changes.Keys.Where(key => key != line).ToArray();
            var preview = RouteCleanup.Simulate(Baseline, remaining, Cleanup.Active, true);
            if (remaining.Length > 0 && preview == null) return;
            changes.Remove(line);
            Cleanup = preview;
        }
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

    public bool StageTunnelState(string name, bool enable)
    {
        if (PlanCount != 0 || Tunnels.FirstOrDefault(t => t.Name == name) is not { Enabled: bool current } tunnel ||
            current == enable || !name.StartsWith("Wireguard", StringComparison.Ordinal)) return false;
        if (enable)
        {
            var networks = InterfaceNetworks().ToArray();
            var disabled = Tunnels.Where(t => t.Enabled == false).Select(t => t.Name).ToHashSet();
            foreach (var (_, subnet) in networks.Where(n => n.Name == name))
                if (IPAddress.TryParse(Address?.Host, out var router) && subnet.Contains(router) ||
                    tunnel.Endpoints.Any(subnet.Contains) ||
                    networks.Any(n => !disabled.Contains(n.Name) && Overlaps(n.Network, subnet))) return false;
        }
        TunnelState = new(tunnel, enable);
        return true;
    }

    public bool StageTunnelRename(string name, string title)
    {
        title = title.Trim();
        if (PlanCount != 0 || !TunnelRename.Valid(title) ||
            Tunnels.FirstOrDefault(t => t.Name == name) is not { CanRename: true } tunnel ||
            title == tunnel.DisplayName) return false;
        Rename = new(tunnel, title);
        return true;
    }

    internal TunnelRemovalCheck StageTunnelRemoval(string name, TransferProtection protection = TransferProtection.None)
    {
        if (PlanCount != 0 || Address == null) return new("ServicePendingPlan");
        var result = TunnelRemoval.Inspect(Baseline, name, out var removal);
        if (removal != null) removal.Protection = protection;
        Removal = removal;
        return result;
    }

    internal bool StageImportCancellation(PendingTunnel pending)
    {
        // У старых журналов нет признака импорта. Тогда сначала требуем сверку с исходным файлом.
        if (pending.RecordedImport ? PlanCount != 0 : Import?.Pending != pending) return false;
        Import = null;
        DiscardImport = pending;
        return true;
    }

    public string? StageWireGuardFile(string text, bool enable, DnsStatus? dns = null, string? fileName = null)
    {
        if (PlanCount > 0) return "WgSeparate";
        int index = 0;
        while (Interfaces.Contains($"Wireguard{index}", StringComparer.OrdinalIgnoreCase)) index++;
        var profile = WireGuardImport.Parse(text, $"Wireguard{index}", enable);
        profile.Description = TunnelRename.FromFile(fileName);
        if (profile.AlreadyConfigured(Baseline)) return "WgDuplicateTunnel";
        if (enable && HasTunnelAddressConflict(profile)) return "WgAddressConflict";
        // Берём свободный приоритет ниже действующих выходов, не перенумеровывая их.
        var priority = internetPriorities.Count == 0 ? 1000 : Math.Max(1, internetPriorities.Min() - 1);
        while (internetPriorities.Contains(priority)) priority++;
        if (priority > 65534) return "WgNoPriority";
        profile.InternetPriority = priority;
        profile.MayBecomePrimary = internetPriorities.Count == 0 || priority > internetPriorities.Max();
        profile.IgnoreDns = dns is { Mode: DnsMode.Strict, MatchesSnapshot: true } && dns.Source == this;
        Import = profile;
        return null;
    }

    private bool HasTunnelAddressConflict(WireGuardImport profile)
    {
        var parts = profile.Address.Split('/');
        var subnet = new IPNetwork(IPAddress.Parse(parts[0]), int.Parse(parts[1]));
        if (IPAddress.TryParse(Address?.Host, out var router) && subnet.Contains(router) ||
            IPAddress.TryParse(profile.Endpoint.Split(':')[0], out var endpoint) && subnet.Contains(endpoint)) return true;
        return InterfaceNetworks().Any(n => Overlaps(n.Network, subnet));
    }

    private IEnumerable<(string Name, IPNetwork Network)> InterfaceNetworks()
    {
        using var reader = new StringReader(Baseline);
        var name = "";
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
                name = line.StartsWith("interface ", StringComparison.Ordinal) ? line[10..].Trim() : "";
            var command = line.TrimStart();
            if (!command.StartsWith("ip address ", StringComparison.Ordinal)) continue;
            var tokens = command[11..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || !IPAddress.TryParse(tokens[0].Split('/')[0], out var ip) ||
                ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
            if (tokens[0].Contains('/') && IPNetwork.TryParse(tokens[0], out var network))
                yield return (name, network);
            else if (tokens.Length > 1 && IPAddress.TryParse(tokens[1], out var mask) && mask.AddressFamily == ip.AddressFamily)
            {
                int prefix = System.Numerics.BitOperations.PopCount(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(mask.GetAddressBytes()));
                yield return (name, new IPNetwork(ip, prefix));
            }
            else yield return (name, new IPNetwork(ip, 32));
        }
    }

    public IReadOnlyList<StaticRoute> TunnelRoutes(string source) => Report.Routes.Where(r =>
        r.Fields.Exit == source && r.Network != "0.0.0.0/0").ToArray();

    internal IReadOnlyCollection<string> TunnelDnsRoutes(string source) => DnsLists.ForInterface(source);

    internal bool IsValidProbeHost(WireGuardTunnel tunnel, IPAddress host) =>
        host.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(host) &&
        host.GetAddressBytes()[0] is > 0 and < 224 && !IsLocalAddress(host) && tunnel.Covers(new IPNetwork(host, 32));

    internal (int Count, string? Issue, string? Network) StageTunnelTransfer(string source, string target,
        TunnelStatus status, IPAddress? probeHost = null, bool temporaryProbe = false, int? batchSize = TunnelTransfer.DefaultBatchSize,
        TransferProtection protection = TransferProtection.None, bool replaceStartup = false)
    {
        if (replaceStartup && (Address?.Scheme != Uri.UriSchemeHttps || protection == TransferProtection.None || temporaryProbe))
            return (0, "VpnFileUnavailable", null);
        if (batchSize is int size && size != 1 && !TunnelTransfer.BatchSizes.Contains(size))
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        if (Cleanup != null || Rebuild != null || Merge != null) return (0, "VpnSeparate", null);
        if (Import != null) return (0, "WgSeparate", null);
        var tunnel = Tunnels.SingleOrDefault(t => t.Name == target);
        if (source == target || tunnel == null || !Tunnels.Any(t => t.Name == source)) return (0, "VpnSelect", null);
        if (tunnel.Enabled == false || status.Online == false) return (0, "VpnDisconnected", tunnel.ChoiceLabel);
        StaticRoute? temporary = null;
        if (status.Online == true) probeHost = null;
        else
        {
            if (probeHost == null) return (0, "VpnStatusUnknown", null);
            if (!IsValidProbeHost(tunnel, probeHost)) return (0, "VpnInvalidHost", null);
            if (temporaryProbe)
            {
                var probeNetwork = new IPNetwork(probeHost, 32);
                if (tunnel.Enabled != true || !IsInterface(target) || !NetworkRegistry.IsPublic(probeNetwork) ||
                    !IPAddress.TryParse(Address?.Host, out _) || Tunnels.Any(t => t.Endpoints.Contains(probeHost)) ||
                    existingNetworks.Contains(probeNetwork.ToString()) || InterfaceNetworks().Any(n => n.Network.Contains(probeHost)))
                    return (0, "VpnProbeUnsafe", null);
                temporary = new StaticRoute(0, probeNetwork.ToString(), target, null);
            }
        }
        var selected = TunnelRoutes(source);
        var dnsIds = TunnelDnsRoutes(source);
        if (selected.Count == 0 && dnsIds.Count == 0) return (0, "VpnNoRoutes", null);
        IPAddress.TryParse(Address?.Host, out var router);
        bool requiresIndependentPath = false;
        string? CheckNetwork(IPNetwork network)
        {
            if (router != null && network.Contains(router)) return "VpnProtected";
            // Адрес старого сервера не мешает переезду. Для нового важен фактический выход пира.
            if (tunnel.Endpoints.Any(network.Contains))
            {
                if (!status.IndependentPath) return "VpnEndpointConflict";
                requiresIndependentPath = true;
            }
            return tunnel.Covers(network) ? null : "VpnCoverage";
        }
        var dns = new List<TunnelDnsChange>();
        foreach (var id in dnsIds.Order(StringComparer.Ordinal))
        {
            var list = DnsLists.Find(id);
            if (list is not { Unsupported: null, Route: { } binding } || binding.Interface != source ||
                list.Id != id || list.Includes.Count == 0 || list.Includes.Overlaps(list.Excludes))
                return (0, "VpnDnsConflict", list?.Name ?? RouterText.ForDisplay(id));
            foreach (var network in DnsRouteMove.Networks(list.Includes))
                if (CheckNetwork(network) is { } issue) return (0, issue, network.ToString());
            dns.Add(new(id, list.Name, binding, binding with { Interface = target }));
        }
        foreach (var route in selected)
        {
            if (CheckNetwork(IPNetwork.Parse(route.Network)) is { } problem) return (0, problem, route.Network);
            if (changes.ContainsKey(route.Line)) return (0, "VpnSeparate", null);
            if (StageIssue(route, target) is { } issue) return (0, issue, route.Network);
        }
        if (PlanCount != 0) return (0, "VpnSeparate", null);
        if (Report.Skipped != 0) return (0, "VpnIncomplete", null);
        Transfer = new(source, target, requiresIndependentPath, probeHost, temporary,
            selected.Count > 1 ? batchSize : 1, dns.AsReadOnly(), protection, replaceStartup);
        foreach (var route in selected)
            changes.Add(route.Line, new RouteChange(route, target));
        if (replaceStartup)
        {
            // Сначала проверяем возможность замены на модели будущей конфигурации.
            // Файл для отправки будет построен заново только из проверенного startup.
            try
            {
                if (CanPrepareClientSave) RewriteTransferStartup(Baseline, Baseline);
                else BuildTransferStartup(SavedBaseline);
            }
            catch (RouterException)
            {
                Undo(0);
                return (0, "VpnFileUnavailable", null);
            }
        }
        return (selected.Count + dns.Count, null, null);
    }

    public bool CanComment(StaticRoute route) =>
        !HasExclusivePlan && !changes.ContainsKey(route.Line) && CanStage(route, null) &&
        route.Network != "0.0.0.0/0" && route.Fields.Comment.Length == 0 &&
        route.Fields.Options is "" or "auto" or "auto reject" &&
        route.Parameters == (route.Fields.Exit + " " + route.Fields.Options).TrimEnd();

    public static bool IsValidComment(string comment) =>
        comment.Length is > 0 and <= 96 && comment == comment.Trim() &&
        !comment.StartsWith(RouteFields.OwnerPrefix, StringComparison.OrdinalIgnoreCase) &&
        comment.All(RouterText.IsCommentCharacter);

    public bool StageComment(StaticRoute route, string comment) => StageComments([(route, comment)]);

    public bool StageComments(IEnumerable<(StaticRoute Route, string Comment)> selected)
    {
        var pending = new Dictionary<int, RouteChange>();
        foreach (var (route, comment) in selected)
        {
            if (!CanComment(route) || !IsValidComment(comment) || pending.ContainsKey(route.Line)) return false;
            pending.Add(route.Line, new RouteChange(route, route.Fields.Exit, serviceParameters: route.Parameters + " !" + comment));
        }
        if (pending.Count == 0) return false;
        foreach (var (line, change) in pending) changes.Add(line, change);
        return true;
    }

    public bool StageAddition(string destination, string target)
    {
        destination = destination.Trim();
        if (HasExclusivePlan || !Interfaces.Contains(target) || destination.Length == 0 || destination.Any(char.IsWhiteSpace))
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
        if (HasExclusivePlan || changes.ContainsKey(line) || !rows.TryGetValue(line, out var route) ||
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
        if (!CanStageComment(line) || !profile.IsCatalog) return false;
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

    internal (int Count, string? Conflict) StageRouteExclusivity(IReadOnlyCollection<StaticRoute> selected, bool enable)
    {
        if (HasExclusivePlan || selected.Count == 0) return (0, null);
        var pending = new Dictionary<int, RouteChange>();
        foreach (var route in selected)
        {
            if (route.Network == "0.0.0.0/0" || !CanStage(route, null) || RewriteIssue(route) != null ||
                changes.ContainsKey(route.Line) || pending.ContainsKey(route.Line))
                return (0, route.Network);
            if ((route.Fields.Options == "auto reject") == enable) continue;

            // Для reject нужен auto. При выключении сохраняем auto, выход и исходный текст комментария.
            int marker = route.Parameters.IndexOf(" !", StringComparison.Ordinal);
            var parameters = route.Fields.Exit + (enable ? " auto reject" : " auto") +
                (marker < 0 ? "" : route.Parameters[marker..]);
            pending.Add(route.Line, new RouteChange(route, route.Fields.Exit, serviceParameters: parameters)
                { SetExclusive = enable });
        }
        foreach (var (line, change) in pending) changes.Add(line, change);
        return (pending.Count, null);
    }

    public bool Stage(IReadOnlyCollection<StaticRoute> selected, string? target)
    {
        if (HasExclusivePlan || selected.Count == 0 || target != null && !Interfaces.Contains(target))
            return false;
        if (!selected.All(route => CanStage(route, target) &&
            changes.GetValueOrDefault(route.Line) is not ({ IsCommentOnly: true } or { SetExclusive: not null }))) return false;
        foreach (var route in selected)
            changes[route.Line] = new RouteChange(route, target);
        return true;
    }

    private bool CanStage(StaticRoute route, string? target) => StageIssue(route, target) == null;

    private string? StageIssue(StaticRoute route, string? target)
    {
        if (!rows.TryGetValue(route.Line, out var original) || original != route) return "UnsupportedSelection";
        if (OverlapsSplit(route.Network)) return "VpnSeparate";
        if (ambiguous.Contains(route.Network)) return "VpnRouteAmbiguous";
        if (!Interfaces.Contains(route.Fields.Exit) || target == route.Fields.Exit) return "UnsupportedSelection";
        return target == null ? null : RewriteIssue(route);
    }

    private static string? RewriteIssue(StaticRoute route)
    {
        // Проверяем исходный текст, так как Fields при разборе сворачивает пробелы и табуляцию.
        var marker = route.Parameters.IndexOf(" !", StringComparison.Ordinal);
        var options = marker < 0 ? route.Parameters : route.Parameters[..marker];
        if (route.Fields.Options is not ("" or "auto" or "auto reject") ||
            !options.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.')) return "VpnRouteOptions";
        if (marker >= 0 && !RouterText.CanPreserveRouteComment(route.Parameters[(marker + 2)..])) return "VpnRouteComment";
        return null;
    }
}
