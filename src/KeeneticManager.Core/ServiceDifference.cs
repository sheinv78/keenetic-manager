using System.Net;

namespace KeeneticManager.Core;

public sealed record ServiceDifference(string Name, IPNetwork[] Added, IPNetwork[] Removed,
    string[] NewDomains, string[] RemovedDomains)
{
    public static ServiceDifference Compare(ServiceProfile? previous, ServiceProfile next) =>
        new(next.Name, next.Networks.Except(previous?.Networks ?? []).ToArray(),
            (previous?.Networks ?? []).Except(next.Networks).ToArray(),
            next.Domains.Except(previous?.Domains ?? [], StringComparer.OrdinalIgnoreCase).ToArray(),
            (previous?.Domains ?? []).Except(next.Domains, StringComparer.OrdinalIgnoreCase).ToArray());

    public bool HasChanges => Added.Length + Removed.Length + NewDomains.Length + RemovedDomains.Length > 0;

    public static IReadOnlyList<ServiceDifference> CompareCatalogs(RockBlackCatalog current, RockBlackCatalog next)
    {
        var previous = current.Profiles.ToDictionary(p => p.Name);
        var changes = new List<ServiceDifference>();
        foreach (var profile in next.Profiles)
        {
            previous.Remove(profile.Name, out var old);
            if (old?.Domains.Count > 0 && profile.Domains.Count == 0)
                throw new InvalidDataException("Missing domain list.");
            var difference = Compare(old, profile);
            if (old == null || difference.HasChanges) changes.Add(difference);
        }
        if (previous.Count != 0) throw new InvalidDataException("Missing service list.");
        return changes;
    }
}
