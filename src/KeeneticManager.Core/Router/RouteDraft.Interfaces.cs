namespace KeeneticManager.Core.Router;

public sealed partial class RouteDraft
{
    private sealed class InterfaceInfo(string name)
    {
        public string? Description;
        public string? Alias;
        public bool Global;
        public int? Priority;
        public bool Public;
        public bool Addressed;
        public string Label => RouterText.InterfaceLabel(name, string.IsNullOrWhiteSpace(Description) ? Alias : Description);
        public bool IsOutbound => Global || Public && Addressed || IsTunnelOrDialUp(name);

        private static readonly string[] TunnelTypes =
            ["Wireguard", "OpenVPN", "PPTP", "L2TP", "SSTP", "IPsec", "IKEv1", "IKEv2", "IKEv1Client", "IKEv2Client", "VPN"];

        public static bool IsTunnelOrDialUp(string id) => IsTunnel(id) || IsDialUp(id);
        public static bool IsDialUp(string id) => Matches(id, "PPPoE") || Matches(id, "PPP");
        public static bool IsTunnel(string id) => TunnelTypes.Any(type => Matches(id, type));
        private static bool Matches(string id, string type) =>
            id.StartsWith(type, StringComparison.OrdinalIgnoreCase) && id[type.Length..].All(char.IsAsciiDigit);
    }

    public static bool IsDialUpInterface(string name) => InterfaceInfo.IsDialUp(name);
    public static bool IsTunnelInterface(string name) => InterfaceInfo.IsTunnel(name);

    public IEnumerable<string> ServiceTunnels => OutboundInterfaces.Where(InterfaceInfo.IsTunnel);
    public IEnumerable<string> ServiceProviders => OutboundInterfaces.Where(name => !InterfaceInfo.IsTunnel(name));

    public IReadOnlyList<string> GetExitChoices(bool showAll = false, string? current = null)
    {
        var choices = showAll ? Interfaces : OutboundInterfaces;
        if (Address == null && (showAll || Interfaces.Count == 0))
        {
            // В файле из одних команд ip route нет описаний интерфейсов.
            var referenced = Report.Routes
                .Select(route => (route.Network, Exit: route.Fields.Exit.Split(' ')[^1]))
                .Where(route => IsInterface(route.Exit) &&
                    (showAll || route.Network == "0.0.0.0/0" || InterfaceInfo.IsTunnelOrDialUp(route.Exit)))
                .Select(route => route.Exit);
            choices = choices.Concat(referenced).Distinct().Order().ToArray();
        }

        // Нестандартный выход сохраняем только в редактируемой привязке.
        return !string.IsNullOrEmpty(current) && !choices.Contains(current) ? [.. choices, current] : choices;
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
            {
                current.Global = true;
                if (command.Length > 10 && int.TryParse(command[10..], out int priority) && priority is > 0 and < 65535)
                    current.Priority = priority;
            }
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
