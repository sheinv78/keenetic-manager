using System.Net;
using System.Text.RegularExpressions;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

internal sealed record ConfigSuggestion(string Text, string Label, string Detail, int Replace);
internal sealed record ConfigSection(string Name, int Line, int Count, IReadOnlyList<ConfigSection> Children);
internal sealed record ConfigFold(int StartLine, int EndLine);

internal sealed partial class ConfigurationLanguage
{
    private sealed record Command(string Text, string Usage, string Help, bool Nested = false);
    private static readonly Command[] Commands =
    [
        new("interface", "interface Wireguard0", "EdHelpInterface"),
        new("ip route", "ip route 192.0.2.0/24 Wireguard0", "EdHelpRoute"),
        new("ipv6 route", "ipv6 route 2001:db8::/64 ISP", "EdHelpRoute"),
        new("ip name-server", "ip name-server 192.0.2.53", "EdHelpDns"),
        new("dns-proxy", "dns-proxy", "EdHelpProxy"),
        new("system", "system", "EdHelpSystem"),
        new("hostname", "hostname Keenetic", "EdHelpHostname", true),
        new("description", "description \"Office\"", "EdHelpDescription", true),
        new("ip address", "ip address 192.0.2.1 255.255.255.0", "EdHelpAddress", true),
        new("ip global", "ip global 1000", "EdHelpGlobal", true),
        new("security-level", "security-level public", "EdHelpLevel", true),
        new("wireguard peer", "wireguard peer <public-key>", "EdHelpPeer", true),
        new("wireguard asc", "wireguard asc Jc Jmin Jmax S1 S2 H1 H2 H3 H4", "EdHelpAsc", true),
        new("up", "up", "EdHelpUp", true),
        new("down", "down", "EdHelpDown", true)
    ];

    [GeneratedRegex(@"(?i)(?<![\w-])((?:password|passwd|private-key|preshared-key|pre-shared-key|shared-secret|secret|psk|passphrase|wpa-psk|token|auth-key|wireguard[ \t]+asc)[ \t:=]+)[^\r\n]+")]
    private static partial Regex Secrets();

    internal static string Mask(string text) => Secrets().Replace(text, "$1••••••••");

    private readonly Func<string, string> t;
    private readonly Dictionary<string, string> interfaces = new(StringComparer.OrdinalIgnoreCase);
    internal bool IsInterface(string word) => interfaces.ContainsKey(word);
    internal List<ConfigFold> Folds { get; } = [];
    internal List<ConfigSection> Sections { get; } = [];
    internal Dictionary<int, string> Errors { get; } = [];

