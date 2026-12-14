using System.Text;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private const int DnsPageSize = 40;
    private DnsQueryLog? dnsLog, dnsBackground;
    private HarDomains? har;
    private RouterDnsSnapshot? routerBaseline;
    private CancellationTokenSource? dnsRead;
    private string? dnsMessage;
    private readonly HashSet<string> selectedDomains = new(StringComparer.Ordinal);
    private IReadOnlyList<DnsObservation> observations = [];
    private int dnsPage;

    private void InitializeDnsLog()
    {
        InitializeObservation();
        OpenHar.Click += async (_, _) => await ImportHarAsync();
        ReadRouterDns.Click += async (_, _) => await ReadRouterDnsAsync(false);
        CompareRouterDns.Click += async (_, _) => await ReadRouterDnsAsync(true);
        OpenDnsLog.Click += async (_, _) => await ImportDnsLogAsync(false);
        OpenDnsBackground.Click += async (_, _) => await ImportDnsLogAsync(true);
        ClearDnsLog.Click += (_, _) => ClearDnsResults();
        DnsClient.SelectionChanged += (_, _) => SelectDnsClient();
        DnsFilter.TextChanged += (_, _) => { dnsPage = 0; ShowDnsRows(); };
        PreviousDns.Click += (_, _) => { dnsPage--; ShowDnsRows(); };
        NextDns.Click += (_, _) => { dnsPage++; ShowDnsRows(); };
        AddDnsDomains.Click += (_, _) =>
        {
            if (selectedDomains.Count == 0 || dnsRead != null) return;
            try
            {
                CustomDomains.Text = DnsQueryLog.AppendDomains(CustomDomains.Text ?? "", selectedDomains.Order(StringComparer.Ordinal));
                ClearDnsResults();
                ImportSources.IsExpanded = DnsLogEditor.IsExpanded = false;
            }
            catch (InvalidDataException)
            {
                dnsMessage = "DnsSelectionError";
                RenderDnsLog();
            }
        };
    }

    private void ClearDnsResults()
    {
        dnsRead?.Cancel();
        if (!Observing) observationMessage = null;
        ResetDnsData();
    }

    private void ResetDnsData()
    {
        routerBaseline = null;
        if (har == null && dnsLog == null && dnsMessage == null && dnsRead == null) return;
        har = null;
        dnsLog = dnsBackground = null;
        dnsMessage = null;
        DnsClient.ItemsSource = null;
        DnsFilter.Text = "";
        SelectDnsClient();
    }

    internal async Task ImportHarAsync(Stream? input = null)
    {
        if (dnsRead != null) return;
        using var request = new CancellationTokenSource();
        dnsRead = request;
        dnsMessage = null;
        RenderDnsLog();
        try
        {
            HarDomains result;
            if (input == null)
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = T("OpenHar"),
                    FileTypeFilter = [new FilePickerFileType("HAR") { Patterns = ["*.har", "*.json"] }]
                });
                if (files.Count == 0) return;
                using var file = files[0];
                request.Token.ThrowIfCancellationRequested();
                await using var stream = await file.OpenReadAsync();
                result = await HarDomains.ReadAsync(stream, request.Token);
            }
            else result = await HarDomains.ReadAsync(input, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (result.Domains.Count == 0) dnsMessage = "HarEmpty";
            else
            {
                ResetDnsData();
                har = result;
                observations = result.Domains;
            }
            DnsLogEditor.IsExpanded = true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (!request.IsCancellationRequested)
            {
                dnsMessage = "HarError";
                DnsLogEditor.IsExpanded = true;
            }
        }
        finally { dnsRead = null; RenderDnsLog(); }
    }

    internal async Task ImportDnsLogAsync(bool background, Stream? input = null)
    {
        if (dnsRead != null || background && dnsLog == null) return;
        using var request = new CancellationTokenSource();
        dnsRead = request;
        dnsMessage = null;
        RenderDnsLog();
        try
        {
            DnsQueryLog log;
            if (input == null)
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = T(background ? "OpenDnsBackground" : "OpenDnsLog"),
                    FileTypeFilter = [new FilePickerFileType("DNS") { Patterns = ["*.log", "*.txt", "*.tsv", "*.csv"] },
                        FilePickerFileTypes.All]
                });
                if (files.Count == 0) return;
                using var file = files[0];
                request.Token.ThrowIfCancellationRequested();
                await using var stream = await file.OpenReadAsync();
                log = await DnsQueryLog.ReadAsync(stream, request.Token);
            }
            else log = await DnsQueryLog.ReadAsync(input, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (log.Accepted == 0)
            {
                dnsMessage = "DnsEmpty";
                return;
            }
            routerBaseline = null;
            if (background)
            {
                dnsBackground = log;
                SelectDnsClient();
            }
            else SetActivity(log, null);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
        {
            if (!request.IsCancellationRequested) dnsMessage = "DnsReadFailed";
        }
        finally
        {
            dnsRead = null;
            RenderDnsLog();
        }
    }

    private void SetActivity(DnsQueryLog log, DnsQueryLog? background)
    {
        var previous = background == null ? null : DnsClient.SelectedItem as string;
        dnsLog = log;
        dnsBackground = background;
        var clients = log.Clients.ToArray();
        DnsClient.ItemsSource = clients;
        DnsClient.SelectedIndex = clients.Length == 1 ? 0 : Array.IndexOf(clients, previous);
        DnsFilter.Text = "";
        SelectDnsClient();
    }

    private async Task ReadRouterDnsAsync(bool compare)
    {
        var device = session;
        var baseline = compare ? routerBaseline : null;
        if (!connected || device == null || dnsRead != null || compare && baseline == null) return;
        using var request = new CancellationTokenSource();
        dnsRead = request;
        dnsMessage = null;
        RenderDnsLog();
        try
        {
            var snapshot = await device.ReadDnsLogAsync(baseline, request.Token);
            if (request.IsCancellationRequested || session != device || currentPage != "services") return;
            if (snapshot.Queries.Accepted == 0)
            {
                if (compare) dnsMessage = "RouterDnsNoNew";
                else
                {
                    ResetDnsData();
                    dnsMessage = "RouterDnsEmpty";
                    routerBaseline = snapshot;
                }
                return;
            }
            SetActivity(snapshot.Queries, baseline?.Queries);
            routerBaseline = compare ? null : snapshot;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (request.IsCancellationRequested) return;
            if (ex.Kind == RouterError.StateMismatch) routerBaseline = null;
            dnsMessage = ex.Kind switch
            {
                RouterError.StateMismatch => "RouterDnsRotated",
                RouterError.AuthenticationFailed or RouterError.AccessDenied => "PermissionError",
                RouterError.UnsupportedProtocol or RouterError.InvalidResponse => "RouterDnsUnsupported",
                RouterError.Timeout => "TimeoutError",
                _ => "NetworkError"
            };
        }
        finally
        {
            dnsRead = null;
            RenderDnsLog();
        }
    }

    private void SelectDnsClient()
    {
        selectedDomains.Clear();
        if (dnsMessage == "DnsSelectionError") dnsMessage = null;
        dnsPage = 0;
        observations = DnsClient.SelectedItem is string client && dnsLog != null ? dnsLog.Observe(client, dnsBackground) : [];
        RenderDnsLog();
    }

    private void RenderDnsLog()
    {
        RenderObservation();
        OpenHar.Content = T("OpenHar");
        OpenHar.IsEnabled = dnsRead == null;
        DnsSources.IsVisible = DnsClient.IsVisible = har == null;
        DnsLogEditor.Header = T(har == null ? "DnsLogEditor" : "HarDomains");
        RouterDnsHint.Text = T(connected ? "RouterDnsHint" : "RouterDnsConnect");
        ReadRouterDns.Content = T("ReadRouterDns");
        CompareRouterDns.Content = T("CompareRouterDns");
        ReadRouterDns.IsEnabled = connected && session != null && dnsRead == null;
        CompareRouterDns.IsEnabled = ReadRouterDns.IsEnabled && routerBaseline != null;
        DnsLogHint.Text = T("DnsLogHint");
        OpenDnsLog.Content = T("OpenDnsLog");
        OpenDnsBackground.Content = T("OpenDnsBackground");
        ClearDnsLog.Content = T("ClearDnsLog");
        OpenDnsLog.IsEnabled = dnsRead == null;
        OpenDnsBackground.IsEnabled = dnsRead == null && dnsLog != null;
        ClearDnsLog.IsEnabled = !Observing && (dnsRead != null || dnsLog != null || dnsMessage != null || har != null);
        DnsLogResults.IsVisible = dnsLog != null || har != null;
        DnsLogResults.IsEnabled = dnsRead == null;
        DnsClient.PlaceholderText = T("DnsClient");
        DnsFilter.Watermark = T("DnsFilter");
        PreviousDns.Content = T("PreviousDns");
        NextDns.Content = T("NextDns");
        DnsLogStatus.Text = dnsRead != null ? T("Loading") : dnsMessage != null ? T(dnsMessage) :
            har != null ? string.Format(culture, T("HarCount"), har.Domains.Count, har.Skipped) :
            dnsLog == null ? "" : string.Format(culture, T("DnsReadCount"), dnsLog.Accepted, dnsLog.Skipped);
        if (dnsMessage != null && dnsMessage != "DnsSelectionError" && (dnsLog != null || har != null) && dnsRead == null)
            DnsLogStatus.Text += "\n" + T("DnsPreviousLog");
        if (dnsBackground != null && dnsRead == null)
        {
            DnsLogStatus.Text += "\n" + string.Format(culture, T("DnsBackgroundCount"), dnsBackground.Accepted, dnsBackground.Skipped);
            if (DnsClient.SelectedItem is string client && !dnsBackground.Clients.Contains(client))
                DnsLogStatus.Text += "\n" + T("DnsMissingClient");
        }
        ShowDnsRows();
    }

    private void ShowDnsRows()
    {
        var term = DnsFilter.Text?.Trim() ?? "";
        var rows = observations.Where(row => row.Domain.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
        dnsPage = Math.Clamp(dnsPage, 0, Math.Max(0, (rows.Length - 1) / DnsPageSize));
        var start = dnsPage * DnsPageSize;
        PreviousDns.IsVisible = NextDns.IsVisible = rows.Length > DnsPageSize;
        PreviousDns.IsEnabled = dnsPage > 0;
        NextDns.IsEnabled = start + DnsPageSize < rows.Length;
        DnsLogSummary.Text = har == null && DnsClient.SelectedItem == null ? T("DnsClient") : rows.Length == 0 ? T("DnsNoMatch") :
            string.Format(culture, T("DnsPage"), start + 1, Math.Min(rows.Length, start + DnsPageSize), rows.Length);
        DnsRows.Children.Clear();
        DnsScroll.Offset = default;
        foreach (var row in rows.Skip(start).Take(DnsPageSize))
        {
            var label = $"{row.Domain} · {row.Queries}";
            if (row.BackgroundQueries > 0) label += " · " + string.Format(culture, T("DnsBackground"), row.BackgroundQueries);
            var check = new CheckBox
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                IsChecked = selectedDomains.Contains(row.Domain)
            };
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true) selectedDomains.Add(row.Domain);
                else selectedDomains.Remove(row.Domain);
                UpdateDnsSelection();
            };
            DnsRows.Children.Add(check);
        }
        UpdateDnsSelection();
    }

    private void UpdateDnsSelection()
    {
        AddDnsDomains.Content = string.Format(culture, T("AddDnsDomains"), selectedDomains.Count);
        AddDnsDomains.IsEnabled = selectedDomains.Count > 0;
    }
}
