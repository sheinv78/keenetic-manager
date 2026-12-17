using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace KeeneticManager.Core.Router;

public sealed class WireGuardTunnel(string name)
{
    public string Name { get; } = name;
    public string Description { get; private set; } = "";
    private string alias = "";
    private string Title => string.IsNullOrWhiteSpace(Description) ? alias : Description;
    public string DisplayName => RouterText.ForDisplay(Title);
    public string Label => RouterText.InterfaceLabel(Name, Title);
    public string ChoiceLabel => ambiguousTitle || string.IsNullOrWhiteSpace(Title) ? Label : DisplayName;
    private bool ambiguousTitle;
    internal int DescriptionLine { get; private set; }
    internal bool CanRename => DescriptionLine >= 0 && Name.StartsWith("Wireguard", StringComparison.Ordinal);
    public bool? Enabled { get; private set; }
    public bool InternetAccess { get; private set; }
    public bool IgnoresDns { get; private set; }
    internal int StateLine { get; private set; }
    private readonly List<(uint Start, uint End)> ranges = [];
    internal List<IPAddress> Endpoints { get; } = [];

    public bool Covers(IPNetwork network)
    {
        if (network.BaseAddress.AddressFamily != AddressFamily.InterNetwork) return false;
        var (start, end) = Bounds(network);
        int low = 0, high = ranges.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (ranges[middle].End < start) low = middle + 1;
            else high = middle;
        }
        return low < ranges.Count && ranges[low].Start <= start && end <= ranges[low].End;
    }

    private static (uint Start, uint End) Bounds(IPNetwork network)
    {
        uint start = BinaryPrimitives.ReadUInt32BigEndian(network.BaseAddress.GetAddressBytes());
        return (start, start | (uint)((ulong)uint.MaxValue >> network.PrefixLength));
    }

    internal static IReadOnlyList<WireGuardTunnel> Read(string configuration)
    {
        var tunnels = new Dictionary<string, WireGuardTunnel>();
        WireGuardTunnel? current = null;
        bool peer = false;
        int number = 0, indent = 0;
        using var reader = new StringReader(configuration);
        while (reader.ReadLine() is { } line)
        {
            number++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!char.IsWhiteSpace(line[0]))
            {
                current = null;
                peer = false;
                indent = 0;
                if (!line.StartsWith("interface ", StringComparison.Ordinal)) continue;
                var name = line[10..].Trim();
                if (!name.StartsWith("Wireguard", StringComparison.OrdinalIgnoreCase) || name.Length == 9 ||
                    !name[9..].All(char.IsAsciiDigit)) continue;
                if (!tunnels.TryGetValue(name, out current)) tunnels.Add(name, current = new(name));
                else { current.Enabled = null; current.StateLine = current.DescriptionLine = -1; }
                continue;
            }
            if (current == null) continue;
            var command = line.Trim();
            int depth = line.Length - line.TrimStart().Length;
            if (indent == 0) indent = depth;
            if (depth == indent && (command == "ip global" || command.StartsWith("ip global ", StringComparison.Ordinal)))
                current.InternetAccess = true;
            if (depth == indent && ExternalDnsPlan.Canonical(command) == "no ip name-servers") current.IgnoresDns = true;
            if (depth == indent && command is "up" or "down")
            {
                current.StateLine = current.StateLine == 0 ? number : -1;
                current.Enabled = current.StateLine > 0 ? command == "up" : null;
            }
            if (command.StartsWith("wireguard peer ", StringComparison.Ordinal)) peer = true;
            else if (command is "!" or "exit") peer = false;
            else if (!peer && depth == indent && command.StartsWith("description ", StringComparison.Ordinal))
            {
                current.DescriptionLine = current.DescriptionLine == 0 ? number : -1;
                current.Description = ReadDescription(command);
            }
            else if (!peer && depth == indent && command.StartsWith("rename ", StringComparison.Ordinal))
                current.alias = command[7..].Trim().Trim('"');
            else if (peer && command.StartsWith("allow-ips ", StringComparison.Ordinal) && command.Length > 10 &&
                char.IsAsciiDigit(command[10]))
            {
                var row = RouteReport.Read(new StringReader($"ip route {command[10..]} ISP")).Routes.SingleOrDefault();
                if (row?.Parameters == "ISP") current.ranges.Add(Bounds(IPNetwork.Parse(row.Network)));
            }
            else if (peer && command.StartsWith("endpoint ", StringComparison.Ordinal) &&
                IPEndPoint.TryParse(command[9..], out var endpoint) && endpoint.AddressFamily == AddressFamily.InterNetwork)
                current.Endpoints.Add(endpoint.Address);
        }
        foreach (var group in tunnels.Values.GroupBy(t => string.IsNullOrWhiteSpace(t.Title) ? t.Name : t.DisplayName,
                     StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            foreach (var tunnel in group) tunnel.ambiguousTitle = true;
        foreach (var tunnel in tunnels.Values)
        {
            var ordered = tunnel.ranges.OrderBy(r => r.Start).ToArray();
            tunnel.ranges.Clear();
            foreach (var range in ordered)
            {
                if (tunnel.ranges.Count > 0 && range.Start <= (ulong)tunnel.ranges[^1].End + 1)
                    tunnel.ranges[^1] = (tunnel.ranges[^1].Start, Math.Max(tunnel.ranges[^1].End, range.End));
                else tunnel.ranges.Add(range);
            }
        }
        return tunnels.Values.OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
    }

    internal static string ReadDescription(string command)
    {
        var value = command[12..].Trim();
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;
    }
}
