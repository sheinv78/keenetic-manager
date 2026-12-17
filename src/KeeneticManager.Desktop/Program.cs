using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace KeeneticManager.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Contains("--check-startup")) return Run(args);
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(directory)));
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\KeeneticManager-" + id, out bool first);
        if (!first) { activation.Set(); return 0; }
        // Установщик ждёт завершения приложения, включая работу в трее.
        using var running = new Mutex(false, @"Local\KeeneticManager.Desktop.Running");
        Activation = activation;
        return Run(args);
    }

    internal static EventWaitHandle? Activation { get; private set; }

    private static int Run(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

public sealed class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        var theme = new Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml");
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(theme) { Source = theme });
        var palette = new Uri("avares://KeeneticManager.Desktop/ThemePalette.axaml");
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(palette) { Source = palette });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.Args?.Contains("--check-startup") == true)
            {
                var isolated = Path.Combine(Path.GetTempPath(), $"KeeneticManager-{Guid.NewGuid():N}", "address.txt");
                var check = new MainWindow(isolated) { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
                desktop.MainWindow = check;
                check.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    desktop.Shutdown(check.CheckStartup() ? 0 : 1), Avalonia.Threading.DispatcherPriority.Background);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var window = new MainWindow();
            desktop.MainWindow = window;
            if (desktop.Args?.Contains("--background") == true) window.StartHidden();
            if (Program.Activation is { } signal)
            {
                var registration = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) =>
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => window.RestoreMainWindow()), null, Timeout.Infinite, false);
                desktop.Exit += (_, _) => registration.Unregister(null);
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
