using System.Text;
using System.Text.RegularExpressions;

namespace KeeneticManager.Core.Router;

internal readonly record struct TunnelRemovalCheck(string? Issue, int Count = 0, SnapshotLocation? First = null);

// Сообщения о чтении и ожидании не должны попадать в журнал отправленных команд.
internal enum TunnelStage
{
    CheckSettings, CheckAccess, SaveOriginal, CheckTimer, CheckOriginal, Disable, CheckDisabled,
    Remove, CheckRemoval, SaveResult, Confirm, CheckSaved, Restore
}

internal sealed class TunnelRemoval(WireGuardTunnel tunnel, string remaining, int policyExclusions)
{
    internal WireGuardTunnel Tunnel { get; } = tunnel;
    internal int PolicyExclusions { get; } = policyExclusions;
    internal TransferProtection Protection { get; set; }
    internal TunnelStateChange? Disable { get; } = tunnel.Enabled == true ? new(tunnel, false) : null;
    internal string Command => $"no interface {Tunnel.Name}";
    internal string Preview => Disable == null ? Command : $"{Disable.Command}\n{Command}";
    internal RouterClient.ConfigurationState Expected { get; } = new(remaining);

    // У туннеля с выходом в Интернет может не быть явных маршрутов. На карточке и после переноса
    // отмечаем только туннели без этой роли и без ссылок в проверенном снимке.
    internal static bool IsUnbound(RouteDraft snapshot, WireGuardTunnel tunnel) =>
        snapshot.InitialDifference == null && !tunnel.InternetAccess &&
        FindTunnel(snapshot.Tunnels, tunnel.Name) == tunnel &&
        CheckReferences(snapshot.Baseline, tunnel.Name, out _).Issue == null;

    internal static TunnelRemovalCheck Inspect(string configuration, string name, out TunnelRemoval? removal)
    {
        removal = null;
        var tunnel = FindTunnel(WireGuardTunnel.Read(configuration), name);
        if (tunnel == null) return new("VpnDeleteUnknown");
        var exclusions = FindPolicyExclusions(configuration, name);
        var result = CheckReferences(configuration, name, out var remaining, exclusions);
        if (result.Issue == null) removal = new(tunnel, remaining, exclusions.Count);
        return result;
    }

    private static WireGuardTunnel? FindTunnel(IReadOnlyList<WireGuardTunnel> tunnels, string name)
    {
        var candidates = tunnels.Where(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (candidates is not [{ Enabled: not null } selected] || selected.Name != name ||
            !name.StartsWith("Wireguard", StringComparison.Ordinal) ||
            !uint.TryParse(name.AsSpan(9), out var index) || name != $"Wireguard{index}")
            return null;
        return selected;
    }

    // В явном плане удаления ожидаем, что Keenetic сам уберёт запреты вместе с интерфейсом.
    // Не меняем политику отдельной командой: до удаления запрет должен оставаться в силе.
    private static HashSet<int> FindPolicyExclusions(string configuration, string name)
    {
        var exclusion = $"    no permit global {name}";
        if (!configuration.Contains(exclusion, StringComparison.Ordinal)) return [];

        var policies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = new HashSet<int>();
        bool inPolicy = false;
        int number = 0, pending = 0;
        using var reader = new StringReader(configuration);
        while (reader.ReadLine() is { } raw)
        {
            number++;
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            if (!char.IsWhiteSpace(line[0]))
            {
                if (inPolicy && pending != 0 && line is "!" or "exit") lines.Add(pending);
                pending = 0;
                inPolicy = RouterClient.ConfigurationState.NamedSection(line, "ip policy ");
                if (inPolicy && !policies.Add(line)) return [];
                continue;
            }
            if (!inPolicy) continue;
            // Только одна точная команда первого уровня в однозначно ограниченном блоке.
            if (line.Length <= 4 || !line.StartsWith("    ", StringComparison.Ordinal) ||
                char.IsWhiteSpace(line[4]) || line is "    exit" or "    !")
                inPolicy = false;
            else if (line == exclusion)
            {
                if (pending != 0) return [];
                pending = number;
            }
        }
        return lines;
    }

    private static TunnelRemovalCheck CheckReferences(string configuration, string name, out string remaining,
        HashSet<int>? exclusions = null)
    {
        remaining = "";
        // Находим блок выбранного интерфейса вместе с его пирами.
        var header = $"interface {name}";
        var names = new List<string> { name };
        int number = 0, start = 0, end = 0;
        bool inside = false;
        using var reader = new StringReader(configuration);
        while (reader.ReadLine() is { } line)
        {
            number++;
            if (inside && line.TrimEnd() == "exit") { end = number; inside = false; continue; }
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                inside = line.TrimEnd() == header;
                if (inside)
                {
                    if (start != 0) return new("VpnDeleteUnknown");
                    start = number;
                }
            }
            if (!inside) continue;
            end = number;
            var command = line.Trim();
            if (!command.StartsWith("rename ", StringComparison.Ordinal)) continue;
            var alias = command[7..].Trim().Trim('"');
            if (names.Count != 1 || !RouteDraft.IsInterface(alias)) return new("VpnDeleteUnknown");
            names.Add(alias);
        }
        if (start == 0) return new("VpnDeleteUnknown");

        // Проверяем и правила вне таблицы переноса, включая маршруты по умолчанию и политики.
        // Граница имени отличает Wireguard1 от Wireguard10. Описания и комментарии не задают привязки.
        var reference = new Regex(@"(?<![\w.-])(?:" + string.Join('|', names.Select(Regex.Escape)) + @")(?![\w.-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // Считаем строки исходного снимка, включая блок туннеля. Для карточки оставляем
        // только номер строки и известные названия команд, без имён и значений.
        var rest = new StringBuilder(configuration.Length);
        number = 0;
        int routes = 0, other = 0;
        SnapshotLocation? firstRoute = null, firstOther = null;
        string? section = null;
        using var lines = new StringReader(configuration);
        while (lines.ReadLine() is { } line)
        {
            number++;
            if (number >= start && number <= end) { section = null; continue; }
            if (exclusions?.Contains(number) == true) continue;
            rest.AppendLine(line);
            var command = line.TrimStart();
            if (command.Length > 0 && command.Length == line.Length)
                section = command.StartsWith('!') || command.TrimEnd() == "exit" ? null : command;
            if (command.StartsWith('!') || command.StartsWith("description ", StringComparison.Ordinal)) continue;
            int comment = command.IndexOf(" !", StringComparison.Ordinal);
            if (!reference.IsMatch(comment < 0 ? command : command[..comment])) continue;
            if (command.StartsWith("ip route ", StringComparison.Ordinal) ||
                command.StartsWith("ipv6 route ", StringComparison.Ordinal))
            {
                routes++;
                firstRoute ??= Location();
            }
            else
            {
                other++;
                firstOther ??= Location();
            }

            SnapshotLocation Location()
            {
                var label = RouterClient.ConfigurationState.CommandLabel(command);
                if (section != null && command.Length < line.Length)
                    label = RouterClient.ConfigurationState.CommandLabel(section) + " › " + label;
                return new(number, label);
            }
        }
        // Сначала предлагаем перенести привязки, пока старый туннель ещё доступен.
        if (routes > 0) return new("VpnDeleteRoutes", routes, firstRoute);
        if (other > 0) return new("VpnDeleteReferences", other, firstOther);
        remaining = rest.ToString();
        return default;
    }
}
