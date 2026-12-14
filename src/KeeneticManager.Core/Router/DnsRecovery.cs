using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

internal sealed partial class ResolverPlan
{
    private sealed record RestorePoint(string Fingerprint, bool RemoveResolver, bool RemoveIntercept,
        bool HadProxySection, ExternalDnsPlan.Change[] Changes)
    {
        internal string Checksum(RouteDraft draft)
        {
            var snapshot = new RouterClient.ConfigurationState(draft.Baseline).DnsFingerprint(
                draft.Address ?? throw new InvalidOperationException("DNS recovery requires a router address."));
            var data = JsonSerializer.SerializeToUtf8Bytes(this with { Fingerprint = snapshot });
            return Convert.ToHexString(SHA256.HashData(data));
        }
    }

    private readonly IReadOnlyList<EncryptedResolver>? beforeReturn;
    private readonly List<string> returnStates = [];
    internal bool Returning => beforeReturn != null;
    internal bool ProviderOnly { get; }

    internal bool Accepts(ProxyCounters proxy) => Returning
        ? proxy.Servers.Count > 0 && (!ProviderOnly || proxy.Servers.Keys.Any(s => !IPAddress.IsLoopback(s.Address)))
        : proxy.Servers.Count == Resolvers.Count;

    internal byte[] MakeRestorePoint(RouteDraft previous, RouteDraft saved)
    {
        if (!SecureOnly || saved.Address != previous.Address ||
            !Matches(saved.Baseline, Steps.Count, new RouterClient.ConfigurationState(previous.Baseline))) throw Unsupported();
        var point = new RestorePoint("", AddResolver, Intercept,
            previous.Baseline.ReplaceLineEndings("\n").Split('\n').Contains("dns-proxy"), external!.Changes.ToArray());
        return JsonSerializer.SerializeToUtf8Bytes(point with { Fingerprint = point.Checksum(saved) });
    }

    internal static ResolverPlan Restore(RouteDraft draft, ReadOnlySpan<byte> data)
    {
        RestorePoint? point;
        try { point = JsonSerializer.Deserialize<RestorePoint>(data); }
        catch (JsonException) { throw Unsupported(); }
        if (point?.Changes == null || point.Fingerprint != point.Checksum(draft))
            throw Unsupported();
        return new ResolverPlan(draft, point, null);
    }

    internal static ResolverPlan Provider(RouteDraft draft, string id)
    {
        var changes = new ExternalDnsPlan(draft).Provider.Where(c => c.Interface == id).ToArray();
        if (changes.Length == 0) throw Unsupported();
        return new ResolverPlan(draft, new RestorePoint("", false, false, true, changes), id);
    }

    private ResolverPlan(RouteDraft draft, RestorePoint point, string? provider)
    {
        var config = ResolverConfiguration.Read(draft.Baseline);
        if (config.Resolvers.Count == 0 || point.RemoveResolver && config.Resolvers.Count != 1 ||
            point.RemoveIntercept && !config.Intercept) throw Unsupported();
        ProviderOnly = provider != null;
        beforeReturn = config.Resolvers;
        Resolver = beforeReturn[0];
        Resolvers = point.RemoveResolver ? [] : beforeReturn;
        external = new ExternalDnsPlan(draft, point.Changes);
        var steps = external.Changes.Reverse().Select(c => new Step(c.Restore, c.Disable)).ToList();
        var lines = draft.Baseline.ReplaceLineEndings("\n").Split('\n').ToList();
        void Remove(string command, string undo)
        {
            if (!lines.Remove(command))
            {
                int section = lines.IndexOf("dns-proxy");
                if (section < 0) throw Unsupported();
                int index = section + 1;
                while (index < lines.Count && lines[index].StartsWith(' ') && lines[index].Trim() != command[10..]) index++;
                if (index == lines.Count || lines[index].Trim() != command[10..]) throw Unsupported();
                lines.RemoveAt(index);
                if (!point.HadProxySection && section + 1 < lines.Count && lines[section + 1] is "exit" or "!")
                    lines.RemoveRange(section, 2);
            }
            steps.Add(new(undo, command));
            returnStates.Add(string.Join('\n', lines));
        }
        if (point.RemoveIntercept) Remove(RouteDraft.InterceptCommand, "no " + RouteDraft.InterceptCommand);
        if (point.RemoveResolver) Remove(Resolver.AddCommand, Resolver.RemoveCommand);
        if (steps.Count == 0) throw Unsupported();
        Steps = steps;
    }
}

public sealed partial class RouteDraft
{
    public bool ReturningDns => DnsPlan?.Returning == true;
    public bool AllowingProviderDns => DnsPlan?.ProviderOnly == true;

    public byte[] CreateDnsRestorePoint(RouteDraft saved) =>
        DnsPlan?.MakeRestorePoint(this, saved) ?? throw new InvalidOperationException();

    public bool CanRestoreDns(ReadOnlySpan<byte> data)
    {
        try { _ = ResolverPlan.Restore(this, data); return true; }
        catch (RouterException) { return false; }
    }

    public void StageDnsReturn(DnsStatus status, ReadOnlySpan<byte> data, string? provider = null)
    {
        if (status.Source != this || !status.MatchesSnapshot || PlanCount != 0 ||
            provider != null && !status.ProviderInterfaces.Contains(provider))
            throw new RouterException(RouterError.ResolverUnsupported, "Invalid DNS return target.");
        var plan = provider == null ? ResolverPlan.Restore(this, data) : ResolverPlan.Provider(this, provider);
        StageResolver(plan, status.Proxy);
    }
}
