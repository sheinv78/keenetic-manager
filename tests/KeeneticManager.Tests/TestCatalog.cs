using KeeneticManager.Core;

namespace KeeneticManager.Tests;

internal static class TestCatalog
{
    internal static RockBlackCatalog Create(string content) => new(new string('a', 40), DateTimeOffset.UnixEpoch,
        ServiceProfile.LegacyCatalogNames.Select(name => ServiceProfile.Parse(name, content)).ToArray());
}
