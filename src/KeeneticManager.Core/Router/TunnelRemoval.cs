using System.Text;
using System.Text.RegularExpressions;

namespace KeeneticManager.Core.Router;

internal sealed class TunnelRemoval(WireGuardTunnel tunnel, string remaining)
{
    internal WireGuardTunnel Tunnel { get; } = tunnel;
    internal TunnelStateChange? Disable { get; } = tunnel.Enabled == true ? new(tunnel, false) : null;
    internal string Command => $"no interface {Tunnel.Name}";
    internal string Preview => Disable == null ? Command : $"{Disable.Command}\n{Command}";
    internal RouterClient.ConfigurationState Expected { get; } = new(remaining);

    internal static (string? Issue, int Count) Inspect(string configuration, string name, out TunnelRemoval? removal)
    {
        removal = null;
        var candidates = WireGuardTunnel.Read(configuration)
            .Where(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates is not [{ Enabled: not null } selected] || selected.Name != name ||
            !name.StartsWith("Wireguard", StringComparison.Ordinal) ||
            !uint.TryParse(name.AsSpan(9), out var index) || name != $"Wireguard{index}")
            return ("VpnDeleteUnknown", 0);

        // Удаляем из ожидаемого снимка только блок выбранного интерфейса вместе с его пирами.
        var rest = new StringBuilder(configuration.Length);
        var header = $"interface {name}";
        var names = new List<string> { name };
        bool inside = false, found = false;
        using var reader = new StringReader(configuration);
        while (reader.ReadLine() is { } line)
        {
            if (inside && line.TrimEnd() == "exit") { inside = false; continue; }
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                inside = line.TrimEnd() == header;
                if (inside)
                {
                    if (found) return ("VpnDeleteUnknown", 0);
                    found = true;
                }
            }
            if (!inside) { rest.AppendLine(line); continue; }
            var command = line.Trim();
            if (!command.StartsWith("rename ", StringComparison.Ordinal)) continue;
            var alias = command[7..].Trim().Trim('"');
            if (names.Count != 1 || !RouteDraft.IsInterface(alias)) return ("VpnDeleteUnknown", 0);
            names.Add(alias);
        }
        if (!found) return ("VpnDeleteUnknown", 0);

        // Проверяем и правила вне таблицы переноса, включая маршруты по умолчанию и политики.
        // Граница имени отличает Wireguard1 от Wireguard10. Описания и комментарии не задают привязки.
        var reference = new Regex(@"(?<![\w.-])(?:" + string.Join('|', names.Select(Regex.Escape)) + @")(?![\w.-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var remaining = rest.ToString();
        int routes = 0, other = 0;
        using var lines = new StringReader(remaining);
        while (lines.ReadLine() is { } line)
        {
            var command = line.TrimStart();
            if (command.StartsWith('!') || command.StartsWith("description ", StringComparison.Ordinal)) continue;
            int comment = command.IndexOf(" !", StringComparison.Ordinal);
            if (!reference.IsMatch(comment < 0 ? command : command[..comment])) continue;
            if (command.StartsWith("ip route ", StringComparison.Ordinal) ||
                command.StartsWith("ipv6 route ", StringComparison.Ordinal)) routes++;
            else other++;
        }
        // Сначала предлагаем перенести привязки, пока старый туннель ещё доступен.
        if (routes > 0) return ("VpnDeleteRoutes", routes);
        if (other > 0) return ("VpnDeleteReferences", other);
        removal = new(selected, remaining);
        return (null, 0);
    }
}
