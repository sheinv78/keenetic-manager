using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace KeeneticManager.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) { Run(args); return; }
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(directory)));
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\KeeneticManager-" + id, out bool first);
        if (!first) { activation.Set(); return; }
        Activation = activation;
        Run(args);
    }

    internal static EventWaitHandle? Activation { get; private set; }

    private static void Run(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

public sealed class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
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
