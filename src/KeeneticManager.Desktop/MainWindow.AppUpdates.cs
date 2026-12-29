using System.Text.Json;
using Avalonia.Threading;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private readonly Func<CancellationToken, Task<Version>>? getLatestRelease;
    private readonly DispatcherTimer releaseTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private DateTimeOffset nextReleaseCheck = DateTimeOffset.MaxValue;
    private CancellationTokenSource? releaseRequest;
    private Version? availableRelease;
    private string releaseStatus = "NeverChecked";

    private void StartReleaseChecks()
    {
        if (getLatestRelease == null) return;
        // Сверяем срок по часам, чтобы после сна выполнить только одну пропущенную проверку.
        releaseTimer.Tick += async (_, _) => await CheckDueAppReleaseAsync(DateTimeOffset.UtcNow);
        releaseTimer.Start();
        _ = CheckAppReleaseAsync();
    }

    internal Task CheckDueAppReleaseAsync(DateTimeOffset now) =>
        now >= nextReleaseCheck ? CheckAppReleaseAsync() : Task.CompletedTask;

    internal async Task CheckAppReleaseAsync()
    {
        if (exiting || getLatestRelease == null || releaseRequest != null) return;
        using var request = new CancellationTokenSource();
        releaseRequest = request;
        RenderAppRelease();
        try
        {
            var latest = await getLatestRelease(request.Token);
            if (request.IsCancellationRequested) return;
            availableRelease = latest > AppRelease.Current ? latest : null;
            releaseStatus = availableRelease == null ? "AppUpToDate" : "AppReleaseAvailable";
            nextReleaseCheck = DateTimeOffset.UtcNow.AddHours(6);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
            or JsonException or OperationCanceledException)
        {
            releaseStatus = "AppReleaseFailed";
            nextReleaseCheck = DateTimeOffset.UtcNow.AddMinutes(30);
        }
        finally
        {
            releaseRequest = null;
            if (!exiting) RenderAppRelease();
        }
    }

    private void RenderAppRelease()
    {
        AppVersion.Text = AppRelease.DisplayVersion;
        CheckAppRelease.Content = T("CheckNow");
        Avalonia.Automation.AutomationProperties.SetName(CheckAppRelease, T("CheckAppRelease"));
        CheckAppRelease.IsEnabled = getLatestRelease != null && releaseRequest == null;
        AppReleaseStatus.Text = releaseRequest != null ? T("CheckingAppRelease")
            : string.Format(culture, T(releaseStatus), availableRelease);
        AppReleaseNotice.IsVisible = availableRelease != null;
        AppReleaseStatus.IsVisible = releaseRequest != null || releaseStatus != "AppReleaseAvailable";
        AppReleaseStatus.Classes.Set("warning", releaseRequest == null && releaseStatus == "AppReleaseFailed");
        if (availableRelease != null)
        {
            AppReleaseMessage.Text = string.Format(culture, T("AppReleaseAvailable"), availableRelease);
            AppReleaseLink.Content = T("AppReleaseLink");
            AppReleaseLink.NavigateUri = AppRelease.Page(availableRelease);
        }
        RenderUpdateIndicators();
        RenderTray();
    }
}
