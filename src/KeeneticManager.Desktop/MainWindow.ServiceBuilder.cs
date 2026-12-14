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
            CustomServiceEditor.IsExpanded = true;
            CustomName.Focus();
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
        foreach (var network in manualProfile?.Networks ?? [])
            PreviewRows.Children.Add(new TextBlock { Text = $"{network} · {T("ManualNetwork")}" });
        foreach (var failed in previewSnapshot.Answers.Where(answer => answer.Addresses.Length == 0))
            PreviewRows.Children.Add(new TextBlock { Text = $"{failed.Domain} · {T("DnsNoAddress")}", TextWrapping = TextWrapping.Wrap });

        var sources = previewSnapshot.Answers.SelectMany(answer => answer.Addresses.Select(ip => (ip, answer.Domain)));
        foreach (var group in sources.GroupBy(item => item.ip))
        {
            var ip = group.Key;
            var address = IPAddress.Parse(ip);
            var covered = manualProfile?.Networks.Any(network => network.Contains(address)) == true;
            var label = $"{ip}/32 · " + string.Join(", ", group.Select(item => item.Domain));
            if (covered) label += " · " + T("CoveredManually");
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
                bytes[0] == 192 && bytes[1] == 168 || draft?.IsLocalAddress(address) == true)
                label += " · " + T("PrivateAddressHint");
            var choice = new CheckBox
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                IsChecked = !excludedAddresses.Contains(ip),
                IsEnabled = !covered
            };
            choice.IsCheckedChanged += (_, _) =>
            {
                if (choice.IsChecked == true) excludedAddresses.Remove(ip);
                else excludedAddresses.Add(ip);
                UpdateSelectedNetworks();
            };
            PreviewRows.Children.Add(choice);
        }
    }

    private void UpdateSelectedNetworks()
    {
        if (previewSnapshot == null) return;
        var answers = previewSnapshot.Answers.Select(answer => answer with
        {
            Addresses = answer.Addresses.Where(address => !excludedAddresses.Contains(address)).ToArray()
        }).ToArray();
        previewProfile = answers.Any(answer => answer.Addresses.Length == 0) ? null :
            ServiceProfile.FromSavedProfile(CustomName.Text!.Trim(), (previewSnapshot with { Answers = answers }).Serialize());
        UpdateBuilderButtons();
    }

    private void UpdateBuilderButtons()
    {
        var busy = previewRequest != null;
        CancelPreview.IsVisible = busy;
        PreviewService.IsEnabled = !busy && !Observing;
        SaveCustomService.IsEnabled = !Observing && !busy && serviceRead == null &&
            (string.IsNullOrWhiteSpace(CustomDomains.Text) || previewProfile != null);
        PreviewSummary.Text = busy ? T("ResolvingDomains") : previewSnapshot == null ? "" :
            previewProfile == null ? T("IncompleteDns") :
            string.Format(culture, T("PreviewCount"), previewProfile.Domains.Count, previewProfile.Networks.Count);
    }

    private void RenderServiceBuilder()
    {
        if (previewSnapshot != null && previewLanguage != culture.Name) BuildPreviewRows();
        RenderDnsLog();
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
