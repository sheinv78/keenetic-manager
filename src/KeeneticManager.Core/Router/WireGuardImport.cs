using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace KeeneticManager.Core.Router;

public enum WireGuardFileError { Incomplete, InvalidLine, UnsupportedField, DuplicateField, InvalidValue, TooLarge, AscIncomplete, AscOverlap }

public sealed class WireGuardFileException(int line, WireGuardFileError kind, string? field = null)
    : FormatException("Invalid or unsupported WireGuard client profile.")
{
    public int Line { get; } = line;
    public WireGuardFileError Kind { get; } = kind;
    public string? Field { get; } = field;
}

public sealed class WireGuardImport
{
    public const int MaxFileBytes = 256 * 1024;
    internal sealed class Step(string purpose, string command, string? preview = null)
    {
        internal string Purpose => purpose;
        internal string Command => command;
        internal string Preview => preview ?? command;
    }

    private readonly Dictionary<string, string> fields = new(StringComparer.OrdinalIgnoreCase);
    public string Name { get; }
    public bool Enable { get; }
    public string Address => fields["Address"];
    public string Endpoint => fields["Endpoint"];
    public string? Dns { get; private set; }
    public IReadOnlyList<string> AllowedNetworks { get; private set; } = [];
    internal string PeerKey => fields["PublicKey"];
    internal WireGuardAsc? Asc { get; private set; }
    public int InternetPriority { get; internal set; }
    public bool MayBecomePrimary { get; internal set; }
    public bool IgnoreDns { get; internal set; }
    private WireGuardImport(string name, bool enable) { Name = name; Enable = enable; }

