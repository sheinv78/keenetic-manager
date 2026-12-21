using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public class AppReleaseTests
{
    [Fact]
    public void Stable_release_uses_the_project_tag_and_ignores_external_links()
    {
        var release = AppRelease.Parse("""
            {"draft":false,"prerelease":false,"tag_name":"v0.4.0","html_url":"https://example.org/"}
            """u8.ToArray());

        Assert.Equal(new Version(0, 4, 0), release);
        Assert.Equal("https://github.com/sheinv78/keenetic-manager/releases/tag/v0.4.0",
            AppRelease.Page(release).AbsoluteUri);
        Assert.Equal(-1, AppRelease.Current.Revision);
    }

    [Theory]
    [InlineData("""{"draft":true,"prerelease":false,"tag_name":"v1.0.0"}""")]
    [InlineData("""{"draft":false,"prerelease":true,"tag_name":"v1.0.0"}""")]
    [InlineData("""{"draft":false,"prerelease":false,"tag_name":"v1.0.0-rc.1"}""")]
    [InlineData("""{"draft":false,"prerelease":false,"tag_name":"v1.0"}""")]
    [InlineData("""{"draft":false,"prerelease":false,"tag_name":"v1.0.0.1"}""")]
    [InlineData("""{"draft":false,"prerelease":false,"tag_name":123}""")]
    [InlineData("""{"message":"API rate limit exceeded"}""")]
    public void Unpublished_or_unrecognized_releases_are_not_accepted(string response)
    {
        Assert.Throws<InvalidDataException>(() => AppRelease.Parse(Encoding.UTF8.GetBytes(response)));
    }

    [AvaloniaFact]
    public void First_open_shows_a_new_release_once_even_when_the_catalog_fails()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "address");
        var next = new Version(AppRelease.Current.Major, AppRelease.Current.Minor + 1, 0);
        var calls = 0;
        var window = new MainWindow(path,
            downloadCatalog: _ => throw new HttpRequestException(), loadCatalogOnStartup: true,
            getLatestRelease: _ => { calls++; return Task.FromResult(next); });
        try
        {
            window.Show();
            var link = window.FindControl<HyperlinkButton>("AppReleaseLink")!;
            Assert.True(window.FindControl<Border>("AppReleaseNotice")!.IsVisible);
            Assert.Equal(AppRelease.Page(next), link.NavigateUri);
            Assert.Contains(next.ToString(), window.FindControl<TextBlock>("AppReleaseMessage")!.Text);
            Assert.True(window.FindControl<Border>("ConnectionPane")!.IsVisible);
            Assert.True(window.FindControl<Grid>("CatalogNotice")!.IsVisible);
            Assert.False(window.FindControl<Button>("UpdateNotice")!.IsVisible);
            window.Hide();
            window.Show();
            Assert.Equal(1, calls);

            window.FindControl<Button>("UpdatesPageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.FindControl<ComboBox>("Language")!.SelectedIndex = 2;
            Assert.Contains("Доступна", window.FindControl<TextBlock>("AppReleaseStatus")!.Text);
            Assert.Contains("GitHub", link.Content!.ToString());
            window.FindControl<ComboBox>("Language")!.SelectedIndex = 1;
            Assert.Contains("available", window.FindControl<TextBlock>("AppReleaseStatus")!.Text);
        }
        finally { window.Close(); directory.Delete(true); }
    }

    [AvaloniaFact]
    public void Failed_check_can_be_retried_without_contacting_the_router_or_catalog()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "address");
        var calls = 0;
        var window = new MainWindow(path, downloadCatalog: _ => throw new Exception("Unexpected catalog download."),
            getLatestRelease: _ => ++calls switch
            {
                1 => throw new HttpRequestException(),
                2 => Task.FromResult(AppRelease.Current),
                _ => Task.FromResult(new Version(0, 0, 0))
            });
        try
        {
            window.Show();
            window.FindControl<ComboBox>("Language")!.SelectedIndex = 1;
            var notice = window.FindControl<Border>("AppReleaseNotice")!;
            var status = window.FindControl<TextBlock>("AppReleaseStatus")!;
            var check = window.FindControl<Button>("CheckAppRelease")!;
            Assert.False(notice.IsVisible);
            Assert.Contains("Could not", status.Text);
            Assert.True(check.IsEnabled);
            for (int i = 0; i < 2; i++)
            {
                check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.False(notice.IsVisible);
                Assert.Contains("No newer", status.Text);
            }
            Assert.Equal(3, calls);
            Assert.False(File.Exists(path + ".updates.json"));
        }
        finally { window.Close(); directory.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Scheduled_checks_run_while_hidden_and_retain_the_offer_after_a_network_error()
    {
        var directory = Directory.CreateTempSubdirectory();
        int calls = 0;
        var next = new Version(AppRelease.Current.Major, AppRelease.Current.Minor, AppRelease.Current.Build + 1);
        var window = new MainWindow(Path.Combine(directory.FullName, "address"),
            getLatestRelease: _ => ++calls switch
            {
                1 => Task.FromResult(AppRelease.Current),
                3 => throw new HttpRequestException(),
                _ => Task.FromResult(next)
            });
        try
        {
            window.Show();
            var notice = window.FindControl<Border>("AppReleaseNotice")!;
            Assert.False(notice.IsVisible);
            Assert.False(window.FindControl<CheckBox>("BackgroundMode")!.IsChecked);
            window.Hide();
            await window.CheckDueAppReleaseAsync(DateTimeOffset.UtcNow.AddHours(5));
            Assert.Equal(1, calls);
            await window.CheckDueAppReleaseAsync(DateTimeOffset.UtcNow.AddDays(2));
            Assert.Equal(2, calls);
            Assert.False(window.IsVisible);
            Assert.True(notice.IsVisible);
            await window.CheckDueAppReleaseAsync(DateTimeOffset.UtcNow);
            Assert.Equal(2, calls);
            await window.CheckDueAppReleaseAsync(DateTimeOffset.UtcNow.AddHours(6));
            Assert.Equal(3, calls);
            window.Show();
            Assert.True(notice.IsVisible);
            Assert.Equal(AppRelease.Page(next), window.FindControl<HyperlinkButton>("AppReleaseLink")!.NavigateUri);
            await window.CheckDueAppReleaseAsync(DateTimeOffset.UtcNow.AddMinutes(29));
            Assert.Equal(3, calls);
            await window.CheckDueAppReleaseAsync(DateTimeOffset.UtcNow.AddMinutes(30));
            Assert.Equal(4, calls);
            window.Close();
            await window.CheckDueAppReleaseAsync(DateTimeOffset.UtcNow.AddDays(1));
            Assert.Equal(4, calls);
        }
        finally { window.Close(); directory.Delete(true); }
    }

    [AvaloniaFact]
    public async Task Pending_release_check_does_not_block_lists_and_is_cancelled_on_close()
    {
        var directory = Directory.CreateTempSubdirectory();
        var pending = new TaskCompletionSource<Version>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var window = new MainWindow(Path.Combine(directory.FullName, "address"), getLatestRelease: token =>
        {
            calls++;
            token.Register(() => pending.TrySetCanceled(token));
            return pending.Task;
        });
        try
        {
            window.Show();
            Assert.False(window.FindControl<Button>("CheckAppRelease")!.IsEnabled);
            Assert.True(window.FindControl<Button>("CheckUpdates")!.IsEnabled);
            await window.CheckAppReleaseAsync();
            Assert.Equal(1, calls);
            window.Close();
            Assert.True(pending.Task.IsCanceled);
        }
        finally { pending.TrySetCanceled(); window.Close(); directory.Delete(true); }
    }
}
