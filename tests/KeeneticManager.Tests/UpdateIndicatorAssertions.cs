using Avalonia.Automation;
using Avalonia.Controls;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

internal static class UpdateIndicatorAssertions
{
    internal static void AssertUpdateIndicator(this MainWindow window, string title, int lists = 0,
        bool app = false, string? firmware = null)
    {
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        var button = Find<Button>("UpdatesPageButton");
        int count = lists + (app ? 1 : 0) + (firmware == null ? 0 : 1);
        Assert.Equal(title, Find<TextBlock>("UpdatesLabel").Text);
        Assert.Equal(count == 0 ? title : $"{title} · {count}", AutomationProperties.GetName(button));
        Assert.Equal(count > 0, button.Classes.Contains("updateReady"));
        Assert.Equal(count > 0, Find<Border>("UpdatesBadge").IsVisible);
        Assert.Equal(count > 0 ? count.ToString() : "", Find<TextBlock>("UpdatesBadgeCount").Text);
        Assert.Equal(firmware != null, Find<TextBlock>("FirmwareUpdateHint").IsVisible);
        Assert.Equal(firmware == null ? "" : $"KeeneticOS {firmware}", Find<TextBlock>("FirmwareUpdateHint").Text);
        Assert.Equal(firmware != null, Find<Border>("FirmwareBadge").IsVisible);
        Assert.Equal(firmware != null, Find<Border>("FirmwarePanel").Classes.Contains("updateReady"));
        Assert.Equal(app, Find<TextBlock>("AppUpdateHint").IsVisible);
        Assert.Equal(app, Find<Border>("AppUpdateBadge").IsVisible);
        Assert.Equal(app, Find<Border>("AppUpdatePanel").Classes.Contains("updateReady"));
        Assert.Equal(lists > 0, Find<TextBlock>("ListUpdateHint").IsVisible);
        Assert.Equal(lists > 0, Find<Border>("ListUpdateBadge").IsVisible);
        Assert.Equal(lists > 0, Find<Border>("ListUpdatePanel").Classes.Contains("updateReady"));
        var appHint = Find<TextBlock>("AppUpdateHint").Text;
        var listHint = Find<TextBlock>("ListUpdateHint").Text;
        if (app) Assert.StartsWith("Keenetic Manager ", appHint);
        else Assert.Equal("", appHint);
        if (lists > 0) Assert.EndsWith($" · {lists}", listHint);
        else Assert.Equal("", listHint);
        Assert.Equal(string.Join("\n", new[] { Find<TextBlock>("FirmwareUpdateHint").Text, appHint, listHint }
            .Where(s => !string.IsNullOrEmpty(s))), AutomationProperties.GetHelpText(button));
    }
}
