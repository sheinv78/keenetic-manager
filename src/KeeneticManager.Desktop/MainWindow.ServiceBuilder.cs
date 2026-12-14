using System.Net;
using Avalonia.Controls;
using Avalonia.Media;
using KeeneticManager.Core;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> resolveDomain;
    private CancellationTokenSource? previewRequest;
    private CustomServiceSnapshot? previewSnapshot;
    private ServiceProfile? previewProfile;
    private ServiceProfile? manualProfile;
    private readonly HashSet<string> excludedAddresses = [];
    private string? previewLanguage;

    private void InitializeServiceBuilder()
    {
        foreach (var input in new[] { CustomName, CustomDomains, CustomNetworks })
            input.PropertyChanged += (_, args) =>
            {
                if (args.Property == TextBox.TextProperty) InvalidateServicePreview();
            };
        ImportSources.Collapsed += (_, _) => StopObserving();
        CustomNetworks.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty && !string.IsNullOrWhiteSpace(CustomNetworks.Text))
                ManualNetworks.IsExpanded = true;
        };
        InitializeDnsLog();
        PreviewService.Click += async (_, _) => await PreviewServiceAsync();
        CancelPreview.Click += (_, _) => previewRequest?.Cancel();
        CopyServiceInputs.Click += (_, _) =>
        {
            if (serviceProfile?.Snapshot is not { } snapshot) return;
            InvalidateServicePreview();
            CustomName.Text = "";
            CustomNetworks.Text = snapshot.Networks;
            CustomDomains.Text = string.Join('\n', serviceProfile.Domains);
            ShowServiceEditor(true);
        };
    }

    private void InvalidateServicePreview()
    {
        previewRequest?.Cancel();
        previewSnapshot = null;
        manualProfile = previewProfile = null;
        excludedAddresses.Clear();
        customMessage = null;
        CustomStatus.Text = PreviewSummary.Text = "";
        PreviewRows.Children.Clear();
        UpdateBuilderButtons();
    }

    private async Task PreviewServiceAsync()
    {
        if (previewRequest != null) return;
        InvalidateServicePreview();
        using var request = new CancellationTokenSource();
        previewRequest = request;
        var name = CustomName.Text?.Trim() ?? "";
        var networks = CustomNetworks.Text ?? "";
        var domains = CustomDomains.Text ?? "";
        RenderServices();
        try
        {
            // Проверяем все локальные поля до первого DNS-запроса.
            if (string.IsNullOrWhiteSpace(networks))
            {
                if (string.IsNullOrWhiteSpace(domains) || !ServiceProfile.ValidCustomName(name))
                    throw new InvalidDataException();
            }
            else manualProfile = ServiceProfile.FromNetworks(name, networks);
            var snapshot = await CustomServiceSnapshot.ResolveAsync(domains, networks, resolveDomain, request.Token);
            request.Token.ThrowIfCancellationRequested();
            previewSnapshot = snapshot;
            BuildPreviewRows();
            UpdateSelectedNetworks();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (InvalidDataException) { customMessage = "InvalidServiceInput"; }
        finally
        {
            previewRequest = null;
            RenderServices();
        }
    }

    private void BuildPreviewRows()
    {
        PreviewRows.Children.Clear();
        if (previewSnapshot == null) return;
        previewLanguage = culture.Name;
        BuildAddressRows(PreviewRows, previewSnapshot, manualProfile, excludedAddresses, UpdateSelectedNetworks);
    }

    private void BuildAddressRows(StackPanel rows, CustomServiceSnapshot snapshot, ServiceProfile? manual,
        HashSet<string> excluded, Action selectionChanged)
    {
        rows.Children.Clear();
        foreach (var network in manual?.Networks ?? [])
            rows.Children.Add(new TextBlock { Text = $"{network} · {T("ManualNetwork")}" });
        foreach (var failed in snapshot.Answers.Where(answer => answer.Addresses.Length == 0))
            rows.Children.Add(new TextBlock { Text = $"{failed.Domain} · {T("DnsNoAddress")}", TextWrapping = TextWrapping.Wrap });

        var sources = snapshot.Answers.SelectMany(answer => answer.Addresses.Select(ip => (ip, answer.Domain)));
        foreach (var group in sources.GroupBy(item => item.ip))
        {
            var ip = group.Key;
            var address = IPAddress.Parse(ip);
            var covered = manual?.Networks.Any(network => network.Contains(address)) == true;
            var label = $"{ip}/32 · " + string.Join(", ", group.Select(item => item.Domain));
            if (covered) label += " · " + T("CoveredManually");
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
                bytes[0] == 192 && bytes[1] == 168 || draft?.IsLocalAddress(address) == true)
                label += " · " + T("PrivateAddressHint");
            var choice = new CheckBox
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                IsChecked = !excluded.Contains(ip),
                IsEnabled = !covered
            };
            choice.IsCheckedChanged += (_, _) =>
            {
                if (choice.IsChecked == true) excluded.Remove(ip);
                else excluded.Add(ip);
                selectionChanged();
            };
            rows.Children.Add(choice);
        }
    }

    private void UpdateSelectedNetworks()
    {
        if (previewSnapshot == null) return;
        var selected = previewSnapshot.SelectAddresses(excludedAddresses);
        previewProfile = selected.Answers.Any(answer => answer.Addresses.Length == 0) ? null :
            ServiceProfile.FromSavedProfile(CustomName.Text!.Trim(), selected.Serialize());
        UpdateBuilderButtons();
    }

    private void UpdateBuilderButtons()
    {
        var busy = previewRequest != null;
        bool domains = !string.IsNullOrWhiteSpace(CustomDomains.Text);
        bool manual = !string.IsNullOrWhiteSpace(CustomNetworks.Text);
        ResolutionHint.IsVisible = domains;
        PreviewService.IsVisible = (domains || !manual) && previewProfile == null && !busy;
        SaveCustomService.IsVisible = !busy && (domains ? previewSnapshot != null : manual);
        CancelPreview.IsVisible = busy;
        PreviewService.IsEnabled = domains && !busy && !Observing;
        SaveCustomService.IsEnabled = !Observing && !busy && serviceRead == null &&
            (domains ? previewProfile != null : manual);
        PreviewSummary.Text = busy ? T("ResolvingDomains") : previewSnapshot == null ? "" :
            previewProfile == null ? T("IncompleteDns") :
            string.Format(culture, T("PreviewCount"), previewProfile.Domains.Count, previewProfile.Networks.Count);
    }

    private void RenderServiceBuilder()
    {
        if (previewSnapshot != null && previewLanguage != culture.Name) BuildPreviewRows();
        RenderDnsLog();
        ManualNetworks.Header = T("ManualNetworks");
        ImportSources.Header = T("ImportSources");
        CustomDomainsLabel.Text = T("ServiceDomains");
        CustomNetworksLabel.Text = T("ServiceNetworks");
        ResolutionHint.Text = T("ResolutionHint");
        PreviewService.Content = T("PreviewService");
        CancelPreview.Content = T("Cancel");
        CopyServiceInputs.Content = T("CopyServiceInputs");
        CopyServiceInputs.IsVisible = serviceProfile?.Snapshot != null;
        SavedDomains.IsVisible = serviceProfile?.Snapshot?.Answers.Length > 0;
        SavedDomains.Text = SavedDomains.IsVisible ? string.Join('\n', serviceProfile!.Snapshot!.Answers
            .Select(answer => answer.Domain + " → " + string.Join(", ", answer.Addresses))) : "";
        UpdateBuilderButtons();
    }
}
