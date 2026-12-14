using KeeneticManager.Core;

namespace KeeneticManager.Tests;

internal static class TestCatalog
{
    internal static RockBlackCatalog Create(string content) => Create(_ => content);

    internal static RockBlackCatalog Create(Func<string, string> content) => new(new string('a', 40), DateTimeOffset.UnixEpoch,
        ServiceProfile.LegacyCatalogNames.Select(name => ServiceProfile.Parse(name, content(name))).ToArray());
}
