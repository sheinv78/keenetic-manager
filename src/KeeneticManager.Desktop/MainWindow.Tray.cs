using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Win32;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private TrayIcon? tray;
    private NativeMenuItem? trayOpen, trayPlan, trayUpdates, trayCheck, trayRelease, trayExit;
    private bool exiting;
    private bool TrayAvailable => tray != null;
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupName = "KeeneticManager";

    private void InitializeTray()
    {
        if (OperatingSystem.IsWindows() && addressFile == AddressFile && Environment.ProcessPath is { } executable &&
            Path.GetFileNameWithoutExtension(executable) != "dotnet")
        {
            StartAtLogin.IsVisible = true;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(StartupKey);
                StartAtLogin.IsChecked = key?.GetValue(StartupName) as string == $"\"{executable}\" --background";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { updateStorageError = true; }
            StartAtLogin.IsCheckedChanged += (_, _) =>
            {
                if (!OperatingSystem.IsWindows() || renderingUpdates) return;
                try
                {
                    using var key = Registry.CurrentUser.CreateSubKey(StartupKey);
                    if (preferences.Background && StartAtLogin.IsChecked == true)
                        key.SetValue(StartupName, $"\"{executable}\" --background");
                    else key.DeleteValue(StartupName, false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    updateStorageError = true;
                    renderingUpdates = true;
                    StartAtLogin.IsChecked = StartAtLogin.IsChecked != true;
                    renderingUpdates = false;
                    RenderUpdates();
                }
            };
        }
        KeepWindowOpen.Click += (_, _) => CloseAfterPlan.IsVisible = false;
        Closing += (_, args) =>
        {
            if (args.Cancel || exiting || args.CloseReason != WindowCloseReason.WindowClosing) return;
            if (TrayAvailable)
            {
                args.Cancel = true;
                Hide();
            }
            else if (applyCancellation != null)
            {
                args.Cancel = true;
                CloseAfterPlan.IsVisible = true;
            }
        };
        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty && WindowState == WindowState.Minimized && TrayAvailable && !exiting)
                Hide();
        };
        ConfigureBackground();
    }

    private void FinishPendingClose(bool verified)
    {
        if (!CloseAfterPlan.IsVisible) return;
        CloseAfterPlan.IsVisible = false;
        if (!verified || exiting) return;
        exiting = true;
        Close();
    }

    private void ConfigureBackground()
    {
        if (!preferences.Background)
        {
            updateTimer.Stop();
            StartAtLogin.IsChecked = false;
            DisposeTray();
            return;
        }
        updateTimer.IsEnabled = preferences.Hours != 0;
        if (tray != null || !OperatingSystem.IsWindows() || Avalonia.Application.Current is not App) return;
        var menu = new NativeMenu();
        NativeMenuItem Add(Action action)
        {
            var item = new NativeMenuItem();
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
        trayOpen = Add(() => RestoreMainWindow());
        trayPlan = Add(() => RestoreMainWindow("plan"));
        trayUpdates = Add(() => RestoreMainWindow("updates"));
        trayCheck = Add(() => _ = CheckUpdatesAsync());
        trayRelease = Add(() => RestoreMainWindow("updates"));
        menu.Items.Add(new NativeMenuItemSeparator());
        trayExit = Add(() =>
        {
            if (applyCancellation != null)
            {
                RestoreMainWindow("plan");
                CloseAfterPlan.IsVisible = true;
                return;
            }
            exiting = true;
            RestoreMainWindow();
            Close();
            if (IsVisible && !Observing) exiting = false;
        });
        tray = new TrayIcon { Icon = Icon, Menu = menu, IsVisible = true };
        tray.Clicked += (_, _) => RestoreMainWindow(AvailableUpdatesCount > 0 ? "updates" : null);
        RenderTray();
    }

    internal void RestoreMainWindow(string? page = null)
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (page != null && applyCancellation == null && !Observing) ShowPage(page);
    }

    internal void StartHidden()
    {
        if (TrayAvailable) Dispatcher.UIThread.Post(() =>
        {
            if (TrayAvailable && !exiting) Hide();
        }, DispatcherPriority.Background);
    }

    private void RenderTray()
    {
        if (tray == null) return;
        trayOpen!.Header = T("TrayOpen");
        trayPlan!.Header = T("Plan");
        trayPlan.IsEnabled = PlanPageButton.IsEnabled;
        trayUpdates!.Header = $"{T("ListUpdates")} · {UpdateResult} · {LocalTime(preferences.Last)}";
        trayCheck!.Header = T("CheckUpdates");
        trayCheck.IsEnabled = updateRequest == null;
        trayExit!.Header = T("TrayExit");
        trayRelease!.IsVisible = availableRelease != null;
        trayRelease.Header = AppReleaseMessage.Text;
        tray.ToolTipText = AvailableUpdatesCount > 0
            ? $"Keenetic Manager · {T("Updates")} · {AvailableUpdatesCount}\n{UpdateDetails}"
            : $"Keenetic Manager\n{UpdateResult}\n{LocalTime(preferences.Last)}";
    }

    private void DisposeTray()
    {
        tray?.Dispose();
        tray = null;
    }
}
