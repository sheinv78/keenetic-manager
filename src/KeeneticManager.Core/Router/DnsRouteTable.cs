using System.Collections.Immutable;
using System.Net;

namespace KeeneticManager.Core.Router;

internal sealed record DnsRouteBinding(string Interface, bool Auto, bool Reject)
{
    public override string ToString() => Interface + (Auto ? " auto" : "") + (Reject ? " reject" : "");
    internal string Command(string id, bool adding) => adding
        ? $"dns-proxy route object-group {id} {this}" : $"no dns-proxy route object-group {id} {Interface}";

    internal static DnsRouteBinding? Parse(string options, Dictionary<string, string?> aliases)
    {
        var words = options.Split(' ');
        if (words is not ([_] or [_, "auto"] or [_, "auto", "reject"])) return null;
        var exit = aliases.GetValueOrDefault(words[0], words[0]);
        return exit == null || !RouteDraft.IsInterface(exit) || exit is "auto" or "reject"
            ? null : new(exit, words.Length > 1, words.Length == 3);
    }
}

internal sealed record DnsRouteList(string Id)
{
    internal string? Description { get; init; }
    internal string Name => Description ?? Id;
    internal ImmutableSortedSet<string> Includes { get; init; } = ImmutableSortedSet.Create<string>(StringComparer.Ordinal);
    internal ImmutableSortedSet<string> Excludes { get; init; } = ImmutableSortedSet.Create<string>(StringComparer.Ordinal);
    internal DnsRouteBinding? Route { get; init; }
    internal string? Unsupported { get; init; }
    internal ImmutableList<string> RouteOptions { get; init; } = [];

    internal static string Normalize(string text)
    {
        if (text.Any(char.IsWhiteSpace) || text.Contains('%')) throw new InvalidDataException("Invalid entry.");
        if (text.Contains(':') || text.Count(c => c == '.') == 3)
        {
            if (text.Contains('/') && IPNetwork.TryParse(text, out var network))
            {
                // Один IPv4-узел может вернуться с роутера как адрес или как сеть /32.
                if (network.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    network.PrefixLength == 32) return network.BaseAddress.ToString();
                return network.ToString();
            }
            if (IPAddress.TryParse(text, out var ip)) return ip.ToString();
        }
        return DomainZonePlan.NormalizeSuffix(text);
    }

    internal bool Matches(DnsRouteList? other) => other != null && other.Unsupported == null &&
        Id == other.Id && Description == other.Description && Route == other.Route &&
        Includes.SetEquals(other.Includes) && Excludes.SetEquals(other.Excludes);
}

// Отдельно сверяем выбранный список и его глобальный маршрут. В остальной
// конфигурации для ConfigurationState сохраняем исходные разделы и порядок команд.
internal sealed class DnsRouteTable
{
    private readonly Dictionary<string, DnsRouteList> groups = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> references = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> byInterface = new(StringComparer.OrdinalIgnoreCase);
    internal IEnumerable<DnsRouteList> Lists => groups.Values;
    internal string Remainder { get; }
    internal IReadOnlyCollection<string> ForInterface(string name) =>
        byInterface.TryGetValue(name, out var ids) ? ids : Array.Empty<string>();

    internal string NextId()
    {
        int index = 0;
        while (groups.ContainsKey($"domain-name-list-{index}") || references.Contains($"domain-name-list-{index}"))
            index++;
        return $"domain-name-list-{index}";
    }

    internal DnsRouteList? Find(string id) => groups.GetValueOrDefault(id);
    internal bool Absent(string id) => !groups.ContainsKey(id) && !references.Contains(id);

