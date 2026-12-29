using System.Reflection;
using System.Text.Json;

namespace KeeneticManager.Desktop;

internal static class AppRelease
{
    private const string Repository = "sheinv78/keenetic-manager";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 1024 * 1024,
        DefaultRequestHeaders = { { "User-Agent", "KeeneticManager" } }
    };

    // У сборки четыре компонента версии, у опубликованного тега три.
    internal static Version Current { get; } = new(typeof(AppRelease).Assembly.GetName().Version!.ToString(3));

    // Предварительные сборки с одной версией можно различить в заголовке окна.
    // Метаданные сборки и хеш коммита там не нужны.
    internal static string DisplayVersion { get; } = typeof(AppRelease).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] is { } value &&
        value.StartsWith($"{Current}-", StringComparison.Ordinal) ? value : Current.ToString();

    internal static Uri Page(Version version) => new($"https://github.com/{Repository}/releases/tag/v{version}");

    internal static async Task<Version> GetLatestAsync(CancellationToken token)
    {
        var data = await Client.GetByteArrayAsync(
            $"https://api.github.com/repos/{Repository}/releases/latest", token).ConfigureAwait(false);
        return Parse(data);
    }

    internal static Version Parse(ReadOnlyMemory<byte> data)
    {
        using var document = JsonDocument.Parse(data);
        var release = document.RootElement;
        if (release.ValueKind != JsonValueKind.Object ||
            !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
            !release.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind != JsonValueKind.False ||
            !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String ||
            tag.GetString() is not ['v', .. var number] || !Version.TryParse(number, out var version) ||
            version.Build < 0 || version.Revision >= 0 || number != version.ToString())
            throw new InvalidDataException("Expected a stable release tagged vMAJOR.MINOR.PATCH.");
        return version;
    }
}
