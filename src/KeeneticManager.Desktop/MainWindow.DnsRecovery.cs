using System.Security.Cryptography;
using System.Text;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private byte[]? dnsRestoreData;

    private string DnsRestoreFile(Uri origin)
    {
        var scope = $"{activeRouter?.Id:N}|{origin.AbsoluteUri}";
        return addressFile + ".dns-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))) + ".json";
    }

    private void LoadDnsReturn(DnsStatus status)
    {
        dnsRestoreData = null;
        if (draft?.Address is not { } origin) return;
        var path = DnsRestoreFile(origin);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length is > 0 and <= 1048576)
            {
                var data = File.ReadAllBytes(path);
                if (draft.CanRestoreDns(data)) dnsRestoreData = data;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var selected = DnsProvider.SelectedItem as string;
        DnsProvider.ItemsSource = status.ProviderInterfaces;
        DnsProvider.SelectedItem = selected != null && status.ProviderInterfaces.Contains(selected) ? selected :
            status.ProviderInterfaces.Count == 1 ? status.ProviderInterfaces[0] : null;
    }

    private bool UpdateDnsReturn(RouteDraft approved, RouteDraft saved)
    {
        if (!approved.SecureDnsOnly && !approved.ReturningDns) return true;
        if (saved.Address == null) return false;
        var path = DnsRestoreFile(saved.Address);
        try
        {
            if (approved.ReturningDns)
            {
                File.Delete(path);
                return true;
            }
            var data = approved.CreateDnsRestorePoint(saved);
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var file = new FileStream(temporary, options)) file.Write(data);
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RouterException) { return false; }
    }

    private void RenderDnsReturn()
    {
        DnsAdvanced.IsVisible = LocalDns && dnsStatus is { MatchesSnapshot: true } &&
            (dnsStatus.Mode == DnsMode.Strict || dnsRestoreData != null);
        DnsAdvanced.Header = T("DnsAdvanced");
        DnsReturnWarning.Text = T("DnsReturnWarning");
        DnsRestore.Content = T("DnsRestore");
        DnsProviderLabel.Text = T("DnsProviderLabel");
        DnsAllowProvider.Content = T("DnsAllowProvider");
        DnsProviderPanel.IsVisible = dnsStatus?.ProviderInterfaces.Count > 0;
        DnsRestoreHint.Text = T(dnsRestoreData == null ? "DnsRestoreMissing" : "DnsRestoreHint");
        bool ready = DnsAdvanced.IsVisible && CanEditServices && draft?.PlanCount == 0 && resolverRead == null && dnsInspection == null;
        DnsRestore.IsEnabled = ready && dnsRestoreData != null;
        DnsProvider.IsEnabled = ready;
        DnsAllowProvider.IsEnabled = ready && DnsProvider.SelectedItem is string id && dnsStatus!.ProviderInterfaces.Contains(id);
    }

    private void PreviewDnsReturn(string? provider)
    {
        if (currentPage != "resolver" || !LocalDns || !CanEditServices || draft == null || dnsStatus == null ||
            !(provider == null ? DnsRestore : DnsAllowProvider).IsEnabled) return;
        try
        {
            draft.StageDnsReturn(dnsStatus, dnsRestoreData, provider);
            OpenDraft();
        }
        catch (RouterException)
        {
            resolverIssue = "ResolverUnsupported";
            RenderResolver();
        }
    }
}
