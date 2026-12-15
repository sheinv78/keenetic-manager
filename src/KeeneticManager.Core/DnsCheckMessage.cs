using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;

namespace KeeneticManager.Core;

internal static class DnsCheckMessage
{
    internal const string Host = "example.org";
    internal const string ConfirmationHost = "example.net";
    internal const string RetryHost = "example.com";

    internal static byte[] Query(bool https = false, string host = Host)
    {
        ReadOnlySpan<byte> suffix = host switch
        {
            Host => "org"u8,
            ConfirmationHost => "net"u8,
            RetryHost => "com"u8,
            _ => throw new ArgumentOutOfRangeException(nameof(host))
        };
        byte[] query = [0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 7, .. "example"u8, 3, .. suffix, 0, 0, 1, 0, 1];
        if (!https) RandomNumberGenerator.Fill(query.AsSpan(0, 2));
        return query;
    }

    private static InvalidDataException Invalid() => new("Invalid DNS response.");

    private static ushort Number(ReadOnlySpan<byte> data, int index)
    {
        if (index + 2 > data.Length) throw Invalid();
        return BinaryPrimitives.ReadUInt16BigEndian(data[index..]);
    }

    private static string Name(ReadOnlySpan<byte> data, ref int offset)
    {
        var position = offset;
        var resume = -1;
        var labels = new List<string>();
        int length = 0;
        for (int count = 0; count < 128 && position < data.Length; count++)
        {
            int size = data[position++];
            if (size == 0)
            {
                offset = resume < 0 ? position : resume;
                return string.Join('.', labels);
            }
            if (size >= 192)
            {
                int target = Number(data, position - 1) & 0x3fff;
                if (target < 12 || target >= position - 1) throw Invalid();
                if (resume < 0) resume = position + 1;
                position = target;
                continue;
            }
            if (size > 63 || position + size > data.Length || (length += size + 1) > 254) throw Invalid();
            var label = data.Slice(position, size);
            if (label.Contains((byte)'.')) throw Invalid();
            labels.Add(System.Text.Encoding.ASCII.GetString(label));
            position += size;
        }
        throw Invalid();
    }

    internal static IPAddress Validate(ReadOnlySpan<byte> query, ReadOnlySpan<byte> data)
    {
        if (data.Length is < 12 or > 65535 || Number(data, 0) != Number(query, 0) ||
            (Number(data, 2) & 0xFE4F) != 0x8000 || Number(data, 4) != 1) throw Invalid();
        int question = 12;
        var host = Name(query, ref question);
        int offset = 12;
        if (!Name(data, ref offset).Equals(host, StringComparison.OrdinalIgnoreCase) ||
            Number(data, offset) != 1 || Number(data, offset + 2) != 1) throw Invalid();
        offset += 4;
        int answers = Number(data, 6);
        int total = answers + Number(data, 8) + Number(data, 10);
        IPAddress? found = null;
        for (int i = 0; i < total; i++)
        {
            var owner = Name(data, ref offset);
            var type = Number(data, offset);
            var family = Number(data, offset + 2);
            int size = Number(data, offset + 8);
            if (type == 41 && data[offset + 4] != 0) throw Invalid();
            offset += 10;
            if (offset + size > data.Length) throw Invalid();
            if (i < answers && type == 1 && family == 1 && owner.Equals(host, StringComparison.OrdinalIgnoreCase))
            {
                if (size != 4 || data[offset] is 0 or 127 or >= 224) throw Invalid();
                found ??= new IPAddress(data.Slice(offset, size));
            }
            offset += size;
        }
        return offset == data.Length && found != null ? found : throw Invalid();
    }

    internal static async Task<IPAddress> ExchangeAsync(Stream stream, CancellationToken token, string host = Host)
    {
        var query = Query(host: host);
        // Некоторые роутеры не отвечают, если префикс длины приходит отдельно от запроса.
        byte[] frame = [0, 0, .. query];
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)query.Length);
        await stream.WriteAsync(frame, token);
        var length = new byte[2];
        await stream.ReadExactlyAsync(length, token);
        var response = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
        await stream.ReadExactlyAsync(response, token);
        return Validate(query, response);
    }
}
