using System.Text;

namespace KeeneticManager.Desktop;

internal static class LocalTextFile
{
    // Распознаём BOM самим декодером UTF-8, чтобы StreamReader сохранил строгую проверку байтов.
    internal static readonly UTF8Encoding Utf8 = new(true, true);

    internal static string Read(string path)
    {
        try { return File.ReadAllText(path, Utf8); }
        catch (DecoderFallbackException ex) { throw new IOException("Invalid text encoding.", ex); }
    }

    internal static async Task<string> ReadAsync(string path, CancellationToken token)
    {
        try { return await File.ReadAllTextAsync(path, Utf8, token); }
        catch (DecoderFallbackException ex) { throw new IOException("Invalid text encoding.", ex); }
    }
}
