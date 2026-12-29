using System.Net;
using Avalonia.Controls;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private ServiceDifference? SelectedDifference()
    {
        int index = ChangedServices.SelectedIndex;
        if (index < 0) return null;
        return index < catalogDifferences.Count ? catalogDifferences[index] :
            localChanges.Values.ElementAtOrDefault(index - catalogDifferences.Count)?.Difference;
    }

    private string UpdateResult => updateRequest != null ? T("CheckingLists") :
        preferences.Failures > 0 ? T("CheckFailed") : preferences.Last == null ? T("NeverChecked") :
        UpdatesCount == 0 ? T("NoUpdates") : string.Format(culture, T("UpdatesFound"), UpdatesCount);

    private string LocalTime(DateTimeOffset? time) => time?.ToLocalTime().ToString("g", culture) ?? "—";

    private RouterFirmware? AvailableFirmware => HasFirmwareRouter && firmwareOffer is { CanInstall: true } ? firmwareOffer : null;
    private int AvailableUpdatesCount => UpdatesCount + (availableRelease != null ? 1 : 0) + (AvailableFirmware != null ? 1 : 0);
    private string UpdateDetails => string.Join("\n", new[] { FirmwareUpdateHint.Text, AppUpdateHint.Text, ListUpdateHint.Text }
        .Where(text => !string.IsNullOrEmpty(text)));

    private void RenderUpdateIndicators()
    {
        int count = AvailableUpdatesCount;
        var firmware = AvailableFirmware;
        var title = T("Updates");
        UpdatesLabel.Text = title;
        UpdatesPageButton.Classes.Set("updateReady", count > 0);
        UpdatesBadge.IsVisible = count > 0;
        UpdatesBadgeCount.Text = count > 0 ? count.ToString(culture) : "";
        var oldFirmware = FirmwareUpdateHint.Text;
        ShowSource(FirmwareUpdateHint, FirmwareBadge, FirmwarePanel, firmware == null ? null : $"KeeneticOS {firmware.Available}");
        ShowSource(AppUpdateHint, AppUpdateBadge, AppUpdatePanel, availableRelease == null ? null : $"Keenetic Manager {availableRelease}");
        ShowSource(ListUpdateHint, ListUpdateBadge, ListUpdatePanel,
            UpdatesCount == 0 ? null : $"{T("ServiceListsHeading")} · {UpdatesCount.ToString(culture)}");
        FirmwareBadgeLabel.Text = T("FirmwareUpdateReady");
        ListUpdateBadgeLabel.Text = UpdatesCount == 0 ? "" : string.Format(culture, T("UpdatesFound"), UpdatesCount);
        Avalonia.Automation.AutomationProperties.SetName(UpdatesPageButton,
            count == 0 ? title : $"{title} · {UpdatesBadgeCount.Text}");
        Avalonia.Automation.AutomationProperties.SetHelpText(UpdatesPageButton, UpdateDetails);
        if (FirmwareUpdateHint.Text != oldFirmware) RenderTray();

        static void ShowSource(TextBlock hint, Border badge, Border panel, string? text)
        {
            hint.Text = text ?? "";
            hint.IsVisible = badge.IsVisible = text != null;
            panel.Classes.Set("updateReady", text != null);
        }
    }

    private void RenderCatalogNotice()
    {
        bool loading = updateRequest != null && catalog == null;
        bool failed = catalogCheckFailed && updateRequest == null;
        CatalogNotice.IsVisible = loading || failed;
        CatalogNoticeText.Text = loading ? T("CatalogLoading") : catalog == null ? T("CatalogMissing") :
            string.Format(culture, T("CatalogOffline"), catalog.Date.ToString("d", culture));
        RetryCatalog.IsVisible = failed;
        RetryCatalog.IsEnabled = CanCheck;
        RetryCatalog.Content = T("RetryCatalog");
        UpdateServiceGrouping();
        RenderCatalogStatus();
        MatchRoutes.IsEnabled = matchingRequest == null && (catalog != null || updateRequest == null) &&
            routeAnalysis?.Entries.Any(e => !e.HasComment) == true;
    }

    private void RenderUpdates()
    {
        if (!updatesInitialized || renderingUpdates) return;
        renderingUpdates = true;
        try
        {
            RenderUpdateIndicators();
            ListsHeading.Text = T("ServiceListsHeading");
            ListPreferences.Header = T("ListPreferences");
            UpdatesIntro.Text = T("UpdatesIntro");
            BackgroundLabel.Text = T("BackgroundLabel");
            StartAtLogin.Content = T("StartAtLogin");
            StartAtLogin.IsEnabled = preferences.Background;
            FrequencyLabel.Text = T("FrequencyLabel");
            CheckFrequency.ItemsSource = Intervals.Select(hours => hours == 0 ? T("NoSchedule") :
                string.Format(culture, T("HourInterval"), hours)).ToArray();
            CheckFrequency.SelectedIndex = Array.IndexOf(Intervals, preferences.Hours);
            CheckFrequency.IsEnabled = preferences.Background;
            CheckDomainsLabel.Text = T("CheckDomainsLabel");
            CheckUpdates.Content = T("CheckNow");
            Avalonia.Automation.AutomationProperties.SetName(CheckUpdates, T("CheckUpdates"));
            CheckUpdates.IsVisible = updateRequest == null;
            CheckUpdates.IsEnabled = CanCheck;
            CancelUpdates.Content = T("Cancel");
            CancelUpdates.IsVisible = updateRequest != null;
            RenderCatalogNotice();
            UpdateStatus.Text = UpdateResult;
            UpdateStatus.IsVisible = UpdatesCount == 0 || updateRequest != null || preferences.Failures > 0;
            var due = preferences.Due;
            UpdateTiming.Text = string.Format(culture, T("UpdateTimes"), LocalTime(preferences.Last),
                LocalTime(preferences.Success), due == null ? "—" : due <= DateTimeOffset.UtcNow ? T("DueNow") : LocalTime(due));
            UpdateWarning.Text = string.Join("\n", new[] {
                updateStorageError ? T("UpdateStorageError") : null,
                preferences.Background && !TrayAvailable ? T("NoTray") : null,
                updateFailures.Count > 0 ? string.Join(", ", updateFailures) : null
            }.OfType<string>());
            UpdateWarning.IsVisible = UpdateWarning.Text.Length > 0;
            UpdateVersions.Text = string.Format(culture, T("CatalogVersions"), catalog?.Revision[..12] ?? "—",
                (pendingCatalog ?? catalog)?.Revision[..12] ?? "—");
            var selected = ChangedServices.SelectedIndex;
            ChangedServices.ItemsSource = catalogDifferences.Select(d => "RockBlack · " + ServiceProfile.DisplayLabel(d.Name))
                .Concat(localChanges.Keys.Select(name => "DNS · " + name)).ToArray();
            ChangedServices.SelectedIndex = UpdatesCount == 0 ? -1 : Math.Clamp(selected, 0, UpdatesCount - 1);
            ChangedServices.IsVisible = UpdatesCount > 0;
            PreviousChanges.Content = T("PreviousChanges");
            NextChanges.Content = T("NextChanges");
            AcceptUpdates.Content = T("AcceptUpdates");
            AcceptUpdates.IsVisible = pendingCatalog != null;
            AcceptUpdates.IsEnabled = CanCheck && draft is null or { PlanCount: 0 };
            ReviewProfileUpdate.Content = T("ReviewProfileUpdate");
            RenderDifference();
            RenderTray();
        }
        finally { renderingUpdates = false; }
    }

    private void RenderDifference()
    {
        var change = SelectedDifference();
        DifferenceSummary.IsVisible = DifferenceLines.IsVisible = change != null;
        PreviousChanges.IsVisible = NextChanges.IsVisible = false;
        ReviewProfileUpdate.IsVisible = change != null && ChangedServices.SelectedIndex >= catalogDifferences.Count;
        ReviewProfileUpdate.IsEnabled = CanCheck && CanRefreshService && refreshSource == null;
        if (change == null || currentPage != "updates") return;
        DifferenceSummary.Text = string.Format(culture, T("UpdateCounts"), change.Added.Length,
            change.Removed.Length, change.NewDomains.Length, change.RemovedDomains.Length);
        var lines = change.Added.Select(network => "+ " + network + NetworkContext(network))
            .Concat(change.Removed.Select(network => "− " + network + NetworkContext(network)))
            .Concat(change.NewDomains.Select(domain => "+ " + domain))
            .Concat(change.RemovedDomains.Select(domain => "− " + domain));
        int count = change.Added.Length + change.Removed.Length + change.NewDomains.Length + change.RemovedDomains.Length;
        if (differenceOffset >= count || differenceOffset < 0) differenceOffset = 0;
        DifferenceLines.Text = count == 0 ? T("SameNetworks") :
            string.Join('\n', lines.Skip(differenceOffset).Take(DifferencePage));
        PreviousChanges.IsVisible = differenceOffset > 0;
        NextChanges.IsVisible = differenceOffset + DifferencePage < count;
    }

    private string NetworkContext(IPNetwork network)
    {
        if (report == null) return "";
        var overlaps = report.Routes.Where(route =>
        {
            if (route.Network == "0.0.0.0/0") return false;
            var other = IPNetwork.Parse(route.Network);
            return network.Contains(other.BaseAddress) || other.Contains(network.BaseAddress);
        }).Select(route =>
        {
            var owners = ServiceOwnership.Read(route).Where(part => network.Contains(part.Network.BaseAddress) ||
                part.Network.Contains(network.BaseAddress)).Select(part => part.Owner).Distinct().ToArray();
            var label = owners.Length == 0 ? T("ManualNetwork") : string.Join(", ", owners.Select(ServiceProfile.DisplayLabel));
            return $"{route.Network} · {route.Fields.DisplayExit} · {label}";
        });
        var details = string.Join(" | ", overlaps);
        return details.Length == 0 ? "" : $"    [{details}]";
    }
}
