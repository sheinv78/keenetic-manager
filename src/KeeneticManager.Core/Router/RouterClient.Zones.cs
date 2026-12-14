using System.Text.Json;
using System.Text.RegularExpressions;

namespace KeeneticManager.Core.Router;

public sealed partial class RouterClient
{
    private static bool IsZoneCommand(string command) => Regex.IsMatch(command,
        @"\A(?:object-group fqdn KMZone[A-F0-9]{12} include [a-z0-9.-]{1,253}|no object-group fqdn KMZone[A-F0-9]{12}|dns-proxy route object-group KMZone[A-F0-9]{12} [A-Za-z][A-Za-z0-9_.-]* auto|no dns-proxy route object-group KMZone[A-F0-9]{12} [A-Za-z][A-Za-z0-9_.-]*)\z",
        RegexOptions.CultureInvariant);

    // Вычитаем только созданные строки. Любое дополнительное изменение оставляем для общей сверки.
    private static int ZoneState(DomainZonePlan plan, string text, ConfigurationState original)
    {
        if (original.Matches(text)) return 0;
        var lines = text.ReplaceLineEndings("\n").Split('\n').ToList();
        var group = lines.IndexOf(plan.GroupHeader);
        if (group < 0)
        {
            if (!lines.Remove(plan.CreateGroup)) return -1;
        }
        else
        {
            if (group + 1 >= lines.Count || !lines[group + 1].StartsWith(' ') ||
                lines[group + 1].Trim() != plan.Include) return -1;
            lines.RemoveRange(group, 2);
            if (group < lines.Count && lines[group] is "exit" or "!") lines.RemoveAt(group);
        }
        if (original.Matches(string.Join('\n', lines))) return 1;
        if (!lines.Remove(plan.CreateRoute))
        {
            var index = lines.IndexOf("dns-proxy");
            if (index < 0) return -1;
            var pos = index + 1;
            while (pos < lines.Count && lines[pos].StartsWith(' ') && lines[pos].Trim() != plan.Route) pos++;
            if (pos >= lines.Count || !lines[pos].StartsWith(' ') || lines[pos].Trim() != plan.Route) return -1;
            lines.RemoveAt(pos);
            if (original.Matches(string.Join('\n', lines))) return 2;
            if (index + 1 >= lines.Count || lines[index + 1] is not ("exit" or "!")) return -1;
            lines.RemoveRange(index, 2);
        }
        return original.Matches(string.Join('\n', lines)) ? 2 : -1;
    }

    private async Task InstallZoneAsync(RouteDraft draft, DomainZonePlan plan, ConfigurationState original,
        Action<string>? executing, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task<int> State(CancellationToken ct)
        {
            if (!original.Matches(await DownloadStartupAsync(ct))) throw Changed();
            return ZoneState(plan, await ReadRunningAsync(ct), original);
        }
        deadline.CancelAfter(timeout);
        if (!await plan.VerifyAsync(draft, this, false, deadline.Token))
            throw new RouterException(RouterError.ZonePreflight, "Zone samples or active paths changed.");
        if (await State(deadline.Token) != 0) throw Changed();
        try
        {
            int expected = 0;
            foreach (var command in new[] { plan.CreateGroup, plan.CreateRoute })
            {
                deadline.CancelAfter(timeout);
                executing?.Invoke(command);
                await ExecuteAsync(command, deadline.Token);
                if (await State(deadline.Token) != ++expected) throw Changed();
            }
            deadline.CancelAfter(timeout);
            if (!await plan.VerifyAsync(draft, this, true, deadline.Token) || await State(deadline.Token) != 2)
                throw Changed();
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is RouterException or HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            using var recovery = CancellationTokenSource.CreateLinkedTokenSource(token);
            recovery.CancelAfter(timeout);
            var state = await State(recovery.Token);
            while (state > 0)
            {
                var command = state == 2 ? $"no dns-proxy route object-group {plan.Group} {plan.Direct}" :
                    $"no {plan.GroupHeader}";
                executing?.Invoke(command);
                await ExecuteAsync(command, recovery.Token);
                if (await State(recovery.Token) != --state) throw Changed();
            }
            if (state != 0) throw Changed();
            throw new RouterException(RouterError.ZoneRestored, "Zone validation failed. Original configuration verified.");
        }
    }
}
