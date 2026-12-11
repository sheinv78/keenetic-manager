using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class RouterWindowTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Connecting_displays_progress_and_preserves_a_failed_snapshot(bool knownSize)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var finishDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            for (int i = 0; i < 4; i++)
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
                if (i == 2)
                {
                    var length = knownSize ? "Content-Length: 21\r\n" : "";
                    var start = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n{length}Connection: close\r\n\r\nip route d";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(start), timeout.Token);
                    await finishDownload.Task.WaitAsync(timeout.Token);
                    await stream.WriteAsync("efault ISP\n"u8.ToArray(), timeout.Token);
                    continue;
                }
                var response = i == 0
                    ? "HTTP/1.1 401 Unauthorized\r\nX-NDM-Realm: Keenetic\r\nX-NDM-Challenge: xyz\r\nSet-Cookie: session=abc; Path=/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : i == 1
                        ? "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        : "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);
            }
        }, timeout.Token);
        var address = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var settings = Path.Combine(Path.GetTempPath(), $"keenetic-test-{Guid.NewGuid():N}.txt");
        var window = new MainWindow(settings);
        window.Show();
        try
        {
            window.FindControl<TextBox>("Address")!.Text = address;
            window.FindControl<TextBox>("UserName")!.Text = "admin";
            var password = window.FindControl<TextBox>("Password")!;
            password.Text = "correct";
            var visibility = window.FindControl<Button>("PasswordVisibilityButton")!;
            var progress = window.FindControl<ProgressBar>("ReadProgress")!;
            var footer = window.FindControl<TextBlock>("Footer")!;
            Assert.False(progress.IsVisible);
            Assert.False(password.RevealPassword);
            visibility.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(password.RevealPassword);
            visibility.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(password.RevealPassword);
            visibility.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var connect = window.FindControl<Button>("ConnectButton")!;
            Assert.True(password.Focus());
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Assert.False(password.RevealPassword);
            Assert.True(progress.IsVisible);
            if (knownSize)
            {
                while (progress.Value != 47)
                    await Task.Delay(10, timeout.Token);
                Assert.False(progress.IsIndeterminate);
                Assert.Contains("47%", footer.Text);
            }
            else
            {
                var connectionState = window.FindControl<TextBlock>("ConnectionState")!;
                while (footer.Text == connectionState.Text)
                    await Task.Delay(10, timeout.Token);
                Assert.True(progress.IsIndeterminate);
            }
            finishDownload.SetResult();
            await WaitForCompletion(connect, timeout.Token);
            Assert.False(progress.IsVisible);
            Assert.Equal(1, window.FindControl<ItemsControl>("Routes")!.ItemCount);
            Assert.Equal(address, await File.ReadAllTextAsync(settings, timeout.Token));
            Assert.Equal("", window.FindControl<TextBox>("Password")!.Text);
            Assert.Equal("", window.FindControl<TextBox>("ConfigurationText")!.Text);
            window.FindControl<Button>("ShowConfiguration")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("ip route", window.FindControl<TextBox>("ConfigurationText")!.Text);

            window.FindControl<TextBox>("Password")!.Text = "wrong";
            connect.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForCompletion(connect, timeout.Token);
            Assert.False(progress.IsVisible);
            Assert.Equal(1, window.FindControl<ItemsControl>("Routes")!.ItemCount);
            Assert.Equal(address, await File.ReadAllTextAsync(settings, timeout.Token));
            await server.WaitAsync(timeout.Token);
        }
        finally
        {
            finishDownload.TrySetCanceled();
            window.Close();
            listener.Stop();
            File.Delete(settings);
        }
    }

    private static async Task WaitForCompletion(Button connect, CancellationToken cancellationToken)
    {
        while (!connect.IsEnabled)
            await Task.Delay(20, cancellationToken);
    }
}
