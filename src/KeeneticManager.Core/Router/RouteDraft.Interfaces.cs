namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    private sealed class InterfaceInfo(string name)
    {
        public string? Description;
        public string? Alias;
        public bool Global;
        public bool Public;
        public bool Addressed;
        public string Label => (Description ?? Alias) is { Length: > 0 } title && title != name
            ? $"{title} ({name})" : name;
        public bool IsOutbound => Global || Public && Addressed || IsTunnelOrDialUp(name);

        private static readonly string[] Types =
            ["Wireguard", "OpenVPN", "PPTP", "L2TP", "SSTP", "IPsec", "IKEv2", "PPPoE", "PPP", "VPN"];

        private static bool IsTunnelOrDialUp(string id) => Types.Any(type =>
            id.StartsWith(type, StringComparison.OrdinalIgnoreCase) && id[type.Length..].All(char.IsAsciiDigit));
    }

    private static Dictionary<string, InterfaceInfo> ReadInterfaces(string baseline, RouteReport report)
    {
        var exits = new Dictionary<string, InterfaceInfo>();
        InterfaceInfo? current = null;
        int indent = 0;
        using var reader = new StringReader(baseline);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!char.IsWhiteSpace(line[0]))
            {
                current = null;
                indent = 0;
                if (!line.StartsWith("interface ", StringComparison.Ordinal)) continue;
                var name = line[10..].Trim();
                if (!IsInterface(name)) continue;
                if (!exits.TryGetValue(name, out current)) exits.Add(name, current = new(name));
                continue;
            }
            if (current == null) continue;
            var command = line.TrimStart();
            // Описание вложенного узла WireGuard не является названием интерфейса.
            if (indent == 0) indent = line.Length - command.Length;
            if (line.Length - command.Length != indent) continue;
            command = command.TrimEnd();
            if (command.StartsWith("description ", StringComparison.Ordinal))
                current.Description = command[12..].Trim().Trim('"');
            else if (command.StartsWith("rename ", StringComparison.Ordinal))
                current.Alias = command[7..].Trim().Trim('"');
            else if (command == "ip global" || command.StartsWith("ip global ", StringComparison.Ordinal))
                current.Global = true;
            else if (command == "security-level public") current.Public = true;
            else if (command.StartsWith("ip address ", StringComparison.Ordinal)) current.Addressed = true;
        }

        var defaults = report.Routes.Where(route => route.Network == "0.0.0.0/0")
            .Select(route => route.Fields.Exit.Split(' ')[^1]).ToHashSet();
        foreach (var (name, info) in exits)
            if (defaults.Contains(name) || info.Alias != null && defaults.Contains(info.Alias))
                info.Global = true;
        return exits;
    }
}
