using System.Globalization;

namespace KeeneticManager.Core.Router;

// Порядок аргументов wireguard asc отличается от порядка полей в клиентском профиле.
internal sealed class WireGuardAsc
{
    private static readonly string[] Required = ["Jc", "Jmin", "Jmax", "S1", "S2", "H1", "H2", "H3", "H4"];
    private static readonly string[] Signatures = ["I1", "I2", "I3", "I4", "I5"];
    private readonly Dictionary<string, (string Value, int Line)> fields = new(StringComparer.OrdinalIgnoreCase);
    internal bool Extended { get; private set; }

    internal static bool IsField(string field) => field is "jc" or "jmin" or "jmax" or "s1" or "s2" or "s3" or "s4"
        or "h1" or "h2" or "h3" or "h4" or "i1" or "i2" or "i3" or "i4" or "i5";

    internal void Add(string key, string value, int line)
    {
        if (!fields.TryAdd(key, (value, line)))
            throw new WireGuardFileException(line, WireGuardFileError.DuplicateField, key);
        bool valid = char.ToLowerInvariant(key[0]) switch
        {
            'i' => ValidSignature(value),
            'h' => TryHeader(value, out _, out _),
            _ => ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) &&
                 n.ToString(CultureInfo.InvariantCulture) == value
        };
        if (!valid) throw new WireGuardFileException(line, WireGuardFileError.InvalidValue, key);
    }

    private static bool TryHeader(string value, out uint first, out uint last)
    {
        static bool Number(string text, out uint number) =>
            uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
            number.ToString(CultureInfo.InvariantCulture) == text;
        var range = value.Split('-', 2);
        last = 0;
        return Number(range[0], out first) && Number(range[^1], out last) && first <= last;
    }

    // В кавычки CLI попадают только целые теги с проверенным содержимым.
    private static bool ValidSignature(ReadOnlySpan<char> value)
    {
        bool timestamp = false;
        while (!value.IsEmpty)
        {
            int end = value.IndexOf('>');
            if (value[0] != '<' || end < 2) return false;
            var tag = value[1..end];
            value = value[(end + 1)..];
            if (tag.StartsWith("b 0x", StringComparison.Ordinal))
            {
                var hex = tag[4..];
                if (hex.IsEmpty || hex.Length % 2 != 0 || hex.ContainsAnyExcept("0123456789abcdefABCDEF")) return false;
            }
            else if (tag.SequenceEqual("t") && !timestamp) timestamp = true;
            else
            {
                int space = tag.IndexOf(' ');
                if (space < 0 || tag[..space] is not ("r" or "rc" or "rd") ||
                    !int.TryParse(tag[(space + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int size) ||
                    size is < 1 or > 1000 || !tag[(space + 1)..].SequenceEqual(size.ToString(CultureInfo.InvariantCulture)))
                    return false;
            }
        }
        return true;
    }

    internal void Validate()
    {
        if (!Required.All(fields.ContainsKey) || fields.ContainsKey("S3") != fields.ContainsKey("S4"))
            throw new WireGuardFileException(0, WireGuardFileError.AscIncomplete);
        if (int.Parse(fields["Jmin"].Value, CultureInfo.InvariantCulture) > int.Parse(fields["Jmax"].Value, CultureInfo.InvariantCulture))
            throw new WireGuardFileException(fields["Jmax"].Line, WireGuardFileError.InvalidValue, "Jmax");
        Extended = fields.ContainsKey("S3") || Signatures.Any(fields.ContainsKey);
        var headers = new List<(uint Start, uint End)>();
        foreach (var key in Required[5..])
        {
            var field = fields[key];
            Extended |= field.Value.Contains('-');
            TryHeader(field.Value, out uint start, out uint end);
            if (headers.Any(h => h.Start <= end && h.End >= start))
                throw new WireGuardFileException(field.Line, WireGuardFileError.AscOverlap, key);
            headers.Add((start, end));
        }
    }

    internal string Arguments(bool preview)
    {
        var numbers = string.Join(' ', Required.Select(key => fields[key].Value));
        if (!Extended) return numbers;
        string Packet(string key)
        {
            string value = fields.GetValueOrDefault(key).Value ?? "";
            return preview && value.Length > 0 ? "\"•••\"" : $"\"{value}\"";
        }
        var sizes = fields.ContainsKey("S3") ? $"{fields["S3"].Value} {fields["S4"].Value}" : "0 0";
        return $"{numbers} {sizes} {string.Join(' ', Signatures.Select(Packet))}";
    }
}