    internal static WireGuardImport Parse(string text, string name, bool enable)
    {
        if (text.Length > MaxFileBytes) throw new WireGuardFileException(0, WireGuardFileError.TooLarge);
        var profile = new WireGuardImport(name, enable);
        var dnsServers = new List<string>();
        using var reader = new StringReader(text);
        int section = 0, number = 0;
        while (reader.ReadLine() is { } raw)
        {
            number++;
            var line = raw.Split('#', 2)[0].Trim();
            if (line.Length == 0) continue;
            if (section == 0 && line.Equals("[Interface]", StringComparison.OrdinalIgnoreCase)) { section = 1; continue; }
            if (section == 1 && line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase)) { section = 2; continue; }
            int equals = line.IndexOf('=');
            if (equals <= 0) throw new WireGuardFileException(number, WireGuardFileError.InvalidLine);
            string key = line[..equals].Trim(), value = line[(equals + 1)..].Trim();
            // У ключа Base64 без имени поля тоже есть знак «=». Не показываем такие строки в сообщениях.
            if (key.Length > 24 || !char.IsAsciiLetter(key[0]) || !key.All(char.IsAsciiLetterOrDigit))
                throw new WireGuardFileException(number, WireGuardFileError.InvalidLine);
            var field = key.ToLowerInvariant();
            if (section == 1 && WireGuardAsc.IsField(field))
            {
                (profile.Asc ??= new()).Add(key, value, number);
                continue;
            }
            if (section == 1 && field == "dns")
            {
                foreach (var server in value.Split(',', StringSplitOptions.TrimEntries))
                {
                    if (!IPAddress.TryParse(server, out var ip) || ip.ToString() != server)
                        throw new WireGuardFileException(number, WireGuardFileError.InvalidValue, key);
                    dnsServers.Add(server);
                }
                continue;
            }
            if (profile.fields.ContainsKey(key))
                throw new WireGuardFileException(number, WireGuardFileError.DuplicateField, key);
            if (field == "address" && !value.Contains('/')) value += "/32";
            if (field == "persistentkeepalive" && value.Equals("off", StringComparison.OrdinalIgnoreCase)) value = "0";
            bool valid = (section, field) switch
            {
                (1, "privatekey") or (2, "publickey" or "presharedkey") => IsKey(value),
                (1, "listenport") => Integer(value, 1, 65535),
                (1, "mtu") => Integer(value, 576, 65535),
                (1, "address") => TryCidr(value, out var address, out int prefix) && prefix > 0 &&
                    !IPAddress.IsLoopback(address) && address.GetAddressBytes()[0] is > 0 and < 224,
                (2, "persistentkeepalive") => value == "0" || Integer(value, 3, 3600),
                (2, "endpoint") => IsEndpoint(value),
                (2, "allowedips") => profile.ReadNetworks(value),
                _ => throw new WireGuardFileException(number, WireGuardFileError.UnsupportedField, key)
            };
            if (!valid) throw new WireGuardFileException(number, WireGuardFileError.InvalidValue, key);
            profile.fields.Add(key, value);
        }
        if (!new[] { "PrivateKey", "Address", "PublicKey", "AllowedIPs", "Endpoint" }.All(profile.fields.ContainsKey))
            throw new WireGuardFileException(0, WireGuardFileError.Incomplete);
        if (profile.PeerKey == profile.fields["PrivateKey"] || profile.PeerKey == profile.fields.GetValueOrDefault("PresharedKey"))
            throw new WireGuardFileException(0, WireGuardFileError.Incomplete);
        profile.Asc?.Validate();
        if (dnsServers.Count > 0) profile.Dns = string.Join(", ", dnsServers);
        return profile;
    }

    private bool ReadNetworks(string value)
    {
        var networks = new HashSet<string>();
        foreach (var part in value.Split(','))
        {
            string cidr = part.Trim();
            if (!TryCidr(cidr, out var address, out var prefix) || !IPNetwork.TryParse(cidr, out var network) ||
                !network.BaseAddress.Equals(address)) return false;
            networks.Add($"{address}/{prefix}");
        }
        AllowedNetworks = networks.Order(StringComparer.Ordinal).ToArray();
        return true;
    }

    private static bool IsEndpoint(string value)
    {
        var parts = value.Split(':');
        return parts.Length == 2 && Integer(parts[1], 1, 65535) && parts[0].Length is > 0 and <= 253 &&
            parts[0].All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') &&
            Uri.CheckHostName(parts[0]) is UriHostNameType.Dns or UriHostNameType.IPv4;
    }

    private static bool IsKey(string value)
    {
        Span<byte> bytes = stackalloc byte[32];
        return value.Length == 44 && Convert.TryFromBase64String(value, bytes, out int length) && length == 32 &&
            bytes.ContainsAnyExcept((byte)0) && Convert.ToBase64String(bytes) == value;
    }

    private static bool Integer(string value, int min, int max) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max &&
        n.ToString(CultureInfo.InvariantCulture) == value;

    private static bool TryCidr(string value, out IPAddress address, out int prefix)
    {
        address = IPAddress.None;
        prefix = 0;
        var parts = value.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != parts[0] || !Integer(parts[1], 0, 32)) return false;
        address = ip;
        prefix = int.Parse(parts[1], CultureInfo.InvariantCulture);
        return true;
    }

    internal static string WithMask(string cidr)
    {
        var parts = cidr.Split('/');
        int prefix = int.Parse(parts[1], CultureInfo.InvariantCulture);
        Span<byte> mask = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(mask, prefix == 0 ? 0u : uint.MaxValue << (32 - prefix));
        return $"{parts[0]} {new IPAddress(mask)}";
    }

    internal IEnumerable<Step> Steps()
    {
        string iface = $"interface {Name}", peer = $"{iface} wireguard peer {PeerKey}";
        yield return new("WgCreate", iface);
        yield return new("WgDown", $"{iface} down");
        yield return new("WgSecurity", $"{iface} security-level public");
        yield return new("WgAddress", $"{iface} ip address {WithMask(Address)}");
        if (IgnoreDns) yield return new("WgIgnoreDns", $"{iface} no ip name-servers");
        yield return new("WgInternet", $"{iface} ip global {InternetPriority}");
        if (Asc != null)
            yield return new("WgAsc", $"{iface} wireguard asc {Asc.Arguments(false)}", $"{iface} wireguard asc {Asc.Arguments(true)}");
        yield return new("WgPrivate", $"{iface} wireguard private-key {fields["PrivateKey"]}", $"{iface} wireguard private-key •••");
        if (fields.TryGetValue("ListenPort", out var port)) yield return new("WgListen", $"{iface} wireguard listen-port {port}");
        if (fields.TryGetValue("MTU", out var mtu)) yield return new("WgMtu", $"{iface} ip mtu {mtu}");
        yield return new("WgPeer", peer);
        yield return new("WgEndpoint", $"{peer} endpoint {Endpoint}");
        if (fields.TryGetValue("PresharedKey", out var psk))
            yield return new("WgPsk", $"{peer} preshared-key {psk}", $"{peer} preshared-key •••");
        if (fields.TryGetValue("PersistentKeepalive", out var interval) && interval != "0")
            yield return new("WgKeepalive", $"{peer} keepalive-interval {interval}");
        foreach (var cidr in AllowedNetworks) yield return new("WgAllow", $"{peer} allow-ips {WithMask(cidr)}");
        if (Enable) yield return new("WgUp", $"{iface} up");
    }

    public IEnumerable<(string Purpose, string Command)> Preview => Steps().Select(s => (s.Purpose, s.Preview));

    internal string? VerifyAndRemoveInterface(string configuration, bool justCreated = false, bool beforeEnable = false)
    {
        string prefix = $"interface {Name}";
        string peerHeader = $"wireguard peer {PeerKey}";
        var expected = Steps().Where(s => s.Purpose is not ("WgCreate" or "WgPrivate" or "WgPsk" or "WgDown"))
            .Select(s => s.Command[(prefix.Length + 1)..]).ToHashSet(StringComparer.Ordinal);
        expected.Add(peerHeader);
        if (beforeEnable) expected.Remove("up");
        if (!Enable || beforeEnable) expected.Add("down");
        var other = new System.Text.StringBuilder();
        bool found = false, inside = false, peer = false;
        using var reader = new StringReader(configuration);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                inside = line.TrimEnd() == prefix;
                peer = false;
                if (inside)
                {
                    if (found) return null;
                    found = true;
                    continue;
                }
            }
            if (!inside) { other.AppendLine(line); continue; }
            var command = line.Trim();
            if (command.Length == 0) continue;
            if (command is "!" or "exit") { peer = false; continue; }
            if (justCreated)
            {
                if (command is "up" or "down" or "security-level public" or "security-level private" or "ip tcp adjust-mss pmtu") continue;
                return null;
            }
            if (command.StartsWith("wireguard peer ", StringComparison.Ordinal))
            {
                if (command.Split(" !", 2)[0] != peerHeader || !expected.Remove(peerHeader)) return null;
                peer = true;
                continue;
            }
            if (!peer && command == "wireguard private-key " + fields["PrivateKey"]) continue;
            if (peer && fields.TryGetValue("PresharedKey", out var psk) && command == "preshared-key " + psk) continue;
            if (!peer && command == "ip tcp adjust-mss pmtu") continue;
            if (peer && command.StartsWith("allow-ips ") && TryCidr(command[10..], out _, out _))
                command = "allow-ips " + WithMask(command[10..]);
            if (!peer && command.StartsWith("ip address ") && TryCidr(command[11..], out _, out _))
                command = "ip address " + WithMask(command[11..]);
            if (!expected.Remove(peer ? peerHeader + " " + command : command)) return null;
        }
        return found && (justCreated || expected.Count == 0) ? other.ToString() : null;
    }
}
