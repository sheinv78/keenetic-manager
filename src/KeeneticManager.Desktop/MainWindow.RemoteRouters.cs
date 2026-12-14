using Avalonia.Controls;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private bool IsRemote => RemoteMode.IsChecked == true;
    private bool remoteSession;
    private string RemoteFile => addressFile + ".remote";
    private string[] remoteAddresses = [];
    private string? localInput;
    private string? localUsername;
    private string? remoteInput;

    internal static bool TryRemoteAddress(string? text, out Uri? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var host = text.Trim();
        if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) host = host[8..];
        if (host.EndsWith('/')) host = host[..^1];
        if (host.Length == 0 || host.EndsWith(':') || host.Any(char.IsWhiteSpace) ||
            host.IndexOfAny(['/', '\\', '@', '?', '#', '%']) >= 0) return false;
        return TryAddress("https://" + host, out address) && address!.Port > 0 &&
            address.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;
    }

    private void InitializeRemoteRouters()
    {
        try
        {
            if (File.Exists(RemoteFile))
                remoteAddresses = File.ReadLines(RemoteFile, LocalTextFile.Utf8)
                    .Where(line => line.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                        TryRemoteAddress(line, out _))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException) { }
        RecentRouters.ItemsSource = remoteAddresses;
        RemoteMode.IsCheckedChanged += (_, _) =>
        {
            SetPasswordVisibility(false);
            Password.Text = "";
            if (IsRemote)
            {
                localInput = Address.Text;
                localUsername = UserName.Text;
                Address.Text = remoteInput ?? remoteAddresses.FirstOrDefault() ?? "";
                UserName.Text = "admin";
            }
            else
            {
                remoteInput = Address.Text;
                Address.Text = localInput;
                UserName.Text = localUsername;
            }
            Candidates.IsVisible = CandidatesLabel.IsVisible = !IsRemote && Candidates.ItemCount > 0;
            connectionMessage = null;
            Translate();
        };
        RecentRouters.SelectionChanged += (_, _) =>
        {
            if (RecentRouters.SelectedItem is string endpoint) Address.Text = endpoint;
        };
        Address.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBox.TextProperty) return;
            if (IsRemote || SelectedRouter != null) Password.Text = "";
            UpdateRemoteSelection();
            UpdateConnectLabel();
        };
        ForgetRouter.Click += (_, _) =>
        {
            if (RecentRouters.SelectedItem is not string endpoint) return;
            try
            {
                SaveRemoteAddresses(remoteAddresses.Where(item => item != endpoint).ToArray());
                Address.Text = "";
                connectionMessage = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { connectionMessage = "HistoryError"; }
            Translate();
        };
    }

    private void SaveRemoteAddresses(string[] addresses)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RemoteFile)!);
        File.WriteAllLines(RemoteFile, addresses);
        remoteAddresses = addresses;
        RecentRouters.ItemsSource = addresses;
        UpdateRemoteSelection();
    }

    private void UpdateRemoteSelection()
    {
        RemoteHistory.IsVisible = SelectedRouter == null && IsRemote && remoteAddresses.Length > 0;
        RecentRouters.SelectedItem = IsRemote ? remoteAddresses.FirstOrDefault(item => item == Address.Text) : null;
        ForgetRouter.IsEnabled = RecentRouters.SelectedItem != null;
    }

    private bool TryInputAddress(out Uri? address) => IsRemote
        ? TryRemoteAddress(Address.Text, out address)
        : TryAddress(Address.Text?.Trim(), out address);

    private void UpdateConnectLabel()
    {
        var refresh = connected && draft?.Address is { } origin && remoteSession == IsRemote && activeRouter?.Id == SelectedRouter?.Id &&
            TryInputAddress(out var endpoint) && SameRouter(origin, endpoint!);
        ConnectButton.Content = T(refresh ? "Refresh" : "Connect");
    }
}
