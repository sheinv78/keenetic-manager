using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private TaskCompletionSource? observationFinished;
    private bool Observing => observationFinished != null;
    private bool recoveryPending;
    private string? observationMessage;
    private int remainingSeconds;

    private void InitializeObservation()
    {
        ObservationHost.SelectionChanged += (_, _) =>
        {
            if (ObservationHost.SelectedItem is RouterHost host) ObservationIp.Text = host.Address;
        };
        ObservationIp.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBox.TextProperty) return;
            if (ObservationHost.SelectedItem is RouterHost host && host.Address != ObservationIp.Text)
                ObservationHost.SelectedIndex = -1;
            RenderObservation();
        };
        LoadHosts.Click += async (_, _) => await LoadHostsAsync();
        StartObservation.Click += async (_, _) => await ObserveAsync(false);
        RetryRestore.Click += async (_, _) => await ObserveAsync(true);
        StopObservation.Click += (_, _) => StopObserving();
        DnsLogEditor.Collapsed += (_, _) => StopObserving();
        CustomServiceEditor.Collapsed += (_, _) => StopObserving();
        Closing += async (_, args) =>
        {
            if (observationFinished is not { } finished) return;
            args.Cancel = true;
            StopObserving();
            await finished.Task;
            if (IsVisible && !recoveryPending) Close();
        };
    }

    private void StopObserving()
    {
        if (!Observing || dnsRead == null) return;
        observationMessage = "ObservationStopping";
        dnsRead.Cancel();
        RenderObservation();
    }

    private async Task LoadHostsAsync()
    {
        if (dnsRead != null || session is not { } device) return;
        ObservationHost.ItemsSource = null;
        ObservationIp.Text = "";
        using var request = new CancellationTokenSource();
        dnsRead = request;
        observationMessage = null;
        RenderDnsLog();
        try
        {
            var hosts = await device.ReadHostsAsync(request.Token);
            if (request.IsCancellationRequested || session != device) return;
            ObservationHost.ItemsSource = hosts;
            if (hosts.Count == 0) observationMessage = "HostsUnavailable";
            else ObservationHost.IsDropDownOpen = true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException) { if (!request.IsCancellationRequested) observationMessage = "HostsUnavailable"; }
        finally { dnsRead = null; RenderDnsLog(); }
    }

    private async Task RestoreObservationAsync(RouterClient device, string startup, CancellationToken token)
    {
        try { await device.RecoverDnsAsync(addressFile, startup, token); }
        catch (Exception ex) when (ex is RouterException or IOException or HttpRequestException or
            UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            if (token.IsCancellationRequested) throw;
        }
        recoveryPending = File.Exists(device.RecoveryFile(addressFile));
        RecoveryWarning.IsVisible = recoveryPending;
        RecoveryWarning.Text = T("ObservationPending");
    }

    private bool ValidDevice(out IPAddress? ip) =>
        IPAddress.TryParse(ObservationIp.Text?.Trim(), out ip) && !IPAddress.IsLoopback(ip) &&
        !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any) && !ip.IsIPv6Multicast &&
        (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            ip.ToString() == ObservationIp.Text?.Trim() && ip.GetAddressBytes()[0] is > 0 and < 224);

    private async Task ObserveAsync(bool restore)
    {
        if (!connected || dnsRead != null || Observing || session is not { } device ||
            draft == null || connectionCancellation != null || applyCancellation != null) return;
        var valid = ValidDevice(out var ip);
        if (!restore && (!valid || recoveryPending || draft.PlanCount > 0 || serviceRead != null || previewRequest != null)) return;
        using var request = new CancellationTokenSource();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        updateRequest?.Cancel();
        observationFinished = finished;
        dnsRead = request;
        ResetDnsData();
        observationMessage = restore ? "ObservationStopping" : "ObservationStarting";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (--remainingSeconds <= 0)
            {
                timer.Stop();
                observationMessage = "ObservationStopping";
            }
            RenderObservation();
        };
        UpdatePlanView();
        RenderServices();
        try
        {
            if (restore)
            {
                await RestoreObservationAsync(device, configurationText!, CancellationToken.None);
                observationMessage = recoveryPending ? "ObservationPending" : "ObservationRestored";
                return;
            }
            var log = await Task.Run(() => device.ObserveDnsAsync(addressFile, ip!, () => Dispatcher.UIThread.Post(() =>
            {
                if (observationFinished != finished || request.IsCancellationRequested) return;
                remainingSeconds = (int)RouterClient.ObservationLimit.TotalSeconds;
                observationMessage = "ObservingDns";
                timer.Start();
                RenderObservation();
            }), request.Token));
            observationMessage = log.Accepted == 0 ? "ObservationEmpty" : "ObservationComplete";
            if (log.Accepted > 0) SetActivity(log, null);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { observationMessage = "Cancelled"; }
        catch (RouterException ex)
        {
            observationMessage = ex.Kind == RouterError.StateMismatch ? "ObservationChanged" : "ObservationFailed";
        }
        catch (UnauthorizedAccessException) { observationMessage = "ObservationFailed"; }
        finally
        {
            timer.Stop();
            recoveryPending = File.Exists(device.RecoveryFile(addressFile));
            if (recoveryPending) observationMessage = "ObservationPending";
            dnsRead = null;
            observationFinished = null;
            finished.TrySetResult();
            UpdatePlanView();
            RenderServices();
        }
    }

    private void RenderObservation()
    {
        var available = connected && session != null && dnsRead == null && !Observing &&
            applyCancellation == null && connectionCancellation == null;
        ObservationHint.Text = T("ObservationHint");
        LoadHosts.Content = T("LoadHosts");
        ObservationHost.PlaceholderText = T("ObservationHost");
        StartObservation.Content = T("StartObservation");
        StopObservation.Content = T("StopObservation");
        RetryRestore.Content = T("RetryRestore");
        RetryRestore.IsVisible = recoveryPending;
        RetryRestore.IsEnabled = available;
        LoadHosts.IsEnabled = available;
        ObservationHost.IsEnabled = ObservationIp.IsEnabled = !Observing;
        StartObservation.IsVisible = !Observing;
        StartObservation.IsEnabled = available && !recoveryPending && draft?.PlanCount == 0 &&
            serviceRead == null && previewRequest == null && ValidDevice(out _);
        StopObservation.IsVisible = Observing;
        StopObservation.IsEnabled = Observing && dnsRead?.IsCancellationRequested == false && observationMessage != "ObservationStopping";
        ObservationStatus.Text = observationMessage == null ? "" : string.Format(culture, T(observationMessage), remainingSeconds);
        RecoveryWarning.IsVisible = recoveryPending;
        RecoveryWarning.Text = T("ObservationPending");
    }
}