    internal static bool ValidId(string id) => id.Length > 0 && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static DnsRouteList ReadMember(DnsRouteList list, string command)
    {
        if (command.StartsWith("description ", StringComparison.Ordinal) && list.Description == null)
        {
            string name = command[12..].Trim();
            if (name.Length >= 2 && name[0] == '"' && name[^1] == '"') name = name[1..^1];
            name = RouterText.ForDisplay(name);
            return list with { Description = name, Unsupported = TunnelRename.Valid(name) ? list.Unsupported : "DnsListUnknown" };
        }
        if (command.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var verb, var value] && verb is "include" or "exclude")
        {
            try
            {
                var entry = DnsRouteList.Normalize(value);
                var set = verb == "include" ? list.Includes : list.Excludes;
                if (!set.Contains(entry))
                    return verb == "include" ? list with { Includes = set.Add(entry) } : list with { Excludes = set.Add(entry) };
            }
            catch (InvalidDataException) { }
        }
        return list with { Unsupported = "DnsListUnknown" };
    }

    internal DnsRouteTable(string configuration, string? selected = null, bool separateBindings = false)
    {
        var lines = configuration.ReplaceLineEndings("\n").Split('\n');
        // Неоднозначный rename нельзя применять, но о таком маршруте нужно предупредить
        // при переносе с любого из возможных исходных туннелей.
        var names = new List<(string Alias, string Interface)>();
        var aliases = RouterClient.ConfigurationState.ReadAliases(lines, (name, id) =>
        {
            if (id.StartsWith("Wireguard", StringComparison.OrdinalIgnoreCase))
                names.Add((name.Trim('"'), id));
        });
        var tunnelAliases = names.ToLookup(pair => pair.Alias, pair => pair.Interface, StringComparer.OrdinalIgnoreCase);
        var omitted = new HashSet<int>();
        var routes = new List<(string Id, string Options, int Index)>();
        var sections = new List<(int Start, int End)>();
        var blocks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.Length == 0 || line[0] == '!') continue;
            if (line.StartsWith("object-group fqdn ", StringComparison.Ordinal))
            {
                var parts = line[18..].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var id = parts[0];
                var group = Find(id) ?? new DnsRouteList(id);
                if (!ValidId(id) || id != group.Id || parts.Length == 1 && !blocks.Add(id))
                    group = group with { Unsupported = "DnsListUnknown" };
                if (selected == id) omitted.Add(i);
                if (parts.Length == 2) group = ReadMember(group, parts[1]);
                else
                {
                    while (i + 1 < lines.Length && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                    {
                        var child = lines[++i].Trim();
                        if (child.Length != 0) group = ReadMember(group, child);
                        if (selected == id) omitted.Add(i);
                    }
                    if (selected == id && i + 1 < lines.Length && lines[i + 1].TrimEnd() == "exit")
                        omitted.Add(++i);
                }
                groups[id] = group;
            }
            else if (line == "dns-proxy")
            {
                int start = i;
                int indent = 0;
                while (i + 1 < lines.Length && (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                {
                    var child = lines[++i].TrimStart();
                    if (child.Length == 0) continue;
                    int depth = lines[i].Length - child.Length;
                    if (indent == 0) indent = depth;
                    if (depth == indent) ReadRoute(child.TrimEnd(), i);
                    else CheckReference(child);
                }
                if (selected != null || separateBindings) sections.Add((start, i));
            }
            else if (line.StartsWith("dns-proxy route object-group ", StringComparison.Ordinal))
                ReadRoute(line[10..], i);
            else CheckReference(line);
        }
        foreach (var (id, options, _) in routes)
        {
            references.Add(id);
            if (Find(id) is not { } list) continue;
            if (options.Length > 0) list = list with { RouteOptions = list.RouteOptions.Add(options) };
            if (list.Id != id || list.Route != null || DnsRouteBinding.Parse(options, aliases) is not { } route)
                groups[id] = list with { Unsupported = "DnsListComplexRoute" };
            else groups[id] = list with { Route = route };
        }
        // При смене выхода может измениться порядок привязок. Сами списки и незнакомые
        // команды оставляем в общей сверке конфигурации, включая описания и исключения.
        if (separateBindings)
            foreach (var (id, _, index) in routes)
                if (index >= 0 && Find(id) is { Unsupported: null, Route: not null }) omitted.Add(index);
        foreach (var (start, end) in sections)
        {
            if (separateBindings && !Enumerable.Range(start + 1, end - start).Any(omitted.Contains)) continue;
            if (!Enumerable.Range(start + 1, end - start)
                .All(index => omitted.Contains(index) || string.IsNullOrWhiteSpace(lines[index]))) continue;
            omitted.Add(start);
            if (end + 1 < lines.Length && lines[end + 1].TrimEnd() == "exit") omitted.Add(end + 1);
        }
        // При сверке конфигураций оставляем пустые строки на месте выделенных привязок.
        // Так позиция следующей команды по-прежнему указывает на строку исходного снимка.
        Remainder = omitted.Count == 0 ? configuration : separateBindings
            ? string.Join('\n', lines.Select((line, index) => omitted.Contains(index) ? "" : line))
            : string.Join('\n', lines.Where((_, index) => !omitted.Contains(index)));

        // Считаем и сложные маршруты, чтобы мастер не пропустил их при полном переезде.
        void IndexRoute(string id, string options)
        {
            foreach (var word in options.Split([' ', '\t', '"'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (word.StartsWith("Wireguard", StringComparison.OrdinalIgnoreCase)) Index(word);
                foreach (var name in tunnelAliases[word]) Index(name);
            }

            void Index(string name)
            {
                if (!byInterface.TryGetValue(name, out var ids))
                    byInterface[name] = ids = new(StringComparer.OrdinalIgnoreCase);
                ids.Add(id);
            }
        }

        void ReadRoute(string command, int index)
        {
            if (command.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries) is ["route", "object-group", var id, var options])
            {
                IndexRoute(id, options);
                routes.Add((id, options, index));
                if (selected == id) omitted.Add(index);
            }
            else CheckReference(command);
        }

        // Ссылки из политик, межсетевого экрана и неизвестных команд исключают правку списка.
        void CheckReference(string line)
        {
            if (!line.Contains("object-group", StringComparison.OrdinalIgnoreCase)) return;
            var words = line.Split([' ', '\t', '"'], StringSplitOptions.RemoveEmptyEntries);
            for (int j = 0; j + 1 < words.Length; j++)
            {
                if (!words[j].Equals("object-group", StringComparison.OrdinalIgnoreCase)) continue;
                var id = words[j + 1] == "fqdn" && j + 2 < words.Length ? words[j + 2] : words[j + 1];
                if (j > 0 && words[j - 1] == "route") IndexRoute(id, string.Join(' ', words.Skip(j + 2)));
                routes.Add((id, "", -1));
            }
        }
    }
}
