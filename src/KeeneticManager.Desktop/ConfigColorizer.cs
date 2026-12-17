using System.Text.RegularExpressions;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace KeeneticManager.Desktop;

internal sealed partial class ConfigColorizer : DocumentColorizingTransformer
{
    // Match whole strings before comment markers inside them.
    [GeneratedRegex("""[!#].*|"(?:\\.|[^"\\])*"|[^\s!#"]+""")]
    private static partial Regex Tokens();

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ip", "ipv6", "route", "address", "interface", "description", "rename", "global", "no", "security-level",
        "wireguard", "peer", "endpoint", "allow-ips", "asc", "name-server", "name-servers", "mtu", "auto", "metric",
        "up", "down", "default", "system", "hostname", "dns-proxy", "dhcp", "private-key", "preshared-key", "exit"
    };

    private static readonly IBrush[] Light = Palette("#223648", "#6F3AC0", "#006EAF", "#027061", "#99601A",
        "#697C88", "#FDE4E6", "#D9F4EA", "#E3EDFA", "#B1243A");
    private static readonly IBrush[] Dark = Palette("#D8E6EE", "#C6A6FF", "#73CBFF", "#63D9C2", "#F6C17C",
        "#91A6B2", "#532B38", "#133F39", "#223F58", "#FF91A5");
    private static IBrush[] Palette(params string[] colors) => colors.Select(Brush.Parse).ToArray();
    private IBrush[] colors = Light;
    internal ConfigurationLanguage? Language { get; set; }
    internal bool Comparing { get; set; }

    internal static ConfigColorizer Install(TextEditor editor, bool dark)
    {
        var syntax = new ConfigColorizer();
        editor.TextArea.TextView.LineTransformers.Add(syntax);
        syntax.Theme(editor, dark);
        return syntax;
    }

    internal void Theme(TextEditor editor, bool dark)
    {
        colors = dark ? Dark : Light;
        editor.Foreground = colors[0];
        editor.Background = Brush.Parse(dark ? "#15222E" : "#FFFFFF");
        editor.LineNumbersForeground = colors[5];
        editor.TextArea.TextView.Redraw();
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (line.Length == 0) return;
        var text = CurrentContext.Document.GetText(line);
        bool error = Language?.Errors.ContainsKey(line.LineNumber) == true;
        if (Comparing || error)
        {
            int tint = error || text[0] == '-' ? 6 : text[0] == '+' ? 7 : 8;
            ChangeLinePart(line.Offset, line.EndOffset, part =>
            {
                part.TextRunProperties.SetBackgroundBrush(colors[tint]);
                if (error) part.TextRunProperties.SetTextDecorations(TextDecorations.Underline);
            });
        }
        int index = 0;
        foreach (Match match in Tokens().Matches(text))
        {
            var token = match.Value;
            int color = token[0] switch
            {
                '!' or '#' => 5,
                '"' => 4,
                _ when Keywords.Contains(token) => 1,
                _ when char.IsAsciiDigit(token[0]) || token.Contains(':') => 2,
                _ when Language?.IsInterface(token) == true || token.StartsWith("Wireguard") => 3,
                _ => index == 0 ? 1 : 0
            };
            if (color != 0 || error)
                ChangeLinePart(line.Offset + match.Index, line.Offset + match.Index + match.Length,
                    part => part.TextRunProperties.SetForegroundBrush(colors[error ? 9 : color]));
            index++;
        }
    }
}