    internal ConfigurationLanguage(string text, Func<string, string> translate)
    {
        t = translate;
        var groups = new Dictionary<string, (int First, int Count, List<ConfigSection> Children)>();
        var blocks = new Stack<(int Indent, int Line)>();
        string? current = null;
        int number = 0, last = 0, routeStart = 0;
        void FinishBlocks(int indent)
        {
            while (blocks.TryPeek(out var block) && block.Indent >= indent)
            {
                blocks.Pop();
                if (last > block.Line) Folds.Add(new(block.Line, last));
            }
        }
        void FinishRoutes()
        {
            if (routeStart > 0 && last > routeStart) Folds.Add(new(routeStart, last));
            routeStart = 0;
        }

        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            number++;
            var line = raw.TrimStart();
            if (line.Length == 0) continue;
            int indent = raw.Length - line.Length;
            FinishBlocks(indent);
            bool route = indent == 0 && (line.StartsWith("ip route ") || line.StartsWith("ipv6 route "));
            if (!route) FinishRoutes();
            else if (routeStart == 0) routeStart = number;
            last = number;
            if (indent == 0) current = null;
            if (line[0] is '!' or '#') continue;
            if (!route) blocks.Push((indent, number));
            var words = line.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
            if (indent == 0)
            {
                var group = words[0] switch
                {
                    "interface" => "EdInterfaces",
                    "dns-proxy" or "dns" => "EdDns",
                    "ip" or "ipv6" when route => "EdRoutes",
                    "ip" when words.ElementAtOrDefault(1) == "name-server" => "EdDns",
                    "ip" when words.ElementAtOrDefault(1) == "dhcp" => "DHCP",
                    "access-list" or "firewall" => "EdFirewall",
                    "system" => "EdSystem",
                    _ => "EdOther"
                };
                if (words[0] == "interface")
                {
                    if (words.Length == 2 && RouteDraft.IsInterface(words[1]))
                    {
                        current = words[1];
                        interfaces[current] = current;
                    }
                    else if (words.Length == 1) Errors[number] = t("EdBadInterface");
                }
                if (!groups.TryGetValue(group, out var entry)) entry = (number, 0, []);
                entry.Count++;
                if (current != null) entry.Children.Add(new(current, number, 0, []));
                groups[group] = entry;
            }
            else if (current != null && line.StartsWith("description ", StringComparison.Ordinal))
                interfaces[current] = RouterText.InterfaceLabel(current, Mask(line[12..].Trim().Trim('"')));
            if (words is ["ip", "route", ..] && (words.Length < 4 ||
                !RouteReport.TryReadDestination(words[2], words[3], out _, out _)))
                Errors[number] = t("EdBadRoute");
            if (words is ["ip", "address", ..] && (words.Length < 3 ||
                char.IsAsciiDigit(words[2][0]) && !ValidAddress(words)))
                Errors[number] = t("EdBadAddress");
        }
        FinishBlocks(-1);
        FinishRoutes();
        Folds.Sort((a, b) => a.StartLine.CompareTo(b.StartLine));
        foreach (var (key, rows) in groups)
        {
            var children = rows.Children.Select(r => r with { Name = interfaces[r.Name] }).ToArray();
            Sections.Add(new(key == "DHCP" ? key : t(key), rows.First, rows.Count, children));
        }
    }

    private static bool ValidAddress(string[] words)
    {
        var parts = words[2].Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.ToString() != parts[0]) return false;
        if (parts.Length == 2) return byte.TryParse(parts[1], out byte prefix) && prefix <= 32;
        if (words.Length < 4) return false;
        string mask = words[3].Split((char[]?)null, 2)[0];
        return RouteReport.TryReadDestination("0.0.0.0", mask + " ISP", out _, out var exit) && exit == "ISP";
    }

    internal string? Help(string line)
    {
        line = line.TrimStart();
        var command = Commands.FirstOrDefault(c => line.Equals(c.Text, StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith(c.Text + " ", StringComparison.OrdinalIgnoreCase));
        return command == null ? null : t(command.Help) + "\n" + command.Usage;
    }

    internal IEnumerable<ConfigSuggestion> Suggest(string before, string? parent = null)
    {
        string line = before.TrimStart().Replace('\t', ' ');
        string partial = line[(line.LastIndexOf(' ') + 1)..];
        var words = line[..(line.Length - partial.Length)].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words is ["interface"] or ["ip" or "ipv6", "route", _] or ["ip", "route", _, _] &&
            (words.Length < 4 || IPAddress.TryParse(words[3], out _)))
        {
            foreach (var (name, label) in interfaces)
                if (name.StartsWith(partial, StringComparison.OrdinalIgnoreCase))
                    yield return new(name, label, t("EdHelpInterface"), partial.Length);
            yield break;
        }
        foreach (var cmd in Commands)
        {
            if (cmd.Nested != (before.Length > line.Length) || !cmd.Text.StartsWith(line, StringComparison.OrdinalIgnoreCase)) continue;
            if (cmd.Nested && parent != null && parent != (cmd.Text == "hostname" ? "system" : "interface")) continue;
            string start = cmd.Text[(line.Length - partial.Length)..];
            yield return new(start, cmd.Text, t(cmd.Help) + "\n" + cmd.Usage, partial.Length);
        }
    }
}
