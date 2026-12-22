using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

internal sealed class DnsDomainRow(DnsAddressEntry entry, string unnamed) : INotifyPropertyChanged
{
    public string Domain { get; } = entry.Domain.Length == 0 ? unnamed : entry.Domain;
    public string IPv4 { get; } = string.Join('\n', entry.IPv4);
    public string IPv6 { get; } = string.Join('\n', entry.IPv6);
    public bool HasIPv4 => IPv4.Length > 0;
    public bool HasIPv6 => IPv6.Length > 0;
    public string IPv4Title { get; } = $"IPv4 · {entry.IPv4.Count}";
    public string IPv6Title { get; } = $"IPv6 · {entry.IPv6.Count}";

    public bool Expanded
    {
        get;
        set
        {
            if (value == field) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Expanded)));
        }
    } = true;

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow
{
    private (IReadOnlyList<DnsAddressEntry>? Entries, string? Language) displayedDns;

    private void RenderDnsAddresses(DnsRouteList list, DnsListStatus? status)
    {
        DnsAddressTotals.Text = $"{T("DnsTotal")}    IPv4  {status?.IPv4?.ToString(culture) ?? "—"}   ·   IPv6  {status?.IPv6?.ToString(culture) ?? "—"}";
        var details = new List<string>();
        if (list.Unsupported == "DnsListComplexRoute") details.AddRange(list.RouteOptions);
        if (status?.Entries.Count is not > 0)
        {
            var empty = status is { IPv4: 0, IPv6: 0 } ? "DnsCacheEmpty" : "DnsNoAddresses";
            details.Add(T(dnsListRead != null ? "DnsListReading" : dnsListError ?? empty));
        }
        DnsListDetails.Text = string.Join('\n', details);
        DnsListDetails.IsVisible = details.Count > 0;

        // Сортировка и фильтр в соседней таблице не должны раскрывать свёрнутые домены.
        if (displayedDns != (status?.Entries, culture.Name))
        {
            displayedDns = (status?.Entries, culture.Name);
            var unnamed = T("DnsUnnamedDomain");
            DnsAddressGroups.ItemsSource = displayedDns.Entries?.Select(e => new DnsDomainRow(e, unnamed)).ToArray();
            DnsAddressView.ScrollToHome();
        }
        RenderDnsFoldButton();
    }

    private void RenderDnsFoldButton()
    {
        DnsFoldAll.IsVisible = DnsAddressGroups.ItemCount > 1;
        DnsFoldAll.Content = T(DnsAddressGroups.Items.Cast<DnsDomainRow>().Any(row => row.Expanded)
            ? "DnsCollapseAll" : "DnsExpandAll");
    }

    private void ToggleDnsDomain(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: DnsDomainRow row }) return;
        row.Expanded = !row.Expanded;
        RenderDnsFoldButton();
    }

    private void ToggleAllDnsDomains(object? sender, RoutedEventArgs args)
    {
        var rows = DnsAddressGroups.Items.Cast<DnsDomainRow>();
        var expand = !rows.Any(row => row.Expanded);
        foreach (var row in rows) row.Expanded = expand;
        DnsAddressView.ScrollToHome();
        RenderDnsFoldButton();
    }
}
