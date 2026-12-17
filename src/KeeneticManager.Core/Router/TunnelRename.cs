using System.Text;

namespace KeeneticManager.Core.Router;

public sealed record TunnelRename(WireGuardTunnel Tunnel, string Title)
{
    public string Command => $"interface {Tunnel.Name} description \"{Title}\"";

    private static bool Allowed(char c) =>
        char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' or '+' or '(' or ')' or '[' or ']' or '@';

    internal static bool Valid(string title) => title.Any(char.IsLetterOrDigit) && title.All(Allowed);

    internal static string? FromFile(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        var stem = Path.GetFileNameWithoutExtension(fileName.Replace('\\', '/'));
        var title = string.Join(' ', new string(stem.Select(c => Allowed(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return Valid(title) ? title : null;
    }

    // Прошивка сама выбирает положение описания и может записать кириллицу в виде \xHH.
    // Убираем ровно одну проверенную строку, сохраняя для сравнения всё остальное, включая пиров.
    private static string WithoutDescription(string config, int descriptionLine)
    {
        if (descriptionLine == 0) return config;
        using var reader = new StringReader(config);
        var result = new StringBuilder(config.Length);
        int number = 0;
        while (reader.ReadLine() is { } line)
            if (++number != descriptionLine) result.AppendLine(line);
        return result.ToString();
    }

    internal RouterClient.ConfigurationState Expected(string baseline) =>
        new(WithoutDescription(baseline, Tunnel.DescriptionLine));

    internal bool Matches(string config, RouterClient.ConfigurationState expected) =>
        WireGuardTunnel.Read(config).FirstOrDefault(t => t.Name == Tunnel.Name) is { DescriptionLine: > 0 } current &&
        RouterText.ForDisplay(current.Description) == Title &&
        expected.Matches(WithoutDescription(config, current.DescriptionLine));
}
