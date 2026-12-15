using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Core;
using KeeneticManager.Core.Discovery;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class PrivacyTests
{
    [AvaloniaTheory]
    [InlineData("address")]
    [InlineData("user")]
    [InlineData("candidate")]
    public void Changing_manual_login_clears_and_hides_the_typed_password(string change)
    {
        var path = Path.Combine(Path.GetTempPath(), $"keenetic-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(path, _ => throw new InvalidOperationException("Unexpected connection."));
        window.Show();
        try
        {
            var address = window.FindControl<TextBox>("Address")!;
            var password = window.FindControl<TextBox>("Password")!;
            address.Text = "http://192.0.2.1";
            password.Text = "test-only";
            window.FindControl<Button>("PasswordVisibilityButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(password.RevealPassword);
            switch (change)
            {
                case "address":
                    address.Text = "http://192.0.2.2";
                    break;
                case "user":
                    window.FindControl<TextBox>("UserName")!.Text = "operator";
                    break;
                case "candidate":
                    var candidates = window.FindControl<ListBox>("Candidates")!;
                    candidates.ItemsSource = new[] { new RouterCandidate(new Uri("http://192.0.2.2"), []) };
                    candidates.SelectedIndex = 0;
                    Assert.Equal("http://192.0.2.2", address.Text);
                    break;
            }
            Assert.Empty(password.Text!);
            Assert.False(password.RevealPassword);
            window.FindControl<Button>("ConnectButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(window.FindControl<Grid>("RoutesPage")!.IsVisible);
        }
        finally { window.Close(); File.Delete(path); }
    }

    [Fact]
    public void Private_storage_preserves_existing_parents_and_restricts_new_files_and_directories()
    {
        var parent = Directory.CreateTempSubdirectory();
        var directory = Path.Combine(parent.FullName, "settings");
        var profiles = Path.Combine(directory, "routers.json");
        var service = Path.Combine(directory, "services", "profile-Work.txt");
        var cache = RouteCache.FileFor(profiles, null, new Uri("http://192.0.2.1"), "admin");
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(parent.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.UserExecute | UnixFileMode.GroupExecute);
            new RouterProfilesFile(profiles).Write([]);
            PrivateFile.WriteText(service, "old", overwrite: false);
            Assert.Throws<IOException>(() => PrivateFile.WriteText(service, "duplicate", overwrite: false));
            Assert.Equal("old", File.ReadAllText(service));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(service, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            PrivateFile.WriteText(service, "new");
            Assert.Equal("new", File.ReadAllText(service));
            var report = RouteReport.Read(new StringReader("ip route default ISP"));
            new RouteCache(DateTimeOffset.UtcNow, report, null, null).Save(cache);
            Assert.Single(RouteCache.Read(cache).Report.Routes);
            if (OperatingSystem.IsWindows()) return;
            const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            const UnixFileMode directoryMode = fileMode | UnixFileMode.UserExecute;
            Assert.Equal(directoryMode | UnixFileMode.GroupExecute, File.GetUnixFileMode(parent.FullName));
            Assert.Equal(directoryMode, File.GetUnixFileMode(directory));
            foreach (var path in new[] { profiles, service, cache })
            {
                Assert.Equal(fileMode, File.GetUnixFileMode(path));
                Assert.Equal(directoryMode, File.GetUnixFileMode(Path.GetDirectoryName(path)!));
            }
        }
        finally { parent.Delete(recursive: true); }
    }
}
