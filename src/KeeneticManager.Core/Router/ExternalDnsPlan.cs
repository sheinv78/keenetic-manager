using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace KeeneticManager.Core.Router;

// Все команды формируются только из проверенных идентификаторов и известных параметров CLI.
internal sealed class ExternalDnsPlan
{
    internal sealed record Change(string Interface, string Option, string? StaticServer = null)
    {
        internal string Disable => StaticServer == null ? $"interface {Interface} no {Option}" : "no " + StaticServer;
        internal string Restore => StaticServer ?? $"interface {Interface} {Option}";
    }

    private static RouterException Unsupported() =>
        new(RouterError.ResolverUnsupported, "Unrecognized or ambiguous DNS settings.");

    private static readonly Regex Server = new(
        @"\A(ip|ipv6) name-server ([0-9A-Fa-f.:]+) """" on ([A-Za-z][A-Za-z0-9_.-]*(?:/(?:Vlan|WifiStation)[0-9]+)?)\z",
        RegexOptions.CultureInvariant);

    private readonly List<Change> changes = [];
    private readonly List<Change> provider = [];
    internal IReadOnlyList<Change> Provider => provider;
    internal IReadOnlyList<Change> Changes => changes;
    private readonly Dictionary<string, string> names = new(StringComparer.Ordinal);
    private readonly RouterClient.ConfigurationState baseline;

    internal ExternalDnsPlan(RouteDraft draft, IReadOnlyList<Change>? restore = null)
    {
        var disabled = new HashSet<Change>();
        var sections = new Dictionary<string, HashSet<string>>();
        var servers = new List<string>();
        var interfaces = draft.Interfaces.ToHashSet();
        foreach (var line in draft.Baseline.Split('\n'))
            if (Regex.IsMatch(line.TrimEnd(), @"\Ainterface [A-Za-z][A-Za-z0-9_.-]*/(?:Vlan|WifiStation)[0-9]+\z"))
                interfaces.Add(line[10..].TrimEnd());
        foreach (var name in interfaces)
        {
            names.Add(name, name);
            sections.Add(name, []);
        }
        foreach (var (_, id, line) in Lines(draft.Baseline.ReplaceLineEndings("\n").Split('\n')))
        {
            if (line.StartsWith("ip name-server ", StringComparison.Ordinal) ||
                line.StartsWith("ipv6 name-server ", StringComparison.Ordinal))
            {
                if (id != null) throw Unsupported();
                servers.Add(line);
            }
            if (id == null || !interfaces.Contains(id)) continue;
            var options = sections[id];
            if (!options.Add(line) && line.Contains("name-servers", StringComparison.Ordinal)) throw Unsupported();
            if (line.StartsWith("rename ", StringComparison.Ordinal))
            {
                var alias = line[7..].Trim('"');
                if (!names.TryAdd(alias, id) && names[alias] != id) names[alias] = "";
            }
        }
        var external = draft.OutboundInterfaces.ToHashSet();
        foreach (var (id, options) in sections.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            bool Type(string pattern) => Regex.IsMatch(id, @"\A(?:" + pattern + @")[0-9]*\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            bool mobile = Type("UsbLte|UsbQmi|UsbModem|Lte|Mobile");
            if (options.Contains("security-level private") || options.Contains("security-level protected"))
            {
                external.Remove(id);
                continue;
            }
            if (mobile || Type("IKEv1|IKEv1Client|IKEv2Client") ||
                options.Any(o => o.StartsWith("ip global ", StringComparison.Ordinal) || o is "ip global" or "ipv6 global") ||
                options.Contains("security-level public") && options.Any(o =>
                    o.StartsWith("ip address ", StringComparison.Ordinal) || o.StartsWith("ipv6 ", StringComparison.Ordinal)))
                external.Add(id);
            if (!external.Contains(id)) continue;

            bool ethernet = Regex.IsMatch(id, @"\A(?:[A-Za-z]*Ethernet[0-9]+(?:/Vlan[0-9]+)?|WifiMaster[0-9]+/WifiStation[0-9]+)\z");
            string? isp = Type("PPPoE") ? "ipcp" : mobile ? "mobile" :
                ethernet && options.Contains("ip address dhcp") ? "ip dhcp client" : null;
            foreach (var option in new[] { "ip", "ip dhcp client", "ipcp", "openvpn", "ipsec", "mobile" })
            {
                if (!options.Contains($"no {option} name-servers")) continue;
                var change = new Change(id, $"{option} name-servers");
                disabled.Add(change);
                if (isp != null && (option == "ip" || option == isp)) provider.Add(change);
            }
            if (!options.Contains("ipv6 name-servers auto")) disabled.Add(new(id, "ipv6 name-servers auto"));
            if (!options.Contains("no ip name-servers"))
            {
                string? source = Type("PPPoE|PPP|PPTP|L2TP|SSTP") ? "ipcp" :
                    Type("OpenVPN") ? "openvpn" : Type("IPsec|IKEv1|IKEv2|IKEv1Client|IKEv2Client") ? "ipsec" :
                    mobile ? "mobile" : options.Contains("ip address dhcp") ? "ip dhcp client" : null;
                if (source != null && !options.Contains($"no {source} name-servers"))
                    changes.Add(new(id, $"{source} name-servers"));
                // Адрес и приоритет WireGuard не означают получение DNS от пира.
                // Привязанные вручную серверы обрабатываются отдельно ниже.
                if (options.Contains("ip name-servers") || source == null && !Type("Wireguard") && options.Any(o =>
                    o.StartsWith("ip address ", StringComparison.Ordinal) || o.StartsWith("ip global", StringComparison.Ordinal)))
                    changes.Add(new(id, "ip name-servers"));
            }
            if (options.Contains("ipv6 name-servers auto")) changes.Add(new(id, "ipv6 name-servers auto"));
        }
        foreach (var server in servers)
        {
            var key = StaticKey(server);
            if (!external.Contains(key.Interface) || changes.Any(change => change.StaticServer != null &&
                StaticKey(change.StaticServer) == key)) throw Unsupported();
            changes.Add(new(key.Interface, "", server));
        }
        if (restore != null)
        {
            if (servers.Count != 0 || restore.Distinct().Count() != restore.Count) throw Unsupported();
            changes.Clear();
            foreach (var change in restore)
            {
                if (change == null || !external.Contains(change.Interface)) throw Unsupported();
                if (change.StaticServer is { } server)
                {
                    if (change.Option != "" || StaticKey(server).Interface != change.Interface) throw Unsupported();
                }
                else if (!disabled.Contains(change)) throw Unsupported();
                changes.Add(change);
            }
        }
        baseline = new RouterClient.ConfigurationState(Normalize(draft.Baseline, restore?.Count ?? 0) ?? throw Unsupported());
    }

    private (string Interface, string Address) StaticKey(string line)
    {
        var match = Server.Match(line);
        if (!match.Success || !names.TryGetValue(match.Groups[3].Value, out var id) || id.Length == 0 ||
            !IPAddress.TryParse(match.Groups[2].Value, out var ip) || ip.ToString() != match.Groups[2].Value ||
            (match.Groups[1].Value == "ip") != (ip.AddressFamily == AddressFamily.InterNetwork)) throw Unsupported();
        return (id, ip.ToString());
    }

    // Читаем только верхний уровень интерфейса, без вложенных настроек пиров и других секций.
    private static IEnumerable<(int Index, string? Id, string Line)> Lines(string[] lines)
    {
        string? id = null;
        int indent = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!char.IsWhiteSpace(line[0]))
            {
                id = line.StartsWith("interface ", StringComparison.Ordinal) ? line[10..].Trim() : null;
                indent = 0;
                if (line.StartsWith("ip name-server ", StringComparison.Ordinal) ||
                    line.StartsWith("ipv6 name-server ", StringComparison.Ordinal))
                    yield return (i, null, line.TrimEnd());
            }
            else if (id != null)
            {
                int depth = line.Length - line.TrimStart().Length;
                if (indent == 0) indent = depth;
                if (depth == indent) yield return (i, id, Canonical(line.Trim()));
            }
        }
    }

    internal static string Canonical(string line)
    {
        if (line is "ipv6 no name-servers auto" or "ipv6 no name-servers" or "no ipv6 name-servers")
            return "no ipv6 name-servers auto";
        const string suffix = " no name-servers";
        return line.EndsWith(suffix, StringComparison.Ordinal) ? "no " + line[..^suffix.Length] + " name-servers" : line;
    }

    // Проверяем только выполненный префикс плана. Остальные строки сравниваем с исходным снимком.
    private string? Normalize(string config, int applied)
    {
        if (changes.Count == 0) return config;
        var lines = config.ReplaceLineEndings("\n").Split('\n');
        var seen = new bool[changes.Count];
        foreach (var (n, id, line) in Lines(lines))
        {
            if (id == null)
            {
                var key = StaticKey(line);
                int index = changes.FindIndex(item => item.StaticServer != null && StaticKey(item.StaticServer) == key);
                if (index < 0 || seen[index] || index < applied) return null;
                seen[index] = true;
                lines[n] = "";
                continue;
            }
            bool negative = line.StartsWith("no ", StringComparison.Ordinal);
            var keyOption = negative ? line[3..] : line;
            int pos = changes.FindIndex(item => item.Interface == id && item.Option == keyOption);
            if (pos < 0) continue;
            if (seen[pos] || negative != (pos < applied)) return null;
            seen[pos] = true;
            lines[n] = "";
        }
        for (int i = 0; i < changes.Count; i++)
        {
            var item = changes[i];
            bool removed = item.StaticServer != null || item.Option == "ipv6 name-servers auto";
            if (!seen[i] && (removed ? i >= applied : i < applied)) return null;
        }
        return string.Join('\n', lines);
    }

    internal bool Matches(string config, int count)
    {
        var normalized = Normalize(config, count);
        return normalized != null && baseline.Matches(normalized);
    }

    internal bool MatchesRestored(string config, string expected)
    {
        var original = Normalize(expected, changes.Count);
        var actual = Normalize(config, 0);
        return original != null && actual != null && new RouterClient.ConfigurationState(original).Matches(actual);
    }
}
