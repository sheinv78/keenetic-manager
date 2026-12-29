using System.Security.Cryptography;
using System.Text;

namespace KeeneticManager.Core.Router;

internal sealed record PendingTunnel(string Operation, string Name, string Fingerprint, bool IgnoreDns,
    bool HasDescription = false, string? Caption = null, string JournalSteps = "", bool NeedsSetup = false,
    int PolicyExclusions = 0)
{
    internal string Label => Caption ?? Name;
    internal string RemoveCommand => $"no interface {Name}";
    internal bool RecordedImport => JournalSteps.Length != 0;

    // Отличаем импорт от других операций без маршрутов. В журнале нет конфигурации и команд.
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string ImportTag(WireGuardImport import) =>
        $"wg:{Hash(import.Name)}:{Hash(WireGuardImport.WithMask(import.Address))}:{Hash(import.PeerKey)}";

    internal static PendingTunnel? Detect(string operation, string steps, string saved, string running)
    {
        var known = WireGuardTunnel.Read(saved).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = WireGuardTunnel.Read(running).Where(t => !known.Contains(t.Name)).ToArray();
        if (added is not [{ Enabled: false, CanRename: true } tunnel]) return null;
        var tag = steps.Split(':');
        if (steps.Length != 0 && (tag.Length != 4 || tag[0] != "wg" || tag[1] != Hash(tunnel.Name))) return null;

        // Вне единственного нового интерфейса должны остаться исходные настройки целиком.
        var rest = new StringBuilder(running.Length);
        using var reader = new StringReader(running);
        string header = $"interface {tunnel.Name}";
        var initial = new WireGuardImport.CreationDefaults();
        bool onlyDefaults = steps.Length != 0;
        bool inside = false, hasAddress = false, hasPeer = false;
        while (reader.ReadLine() is { } line)
        {
            if (line.Length != 0 && !char.IsWhiteSpace(line[0]))
                inside = line.TrimEnd() == header;
            if (!inside) { rest.AppendLine(line); continue; }
            if (steps.Length == 0) continue;
            // Импорт мог прерваться раньше настройки адреса или пира. Уже записанные поля должны совпасть.
            var command = line.Trim();
            if (onlyDefaults && command != header && command is not ("" or "!" or "exit"))
                onlyDefaults = initial.Accept(command);
            if (command.StartsWith("ip address ", StringComparison.Ordinal))
            {
                var address = command[11..];
                if (WireGuardImport.TryCidr(address, out _, out _)) address = WireGuardImport.WithMask(address);
                if (hasAddress || tag[2] != Hash(address)) return null;
                hasAddress = true;
            }
            if (command.StartsWith("wireguard peer ", StringComparison.Ordinal))
            {
                if (hasPeer || tag[3] != Hash(command[15..].Split(" !", 2)[0])) return null;
                hasPeer = true;
            }
        }
        // Для старого журнала и неполного импорта недостаточно данных, чтобы связать
        // появившиеся запреты с новым глобальным интерфейсом.
        var newGlobal = hasAddress && hasPeer && tunnel.InternetAccess ? tunnel.Name : null;
        if (!new RouterClient.ConfigurationState(saved).MatchesImportRemainder(rest.ToString(), newGlobal,
                out _, out var exclusions)) return null;
        return new(operation, tunnel.Name, new RouterClient.ConfigurationState(running).Fingerprint(),
            tunnel.IgnoresDns, tunnel.DescriptionLine > 0, tunnel.Label, steps, onlyDefaults && initial.CanContinue,
            exclusions);
    }
}
