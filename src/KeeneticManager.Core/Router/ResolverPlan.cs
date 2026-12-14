namespace KeeneticManager.Core.Router;

internal sealed class ResolverPlan
{
    internal sealed record Step(string Command, string Undo);
    internal EncryptedResolver Resolver { get; }
    internal bool AddResolver { get; }
    internal bool Intercept { get; }
    internal bool SecureOnly => external != null;
    internal IReadOnlyList<Step> Steps { get; }
    private readonly ExternalDnsPlan? external;

    internal ResolverPlan(RouteDraft draft, EncryptedResolver resolver, bool secureOnly)
    {
        if (draft.PlanCount != 0) throw Unsupported();
        Resolver = resolver;
        AddResolver = draft.CanAddResolver;
        var steps = new List<Step>();
        if (AddResolver) steps.Add(new(resolver.AddCommand, resolver.RemoveCommand));
        else if (!secureOnly) throw Unsupported();
        if (secureOnly)
        {
            if (resolver.Url is { HostNameType: not UriHostNameType.IPv4 }) throw Unsupported();
            bool proxy = false, intercepted = false;
            int matching = 0;
            using var reader = new StringReader(draft.Baseline);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (!char.IsWhiteSpace(line[0])) proxy = line.TrimEnd() == "dns-proxy";
                var command = line.Trim();
                if (command == RouteDraft.InterceptCommand || proxy && command == "intercept enable")
                    intercepted = true;
                if (proxy && command.StartsWith("filter ", StringComparison.Ordinal) ||
                    command.StartsWith("dns-proxy filter ", StringComparison.Ordinal) ||
                    command.Contains("dns53 upstream", StringComparison.Ordinal)) throw Unsupported();
                if (command.Contains("tls upstream", StringComparison.OrdinalIgnoreCase) ||
                    command.Contains("https upstream", StringComparison.OrdinalIgnoreCase))
                {
                    if (command != resolver.AddCommand && !(proxy && command == resolver.Upstream)) throw Unsupported();
                    matching++;
                }
            }
            if (!AddResolver && matching != 1) throw Unsupported();
            external = new ExternalDnsPlan(draft);
            foreach (var change in external.Changes) steps.Add(new(change.Disable, change.Restore));
            Intercept = !intercepted;
            if (Intercept) steps.Add(new(RouteDraft.InterceptCommand, "no " + RouteDraft.InterceptCommand));
        }
        if (steps.Count == 0) throw new RouterException(RouterError.ResolverNoChanges, "No DNS changes required.");
        Steps = steps;
    }

    private static RouterException Unsupported() =>
        new(RouterError.ResolverUnsupported, "Conflicting or unchanged DNS settings.");

    internal bool Matches(string config, int applied, RouterClient.ConfigurationState original)
    {
        if (applied == 0) return original.Matches(config);
        bool intercept = Intercept && applied == Steps.Count;
        int count = applied - (AddResolver ? 1 : 0) - (intercept ? 1 : 0);
        bool MatchesRest(string rest) => external?.Matches(rest, count) ?? original.Matches(rest);
        var lines = config.ReplaceLineEndings("\n").Split('\n').ToList();
        if (intercept && !lines.Remove(RouteDraft.InterceptCommand))
        {
            int start = lines.IndexOf("dns-proxy");
            if (start < 0) return false;
            var command = lines.Skip(start + 1).TakeWhile(line => line.StartsWith(' '))
                .FirstOrDefault(line => line.Trim() == "intercept enable");
            if (command == null) return false;
            lines.RemoveAt(lines.IndexOf(command, start + 1));
        }
        if (!AddResolver || lines.Remove(Resolver.AddCommand)) return MatchesRest(string.Join('\n', lines));
        int section = lines.IndexOf("dns-proxy");
        if (section < 0) return false;
        for (int i = section + 1; i < lines.Count && lines[i].StartsWith(' '); i++)
        {
            if (lines[i].Trim() != Resolver.Upstream) continue;
            lines.RemoveAt(i);
            if (MatchesRest(string.Join('\n', lines))) return true;
            if (section + 1 >= lines.Count || lines[section + 1] is not ("exit" or "!")) return false;
            lines.RemoveRange(section, 2);
            return MatchesRest(string.Join('\n', lines));
        }
        return false;
    }
}
