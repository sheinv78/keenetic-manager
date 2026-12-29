using System.Globalization;
using System.Text;

namespace KeeneticManager.Tests;

internal static class RouterHttpRequest
{
    internal static async Task<string> ReadHeadersAndDrainBodyAsync(Stream stream, CancellationToken token, StringBuilder? body = null)
    {
        // Один символ на байт. При закрытии сокета с непрочитанным телом POST клиент может получить сброс соединения.
        using var reader = new StreamReader(stream, Encoding.Latin1, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var headers = new StringBuilder();
        int length = 0;
        bool chunked = false;
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
        {
            headers.AppendLine(line);
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(line.AsSpan("Content-Length:".Length), CultureInfo.InvariantCulture);
            if (line.Equals("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
                chunked = true;
        }

        async Task ReadBodyAsync(int size)
        {
            if (size is < 0 or > 4096) throw new InvalidDataException("Unexpected test request body.");
            var chunk = new char[size];
            if (await reader.ReadBlockAsync(chunk, token) != size) throw new InvalidDataException("Incomplete test request body.");
            body?.Append(chunk);
        }

        if (chunked)
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(token) ?? throw new EndOfStreamException();
                int size = int.Parse(line, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (size == 0) break;
                await ReadBodyAsync(size);
                if (await reader.ReadLineAsync(token) != "") throw new InvalidDataException("Invalid chunk terminator.");
            }
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
        }
        else if (length != 0) await ReadBodyAsync(length);
        return headers.ToString();
    }
}
