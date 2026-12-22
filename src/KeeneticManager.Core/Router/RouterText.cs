using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KeeneticManager.Core.Router;

public static partial class RouterText
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // JsonDocument может обнаружить некорректный Unicode только при чтении значения.
    internal static string ReadString(JsonElement value)
    {
        try { return value.GetString() ?? throw new JsonException("Missing router text."); }
        catch (InvalidOperationException) { throw new JsonException("Invalid router text."); }
    }

    // В конфигурации одна буква может состоять из нескольких байтов \xHH.
    // Пары обратных косых черт оставляем как есть, чтобы не декодировать литералы.
    [GeneratedRegex(@"\\\\|(?:\\[xX][0-9a-fA-F]{2})+")]
    private static partial Regex EscapedBytes();

    // Преобразуем только текст для чтения. Команды и сравнение снимков используют исходные строки.
    public static string ForDisplay(string value) =>
        value.Contains('\\') ? EscapedBytes().Replace(value, Decode) : value;

    internal static bool IsCommentCharacter(char c) =>
        char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '+' or '(' or ')';

    internal static bool CanPreserveRouteComment(string comment)
    {
        // Проверяем байты только внутри комментария. В команду идёт исходная строка.
        // Экранированный ASCII может скрывать разделители или префикс владельца KM:.
        if (comment.Contains('\\'))
            comment = EscapedBytes().Replace(comment, match =>
            {
                var text = Decode(match);
                return text.All(c => !char.IsAscii(c)) ? text : match.Value;
            });
        return comment.All(c => IsCommentCharacter(c) || c is '!' or ':' or '/');
    }

    public static bool MatchesSearch(string value, string term) =>
        value.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        value.Contains('\\') && ForDisplay(value).Contains(term, StringComparison.OrdinalIgnoreCase);

    internal static string InterfaceLabel(string name, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return name;
        title = ForDisplay(title);
        return title == name ? name : $"{title} ({name})";
    }

    private static string Decode(Match match)
    {
        if (match.Length == 2) return match.Value;
        var bytes = new byte[match.Length / 4];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = byte.Parse(match.ValueSpan.Slice(i * 4 + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        try
        {
            var text = Utf8.GetString(bytes);
            return text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format) ? match.Value : text;
        }
        catch (DecoderFallbackException) { return match.Value; }
    }
}
