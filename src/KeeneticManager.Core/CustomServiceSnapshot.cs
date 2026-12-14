using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace KeeneticManager.Core;

public sealed record DomainAnswer(string Domain, string[] Addresses);

public sealed record CustomServiceSnapshot(string Networks, DomainAnswer[] Answers)
{
    public const int MaxDomains = 100;
    public string[] ExcludedAddresses { get; init; } = [];

    public CustomServiceSnapshot SelectAddresses(IReadOnlySet<string> excluded) => this with
    {
        Answers = Answers.Select(answer => answer with
        {
            Addresses = answer.Addresses.Where(address => !excluded.Contains(address)).ToArray()
        }).ToArray(),
        ExcludedAddresses = excluded.Order(StringComparer.Ordinal).ToArray()
    };

    internal static string Normalize(string value)
    {
        var text = value.Trim();
        if (text.EndsWith('.')) text = text[..^1];
        string domain;
        try { domain = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(text).ToLowerInvariant(); }
        catch (ArgumentException ex) { throw new InvalidDataException("Invalid domain name.", ex); }
        var labels = domain.Split('.');
        if (domain.Length > 253 || labels.Length < 2 || labels[^1].All(char.IsAsciiDigit) ||
            IPAddress.TryParse(domain, out _) || labels.Any(label => label.Length is 0 or > 63 ||
                label[0] == '-' || label[^1] == '-' || !label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new InvalidDataException("Invalid domain name.");
        return domain;
    }

    private static bool Usable(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] is not (0 or 127 or >= 224) && !(bytes[0] == 169 && bytes[1] == 254);
    }

    public static async Task<CustomServiceSnapshot> ResolveAsync(string domains, string networks,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken token)
    {
        var names = domains.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (names.Length > MaxDomains) throw new InvalidDataException("Too many domains.");
        var answers = new DomainAnswer[names.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, names.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (index, ct) =>
        {
            var domain = names[index];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            IPAddress[] addresses;
            try { addresses = await resolve(domain, timeout.Token); }
            catch (SocketException) { addresses = []; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { addresses = []; }
            answers[index] = new(domain, addresses.Where(Usable).Select(ip => ip.ToString())
                .Distinct().Order(StringComparer.Ordinal).ToArray());
        });
        return new(networks, answers);
    }

    public string Serialize() => Answers.Length == 0 ? Networks : JsonSerializer.Serialize(this);

    public static CustomServiceSnapshot Read(string text)
    {
        if (!text.TrimStart().StartsWith('{')) return new(text, []);
        try
        {
            var snapshot = JsonSerializer.Deserialize<CustomServiceSnapshot>(text);
            if (snapshot?.Networks == null || snapshot.Answers == null || snapshot.Answers.Length is 0 or > MaxDomains ||
                snapshot.ExcludedAddresses == null || snapshot.ExcludedAddresses.Any(ip =>
                    !IPAddress.TryParse(ip, out var address) || !Usable(address) || address.ToString() != ip) ||
                snapshot.Answers.Any(answer => answer == null || string.IsNullOrWhiteSpace(answer.Domain) ||
                    Normalize(answer.Domain) != answer.Domain || answer.Addresses == null || answer.Addresses.Length == 0 ||
                    answer.Addresses.Any(ip => !IPAddress.TryParse(ip, out var address) || !Usable(address) || address.ToString() != ip)) ||
                snapshot.Answers.Select(answer => answer.Domain).Distinct().Count() != snapshot.Answers.Length)
                throw new InvalidDataException("Invalid DNS snapshot.");
            return snapshot;
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid DNS snapshot.", ex); }
    }
}
