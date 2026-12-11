using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    private readonly SemaphoreSlim applyLock = new(1, 1);

    public async Task<string> ApplyRoutesAsync(RouteDraft draft, Action<string>? executing, CancellationToken token)
    {
        if (draft.Address != baseAddress || draft.PlanCount == 0 || !await applyLock.WaitAsync(0, token))
            throw new RouterException(RouterError.InvalidResponse, "The plan cannot be applied to this session.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var changes = draft.Changes.SelectMany(change => change.Steps()).ToArray();
            deadline.CancelAfter(timeout);
            var expected = new ConfigurationState(draft.Baseline);
            if (!expected.Matches(await DownloadStartupAsync(deadline.Token)) ||
                !expected.Matches(await ReadRunningAsync(deadline.Token)))
                throw Changed();

            if (draft.Import is { } import)
            {
                foreach (var step in import.Steps())
                {
                    deadline.CancelAfter(timeout);
                    executing?.Invoke(step.Preview);
                    await ExecuteAsync(step.Command, deadline.Token);
                    if (step.Purpose == "WgCreate")
                    {
                        var created = await ReadRunningAsync(deadline.Token);
                        var prior = import.VerifyAndRemoveInterface(created, justCreated: true);
                        if (!expected.Matches(prior ?? created)) throw Changed();
                    }
                }
            }

            foreach (var probe in changes.Where(c => c.ProbeHost != null).Select(c => (Target: c.Target!, Host: c.ProbeHost!)).Distinct())
            {
                var tunnel = draft.Tunnels.Single(t => t.Name == probe.Target);
                deadline.CancelAfter(timeout);
                bool available;
                try
                {
                    available = await IsProbeRoutedThroughAsync(tunnel, probe.Host, deadline.Token) &&
                        await ProbeTunnelAsync(tunnel, probe.Host, deadline.Token);
                }
                catch (RouterException ex) when (ex.Kind is RouterError.Timeout or RouterError.InvalidResponse or RouterError.UnsupportedProtocol)
                {
                    available = false;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    available = false;
                }
                if (!available) throw new RouterException(RouterError.TunnelUnavailable, "The target tunnel did not pass the preflight probe.");
            }

            for (int i = 0; i < changes.Length; i++)
            {
                var change = changes[i];
                deadline.CancelAfter(timeout);
                if (change.SplitAdditions.Count > 0 && !expected.Matches(await ReadRunningAsync(deadline.Token)))
                    throw Changed();
                if (change.RemoveCommand is { } remove)
                {
                    executing?.Invoke(remove);
                    await ExecuteAsync(remove, deadline.Token);
                    expected.Remove(change.Route);
                }
                if (change.AddCommand is { } add)
                {
                    executing?.Invoke(add);
                    await ExecuteAsync(add, deadline.Token);
                    expected.Add(change.Route.Network, change.Replacement!);
                }
                if ((i + 1) % 16 == 0 && i + 1 < changes.Length && !expected.Matches(await ReadRunningAsync(deadline.Token)))
                    throw Changed();
            }
            deadline.CancelAfter(timeout);
            bool MatchesResult(string config) => draft.Import is { } wg
                ? wg.VerifyAndRemoveInterface(config) is { } rest && expected.Matches(rest) : expected.Matches(config);
            if (!new ConfigurationState(draft.Baseline).Matches(await DownloadStartupAsync(deadline.Token)) ||
                !MatchesResult(await ReadRunningAsync(deadline.Token)))
                throw Changed();
            const string save = "system configuration save";
            executing?.Invoke(save);
            await ExecuteAsync(save, deadline.Token);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                var saved = await DownloadStartupAsync(deadline.Token);
                if (MatchesResult(saved) && MatchesResult(await ReadRunningAsync(deadline.Token)))
                    return saved;
                await Task.Delay(350, deadline.Token);
            }
            throw Changed();
        }
        catch (JsonException)
        {
            throw new RouterException(RouterError.UnsupportedProtocol, "Unexpected RCI response format.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or DecoderFallbackException ||
            ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw TransportError(ex);
        }
        finally { applyLock.Release(); }
    }

    private static RouterException Changed() => new(RouterError.StateMismatch, "Configuration differs from the expected state.");

    private async Task<string> ReadRunningAsync(CancellationToken token)
    {
        using var response = await client.GetAsync(new Uri(baseAddress, "/rci/show/running-config"), token);
        EnsureSuccess(response);
        using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        if (result?.RootElement.ValueKind != JsonValueKind.Object ||
            !result.RootElement.TryGetProperty("message", out var lines) || lines.ValueKind != JsonValueKind.Array ||
            lines.GetArrayLength() == 0 || lines.EnumerateArray().Any(l => l.ValueKind != JsonValueKind.String))
            throw new RouterException(RouterError.UnsupportedProtocol, "Cannot verify the running configuration.");
        return string.Join('\n', lines.EnumerateArray().Select(l => l.GetString()));
    }

    private async Task ExecuteAsync(string command, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync(new Uri(baseAddress, "/rci/"), new { parse = command }, token);
        EnsureSuccess(response);
        using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(token);
        if (result?.RootElement.ValueKind != JsonValueKind.Object ||
            !result.RootElement.TryGetProperty("parse", out var parse) || parse.ValueKind != JsonValueKind.Object ||
            !parse.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Array ||
            status.GetArrayLength() == 0 || status.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("status", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != "message"))
            throw new RouterException(RouterError.CommandFailed, "The router did not confirm the command.");
    }

    private sealed class ConfigurationState
    {
        private readonly List<string> other = [];
        private readonly Dictionary<(string Network, string Parameters), int> routes = [];

        public ConfigurationState(string configuration)
        {
            var parsed = RouteReport.Read(new StringReader(configuration)).Routes.ToDictionary(r => r.Line);
            using var reader = new StringReader(configuration);
            int number = 0;
            while (reader.ReadLine() is { } line)
            {
                if (parsed.TryGetValue(++number, out var route))
                    Add(route.Network, route.Parameters);
                else if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith('!'))
                    other.Add(line.TrimEnd());
            }
        }

        public void Add(string network, string parameters)
        {
            var key = (network, parameters);
            routes[key] = routes.GetValueOrDefault(key) + 1;
        }

        public void Remove(StaticRoute route)
        {
            var key = (route.Network, route.Parameters);
            if (--routes[key] == 0)
                routes.Remove(key);
        }

        public bool Matches(string text)
        {
            var actual = new ConfigurationState(text);
            return other.SequenceEqual(actual.other) && routes.Count == actual.routes.Count &&
                routes.All(entry => actual.routes.GetValueOrDefault(entry.Key) == entry.Value);
        }
    }
}
