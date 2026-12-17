using System.Text;

namespace KeeneticManager.Core.Router;

public sealed record TunnelStateChange(WireGuardTunnel Tunnel, bool Enable)
{
    private string State => Enable ? "up" : "down";
    public string Command => $"interface {Tunnel.Name} {State}";

    internal RouterClient.ConfigurationState Expected(string baseline)
    {
        var result = new StringBuilder(baseline.Length);
        using var reader = new StringReader(baseline);
        int number = 0;
        while (reader.ReadLine() is { } line)
        {
            if (++number == Tunnel.StateLine)
                result.Append(line.AsSpan(0, line.Length - line.TrimStart().Length)).AppendLine(State);
            else result.AppendLine(line);
        }
        return new(result.ToString());
    }
}
