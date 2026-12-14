using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed record RouterHost(string Address, string Name)
{
    public string DisplayName => RouterText.ForDisplay(Name);
    public override string ToString() => Name.Length == 0 ? Address : $"{DisplayName} · {Address}";
}

public sealed partial class RouterClient
{
    public static readonly TimeSpan ObservationLimit = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<RouterHost>> ReadHostsAsync(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await client.GetAsync(new Uri(baseAddress, "/rci/show/ip/hotspot"), deadline.Token);
            EnsureSuccess(response);
            using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(deadline.Token);
            if (document?.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("host", out var hosts) || hosts.ValueKind != JsonValueKind.Array)
                throw new RouterException(RouterError.InvalidResponse, "Unexpected host list.");
            var devices = new List<RouterHost>();
            foreach (var host in hosts.EnumerateArray())
            {
                if (host.ValueKind != JsonValueKind.Object || !host.TryGetProperty("active", out var active) ||
                    active.ValueKind != JsonValueKind.True || !IPAddress.TryParse(ReadRouteText(host, "ip"), out var ip)) continue;
                var name = ReadRouteText(host, "name");
                if (string.IsNullOrWhiteSpace(name)) name = ReadRouteText(host, "hostname");
                devices.Add(new(ip.ToString(), name));
            }
            return devices.DistinctBy(host => host.Address).OrderBy(host => host.DisplayName).ToArray();
        }
        catch (JsonException) { throw new RouterException(RouterError.InvalidResponse, "Invalid host list."); }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !cancellation.IsCancellationRequested) { throw TransportError(ex); }
    }

    private static bool DebugEnabled(string configuration)
    {
        bool group = false;
        foreach (var line in configuration.Split('\n'))
        {
            var value = line.Trim();
            if (value.Length == 0) continue;
            if (value == "dns-proxy debug" || group && char.IsWhiteSpace(line[0]) && value == "debug") return true;
            if (!char.IsWhiteSpace(line[0])) group = value == "dns-proxy";
        }
        return false;
    }

    private async Task ChangeDebugAsync(bool enable, CancellationToken token)
    {
        var command = enable ? "dns-proxy debug" : "no dns-proxy debug";
        using var response = await SendLiveCommandAsync(command, token).ConfigureAwait(false);
        EnsureSuccess(response);
        // На Ultra ответ содержит только prompt. Подтверждаем результат чтением конфигурации.
        var current = await ReadRunningAsync(token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(current) || DebugEnabled(current) != enable) throw Changed();
    }

    private static byte[] Fingerprint(string configuration) => SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('\n', configuration.ReplaceLineEndings("\n").Split('\n').Where(line => !line.StartsWith('!')))));

    public string RecoveryFile(string settingsPath) => settingsPath + ".dns-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseAddress.AbsoluteUri))) + ".pending";

    private async Task DisableDebugAsync()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                await ChangeDebugAsync(false, deadline.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is RouterException or IOException or HttpRequestException or
                OperationCanceledException or JsonException)
            {
                if (attempt < 2) await Task.Delay(350).ConfigureAwait(false);
            }
        }
        throw new RouterException(RouterError.CommandFailed, "Could not confirm DNS debug restoration.");
    }

    public async Task RecoverDnsAsync(string settingsPath, string startup, CancellationToken token)
    {
        var path = RecoveryFile(settingsPath);
        if (!File.Exists(path)) return;
        if (!await applyLock.WaitAsync(0, token)) throw Changed();
        try
        {
            using (var marker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var expected = new byte[32];
                if (marker.Length != expected.Length || marker.Read(expected) != expected.Length ||
                    !Fingerprint(startup).SequenceEqual(expected) || DebugEnabled(startup)) throw Changed();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(timeout);
                var running = await ReadRunningAsync(deadline.Token);
                if (string.IsNullOrWhiteSpace(running)) throw Changed();
                if (DebugEnabled(running))
                {
                    // Не выключаем отладку на другом устройстве, получившем прежний адрес.
                    var current = await DownloadStartupAsync(deadline.Token);
                    if (!Fingerprint(current).SequenceEqual(expected)) throw Changed();
                    await DisableDebugAsync();
                }
            }
            File.Delete(path);
        }
        finally { applyLock.Release(); }
    }

    public async Task<DnsQueryLog> ObserveDnsAsync(string settingsPath, IPAddress device, Action started,
        CancellationToken stop, TimeSpan? duration = null)
    {
        var limit = duration ?? ObservationLimit;
        if (limit <= TimeSpan.Zero || limit > ObservationLimit) throw new ArgumentOutOfRangeException(nameof(duration));
        if (!await applyLock.WaitAsync(0, stop)) throw Changed();
        try
        {
            var path = RecoveryFile(settingsPath);
            if (File.Exists(path)) throw Changed();
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(stop);
            setup.CancelAfter(timeout);
            var initial = await ReadRunningAsync(setup.Token);
            bool enable = !DebugEnabled(initial);
            var snapshot = await ReadDnsLogAsync(null, setup.Token);
            byte[]? identity = null;
            if (enable)
            {
                var startup = await DownloadStartupAsync(setup.Token);
                if (!new ConfigurationState(startup).Matches(initial) || DebugEnabled(startup)) throw Changed();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                identity = Fingerprint(startup);
            }
            setup.Token.ThrowIfCancellationRequested();
            FileStream? marker = null;
            bool pending = false;
            try
            {
                if (identity != null)
                {
                    marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    marker.Write(identity);
                    marker.Flush(true);
                }
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timer.CancelAfter(limit);
                try
                {
                    if (enable)
                    {
                        // При ручной остановке дожидаемся ответа на включение, чтобы команды не поменялись местами.
                        using var command = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(4, limit.TotalSeconds)));
                        pending = true;
                        await ChangeDebugAsync(true, command.Token).ConfigureAwait(false);
                    }
                    if (!timer.IsCancellationRequested) started();
                    await Task.Delay(Timeout.Infinite, timer.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timer.IsCancellationRequested) { }
                finally
                {
                    if (enable)
                    {
                        await DisableDebugAsync().ConfigureAwait(false);
                        pending = false;
                    }
                }
            }
            finally
            {
                marker?.Dispose();
                if (marker != null && !pending) File.Delete(path);
            }
            using var reading = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            RouterDnsSnapshot result;
            try { result = await ReadDnsLogAsync(snapshot, reading.Token).ConfigureAwait(false); }
            catch (OperationCanceledException ex) { throw TransportError(ex); }
            return result.Queries.ForClient(device.ToString());
        }
        catch (JsonException) { throw InvalidLog(); }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
            ex is OperationCanceledException && !stop.IsCancellationRequested) { throw TransportError(ex); }
        finally { applyLock.Release(); }
    }
}
