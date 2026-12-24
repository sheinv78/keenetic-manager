using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class RouterWindowTests
{
    [AvaloniaFact]
    public async Task Router_summary_uses_the_session_and_refreshes_without_a_saved_password()
    {
        var path = Path.Combine(Path.GetTempPath(), $"router-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path + ".language", "ru");
        var device = new SessionDevice();
        var window = new MainWindow(path, uri => new RouterClient(uri, device));
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        window.Show();
        try
        {
            var form = Find<StackPanel>("RouterLoginForm");
            var summary = Find<StackPanel>("RouterSummary");
            var password = Find<TextBox>("Password");
            var address = Find<TextBox>("Address");
            address.Text = "http://192.0.2.1";
            Assert.True(form.IsVisible);
            Assert.False(summary.IsVisible);
            Assert.False(Find<Grid>("RouterPicker").IsVisible);
            Assert.False(Find<StackPanel>("RouterEditor").IsVisible);
            Assert.True(Find<Button>("FindButton").IsVisible);
            Click("ConfigurationPageButton");
            var configuration = Find<AvaloniaEdit.TextEditor>("ConfigurationText");
            Assert.False(configuration.IsVisible);
            Assert.False(Find<Button>("ExportConfiguration").IsVisible);
            Assert.Contains("Подключитесь", Find<TextBlock>("ConfigurationHint").Text);
            Click("RouterPageButton");
            password.Text = "example";
            Click("ConnectButton");
            await WaitForCompletion(Find<Button>("ConnectButton"), timeout.Token);
            Click("ConfigurationPageButton");
            Assert.True(configuration.IsVisible);
            Assert.True(configuration.IsReadOnly);
            Assert.True(Find<Button>("ExportConfiguration").IsVisible);
            Assert.Equal("ip route default ISP\n", configuration.Text!.ReplaceLineEndings("\n"));
            Click("RouterPageButton");
            Assert.Empty(configuration.Text!);
            window.UpdateLayout();
            Assert.False(form.IsVisible);
            Assert.True(summary.IsVisible);
            Assert.False(Find<StackPanel>("RouterEditor").IsVisible);
            Assert.Equal("Подключено", Find<TextBlock>("SessionState").Text);
            Assert.Equal("admin", Find<TextBlock>("SessionUser").Text);
            Assert.Equal(address.Text, Find<TextBlock>("SessionTitle").Text);
            Assert.Equal("1", Find<TextBlock>("SessionCount").Text);
            Assert.False(string.IsNullOrWhiteSpace(Find<TextBlock>("SessionTime").Text));
            Click("SwitchRouter");
            Assert.True(form.IsVisible);
            Assert.Empty(password.Text!);
            address.Text = "https://other.example.org";
            password.Text = "unsaved";
            Click("NavigateBack");
            Assert.True(summary.IsVisible);
            Assert.Empty(password.Text!);
            Assert.Equal("http://192.0.2.1", address.Text);
            Click("RefreshRouter");
            await WaitForCompletion(Find<Button>("RefreshRouter"), timeout.Token);
            Assert.True(Find<ScrollViewer>("RouterPage").IsVisible);
            Assert.Equal("2", Find<TextBlock>("SessionCount").Text);
            Click("ConfigurationPageButton");
            Assert.Equal("ip route default ISP\nip route default ISP\n", configuration.Text!.ReplaceLineEndings("\n"));
            Click("RouterPageButton");
            Assert.Equal(["/auth", "/ci/startup-config.txt", "/rci/show/running-config",
                "/ci/startup-config.txt", "/rci/show/running-config"], device.Requests);
            window.Width = 720;
            window.Height = 440;
            window.UpdateLayout();
            Assert.Equal(0, Find<ScrollViewer>("RouterPage").ScrollBarMaximum.Y);
            Click("DisconnectButton");
            Assert.False(summary.IsVisible);
            Assert.True(form.IsVisible);
            Click("ConfigurationPageButton");
            Assert.Empty(configuration.Text!);
            Assert.False(configuration.IsVisible);
            Assert.False(Find<Button>("ExportConfiguration").IsVisible);
        }
        finally { window.Close(); File.Delete(path); File.Delete(path + ".language"); }
    }

    private sealed class SessionDevice : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        private string configuration = "";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("192.0.2.1", request.RequestUri!.Host);
            Assert.Equal(HttpMethod.Get, request.Method);
            Requests.Add(request.RequestUri.AbsolutePath);
            HttpContent content = request.RequestUri.AbsolutePath switch
            {
                "/auth" => new StringContent(""),
                "/ci/startup-config.txt" => new StringContent(configuration += "ip route default ISP\n"),
                "/rci/show/running-config" => JsonContent.Create(new { message = configuration.Split('\n') }),
                _ => throw new InvalidOperationException()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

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
            string[] requests = ["GET /auth", "POST /auth", "GET /ci/startup-config.txt",
                "GET /rci/show/running-config", "GET /ci/startup-config.txt"];
            for (int i = 0; i < requests.Length; i++)
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = connection.GetStream();
                var headers = await RouterHttpRequest.ReadHeadersAndDrainBodyAsync(stream, timeout.Token);
                Assert.StartsWith(requests[i] + " HTTP/", headers);
                if (i == 2)
                {
                    var length = knownSize ? "Content-Length: 21\r\n" : "";
                    var start = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n{length}Connection: close\r\n\r\nip route d";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(start), timeout.Token);
                    await finishDownload.Task.WaitAsync(timeout.Token);
                    await stream.WriteAsync("efault ISP\n"u8.ToArray(), timeout.Token);
                    continue;
                }
                var response = i switch
                {
                    0 => "HTTP/1.1 401 Unauthorized\r\nX-NDM-Realm: Keenetic\r\nX-NDM-Challenge: xyz\r\nSet-Cookie: session=abc; Path=/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                    1 => "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                    3 => "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\n\r\n" +
                         """{"message":["ip route default ISP",""]}""",
                    _ => "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                };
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
            Assert.Equal(1, window.ConfiguredRouteCount());
            Assert.Equal(address, await File.ReadAllTextAsync(settings, timeout.Token));
            Assert.Equal("", window.FindControl<TextBox>("Password")!.Text);
            Assert.Equal("", window.FindControl<AvaloniaEdit.TextEditor>("ConfigurationText")!.Text);
            window.FindControl<Button>("ConfigurationPageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("ip route", window.FindControl<AvaloniaEdit.TextEditor>("ConfigurationText")!.Text);

            window.FindControl<Button>("RouterPageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var refresh = window.FindControl<Button>("RefreshRouter")!;
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForCompletion(refresh, timeout.Token);
            Assert.True(window.FindControl<StackPanel>("RouterLoginForm")!.IsVisible);
            Assert.True(window.FindControl<TextBlock>("RouterStatus")!.IsVisible);
            Assert.False(progress.IsVisible);
            Assert.Equal(1, window.ConfiguredRouteCount());
            Assert.Equal(address, await File.ReadAllTextAsync(settings, timeout.Token));
            window.FindControl<Button>("ConfigurationPageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(window.FindControl<AvaloniaEdit.TextEditor>("ConfigurationText")!.Text!);
            Assert.False(window.FindControl<Button>("ExportConfiguration")!.IsVisible);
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
