using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace KeeneticManager.Core.Router;

public sealed class DomainZonePlan
{
    public string Suffix { get; }
    public string Vpn { get; }
    public string Direct { get; }
    public string Group { get; }
    public IReadOnlyList<DomainAnswer> Samples { get; }
    internal Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; }
    internal string GroupHeader => $"object-group fqdn {Group}";
    internal string Include => $"include {Suffix}";
    internal string Route => $"route object-group {Group} {Direct} auto";
    public string CreateGroup => $"{GroupHeader} {Include}";
    public string CreateRoute => $"dns-proxy {Route}";

    internal DomainZonePlan(string suffix, string vpn, string direct, DomainAnswer[] samples,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve)
    {
        Suffix = suffix;
        Vpn = vpn;
        Direct = direct;
        Group = GroupFor(suffix);
        Samples = Array.AsReadOnly(samples);
        Resolve = resolve;
    }

    private static string GroupFor(string suffix) =>
        "KMZone" + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(suffix)))[..12];

    internal bool ConflictsWith(string configuration)
    {
        if (configuration.Contains(Group, StringComparison.OrdinalIgnoreCase)) return true;
        var lines = configuration.ReplaceLineEndings("\n").Split('\n');
        var groups = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < lines.Length; i++)
        {
            const string header = "object-group fqdn ";
            if (!lines[i].StartsWith(header + "KMZone", StringComparison.Ordinal)) continue;
            var group = lines[i][header.Length..];
            if (i + 2 >= lines.Length || !lines[i + 1].StartsWith(' ') ||
                !lines[i + 1].Trim().StartsWith("include ", StringComparison.Ordinal) ||
                lines[i + 2].Trim() is not ("!" or "exit")) return true;
            var suffix = lines[i + 1].Trim()[8..];
            if (GroupFor(suffix) != group || !groups.TryAdd(group, suffix)) return true;
        }
        // Не предполагаем приоритет для чужих списков или вложенных зон.
        var proxy = false;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!char.IsWhiteSpace(line[0])) proxy = line.TrimEnd() == "dns-proxy";
            var command = line.Trim();
            if (command.StartsWith("dns-proxy route object-group ", StringComparison.Ordinal))
            {
                if (char.IsWhiteSpace(line[0])) return true;
                command = command[10..];
            }
            else if (command.StartsWith("route object-group ", StringComparison.Ordinal))
            {
                if (!proxy) return true;
            }
            else if (command.Contains("dns-proxy route object-group ", StringComparison.Ordinal)) return true;
            else continue;
            var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length != 5 || words[4] != "auto" || !groups.TryGetValue(words[2], out var suffix) ||
                Matches(suffix) || Suffix.EndsWith("." + suffix, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static string NormalizeSuffix(string text)
    {
        var value = text.Trim();
        if (value.StartsWith('.')) value = value[1..];
        if (value.EndsWith('.')) value = value[..^1];
        if (value.Length == 0 || value.EndsWith('.')) throw new InvalidDataException("Invalid suffix.");
        return value.Contains('.') ? CustomServiceSnapshot.Normalize(value) :
            CustomServiceSnapshot.Normalize("x." + value)[2..];
    }

    public bool Matches(string domain)
    {
        var name = NormalizeSuffix(domain);
        return name == Suffix || name.EndsWith("." + Suffix, StringComparison.Ordinal);
    }

    public static string? ExitFor(IPAddress address, IReadOnlyList<ActiveRoute> active)
    {
        var depth = -1;
        string? exit = null;
        foreach (var path in active)
        {
            var network = IPNetwork.Parse(path.Network);
            if (network.PrefixLength < depth || !network.Contains(address)) continue;
            exit = network.PrefixLength == depth && exit != path.Exit ? null : path.Exit;
            depth = network.PrefixLength;
        }
        return exit;
    }

    internal string? Check(RouteDraft draft, IReadOnlyList<ActiveRoute> active, bool installed)
    {
        var tunnel = draft.Tunnels.Single(item => item.Name == Vpn);
        var defaults = active.Where(path => path.Network == "0.0.0.0/0").ToArray();
        if (defaults.Length != 1 || defaults[0].Exit != Vpn ||
            !active.Any(path => path.Exit == Direct) || !tunnel.Covers(IPNetwork.Parse("0.0.0.0/0")))
            return "ZoneDefault";
        if (!Samples.Any(item => Matches(item.Domain)) || Samples.All(item => Matches(item.Domain)) ||
            Samples.Any(item => item.Addresses.Length == 0)) return "ZoneSamples";
        var destinations = new Dictionary<string, string>();
        foreach (var item in Samples)
        {
            var target = Matches(item.Domain) ? Direct : Vpn;
            foreach (var ip in item.Addresses)
            {
                if (destinations.TryGetValue(ip, out var other) && other != target) return "ZoneShared";
                destinations[ip] = target;
            }
        }
        foreach (var (ip, target) in destinations)
        {
            var address = IPAddress.Parse(ip);
            if (draft.IsLocalAddress(address) || draft.Tunnels.Any(t => t.Endpoints.Contains(address)))
                return "ZoneProtected";
            if (draft.Report.Routes.Any(route => route.Network != "0.0.0.0/0" &&
                IPNetwork.Parse(route.Network).Contains(address))) return "ZoneStatic";
            if (ExitFor(address, active) != (installed ? target : Vpn)) return "ZonePath";
        }
        return null;
    }

    internal async Task<bool> VerifyAsync(RouteDraft draft, RouterClient client, bool installed, CancellationToken token)
    {
        var fresh = await CustomServiceSnapshot.ResolveAsync(string.Join('\n', Samples.Select(s => s.Domain)), "", Resolve, token);
        if (!fresh.Answers.Zip(Samples).All(pair => pair.First.Addresses.SequenceEqual(pair.Second.Addresses))) return false;
        return Check(draft, await client.ReadActiveRoutesAsync(token), installed) == null;
    }
}

public sealed partial class RouteDraft
{
    public DomainZonePlan? Zone { get; private set; }

    public async Task<(DomainZonePlan? Preview, string? Issue)> StageZoneAsync(string suffix, string vpn, string direct,
        string examples, IReadOnlyList<ActiveRoute> active, Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        CancellationToken token)
    {
        if (PlanCount != 0 || Report.Skipped != 0 || !Tunnels.Any(t => t.Name == vpn) ||
            !Interfaces.Contains(direct) || Tunnels.Any(t => t.Name == direct)) return (null, "ZoneSetup");
        var name = DomainZonePlan.NormalizeSuffix(suffix);
        var snapshot = await CustomServiceSnapshot.ResolveAsync(examples, "", resolve, token);
        token.ThrowIfCancellationRequested();
        var plan = new DomainZonePlan(name, vpn, direct, snapshot.Answers, resolve);
        if (PlanCount != 0) return (plan, "ZoneSetup");
        if (plan.ConflictsWith(Baseline)) return (plan, "ZoneExisting");
        var issue = plan.Check(this, active, false);
        if (issue == null) Zone = plan;
        return (plan, issue);
    }
}
