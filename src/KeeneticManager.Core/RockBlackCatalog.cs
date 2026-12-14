using System.IO.Compression;
using System.Text;

namespace KeeneticManager.Core;

public sealed class RockBlackCatalog
{
    private const int MaxFile = 4 * 1024 * 1024;
    private static readonly HttpClient Client = new() { MaxResponseContentBufferSize = 16 * 1024 * 1024 };
    private const string Url = "https://codeload.github.com/RockBlack-VPN/ip-address/zip/refs/heads/main";

    private byte[]? archiveBytes;

    public static RockBlackCatalog LoadCache(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException("Catalog cache too large.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return FromBytes(bytes, default);
    }

    public void SaveCache(string path)
    {
        if (archiveBytes == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Path.GetRandomFileName();
        try
        {
            File.WriteAllBytes(temp, archiveBytes);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal static RockBlackCatalog FromBytes(byte[] bytes, CancellationToken token)
    {
        using var stream = new MemoryStream(bytes, false);
        var snapshot = Read(stream, token);
        snapshot.archiveBytes = bytes;
        return snapshot;
    }

    public string Revision { get; }
    public DateTimeOffset Date { get; }
    public IReadOnlyList<ServiceProfile> Profiles { get; }

    internal RockBlackCatalog(string revision, DateTimeOffset date, ServiceProfile[] profiles)
    {
        Revision = revision;
        Date = date;
        Profiles = Array.AsReadOnly(profiles);
    }

    public IReadOnlyList<ServiceMatch> Match(string prefix)
    {
        var network = System.Net.IPNetwork.Parse(prefix);
        return Profiles.Select(profile => CommentReport.Match(profile, network)).OfType<ServiceMatch>().ToArray();
    }

    public static async Task<RockBlackCatalog> DownloadAsync(CancellationToken token)
    {
        var bytes = await Client.GetByteArrayAsync(Url, token).ConfigureAwait(false);
        return await Task.Run(() => FromBytes(bytes, token), token).ConfigureAwait(false);
    }

    internal static RockBlackCatalog Read(Stream stream, CancellationToken token = default)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Comment.Length != 40 || !archive.Comment.All(char.IsAsciiHexDigit) || archive.Entries.Count > 10000)
            throw new InvalidDataException("Invalid RockBlack snapshot.");
        var routes = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        var domains = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var parts = file.FullName.Split('/');
            if (parts.Length < 2 || parts[1] != "Global" || file.Name.Length == 0) continue;
            var target = file.Name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ? routes :
                file.Name.EndsWith("_domain", StringComparison.OrdinalIgnoreCase) ||
                file.Name.EndsWith("_domains", StringComparison.OrdinalIgnoreCase) ? domains : null;
            if (target == null) continue;
            if (parts.Length != 4 || parts[0] != "ip-address-main" || file.Length > MaxFile ||
                (total += file.Length) > 32 * 1024 * 1024 || !target.TryAdd(parts[2], file))
                throw new InvalidDataException("Unexpected catalog layout.");
        }
        if (!ServiceProfile.LegacyCatalogNames.All(routes.ContainsKey) || !domains.Keys.All(routes.ContainsKey))
            throw new InvalidDataException("Incomplete RockBlack snapshot.");
        var profiles = new List<ServiceProfile>();
        foreach (var (folder, file) in routes.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var names = domains.TryGetValue(folder, out var domainFile) ? ReadDomains(ReadFile(domainFile)) : [];
            if (domainFile != null && names.Length == 0) throw new InvalidDataException("Empty domain list.");
            var name = ServiceProfile.LegacyCatalogNames.FirstOrDefault(key => key.Equals(folder, StringComparison.OrdinalIgnoreCase)) ?? folder;
            profiles.Add(ServiceProfile.Parse(ServiceProfile.CatalogId(name), ReadFile(file), names));
        }
        return new(archive.Comment, routes.Values.First().LastWriteTime, profiles.ToArray());
    }

    private static string ReadFile(ZipArchiveEntry file)
    {
        using var input = file.Open();
        var bytes = new byte[checked((int)file.Length)];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new InvalidDataException("Catalog size mismatch.");
        try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid catalog encoding.", ex); }
    }

    private static string[] ReadDomains(string text)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var name = line.Trim();
            if (name.Length == 0 || name.StartsWith('#')) continue;
            if (name.Length > 253 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
                throw new InvalidDataException("Invalid service domain.");
            names.Add(name);
        }
        return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
