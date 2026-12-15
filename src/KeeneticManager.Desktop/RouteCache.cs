using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

// Store only route rows. A cached table never supplies a RouteDraft or a router session.
internal sealed record RouteCache(DateTimeOffset ReadAt, RouteReport Report,
    DateTimeOffset? ActiveAt, IReadOnlyList<ActiveRoute>? Active)
{
    private const int MaxBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };

    internal static string FileFor(string settings, Guid? profile, Uri endpoint, string username)
    {
        var key = $"{profile:N}\n{endpoint.GetLeftPart(UriPartial.Authority)}\n{username}";
        return Path.Combine(settings + ".routes", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }

    internal static RouteCache Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxBytes) throw new InvalidDataException();
        var snapshot = JsonSerializer.Deserialize<RouteCache>(stream, Options);
        if (snapshot?.Report?.Routes == null || snapshot.ReadAt == default ||
            snapshot.ActiveAt.HasValue != (snapshot.Active != null) ||
            snapshot.Report.Routes.Any(row => row == null || row.Line <= 0 || !ValidNetwork(row.Network)) ||
            snapshot.Active?.Any(row => row == null || row.Exit == null || row.Gateway == null || !ValidNetwork(row.Network)) == true)
            throw new InvalidDataException();
        return snapshot;
    }

    private static bool ValidNetwork(string? network) => network != null &&
        IPNetwork.TryParse(network, out var prefix) && prefix.BaseAddress.AddressFamily == AddressFamily.InterNetwork &&
        prefix.ToString() == network;

    internal void Save(string path)
    {
        var snapshot = this;
        if (Active == null && File.Exists(path))
        {
            try
            {
                var old = Read(path);
                if (old.Active != null && old.Report.Routes.SequenceEqual(Report.Routes))
                    snapshot = this with { ActiveAt = old.ActiveAt, Active = old.Active };
            }
            catch (Exception ex) when (IsStorageError(ex)) { }
        }
        PrivateFile.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Path.GetRandomFileName();
        try
        {
            using (var stream = PrivateFile.Create(temp))
            {
                JsonSerializer.Serialize(stream, snapshot, Options);
                if (stream.Length > MaxBytes) throw new InvalidDataException();
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException;
}
