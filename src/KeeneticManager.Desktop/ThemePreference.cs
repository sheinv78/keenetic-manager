using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Styling;

namespace KeeneticManager.Desktop;

internal sealed class ThemePreference
{
    private static readonly ThemeVariant[] Variants = [ThemeVariant.Default, ThemeVariant.Light, ThemeVariant.Dark];
    private readonly string? path;
    private int index;
    private event Action? Changed;

    internal ThemePreference(string? path = null)
    {
        this.path = path;
        if (path == null) return;
        try
        {
            if (File.Exists(path))
                index = LocalTextFile.Read(path).Trim() switch { "light" => 1, "dark" => 2, _ => 0 };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void Localize(ComboBox picker, Func<string, string> t)
    {
        picker.ItemsSource = new[] { t("ThemeSystem"), t("ThemeLight"), t("ThemeDark") };
        picker.SelectedIndex = index;
        AutomationProperties.SetName(picker, t("ThemeTitle"));
        ToolTip.SetTip(picker, t("ThemeTitle"));
    }

    internal void Attach(Window window, ComboBox picker, Func<string, string> t, Action<bool> showWarning)
    {
        void Apply()
        {
            window.RequestedThemeVariant = Variants[index];
            picker.SelectedIndex = index;
        }

        Localize(picker, t);
        Apply();
        Changed += Apply;
        window.Closed += (_, _) => Changed -= Apply;
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0 || picker.SelectedIndex == index) return;
            index = picker.SelectedIndex;
            Changed?.Invoke();
            if (path == null) return;
            try
            {
                PrivateFile.WriteText(path, index switch { 1 => "light", 2 => "dark", _ => "system" });
                showWarning(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { showWarning(true); }
        };
    }
}
