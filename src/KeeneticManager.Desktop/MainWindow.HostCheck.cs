using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using KeeneticManager.Core;
using KeeneticManager.Core.Router;

namespace KeeneticManager.Desktop;

public partial class MainWindow
{
    private CancellationTokenSource? hostRead;
    private HostRouteCheck? hostResult;
    private string? hostIssue;
    private bool hostCacheUnavailable;
    private bool OnHostTab => currentPage == "routes" && RouteTabs.SelectedItem == HostCheckTab;

    private void InitializeHostCheck()
    {
        HostInput.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBox.TextProperty) return;
            ResetHostCheck();
            RenderHostCheck();
        };
        HostInput.KeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter || hostRead != null) return;
            args.Handled = true;
            await CheckHostAsync();
        };
        CheckHost.Click += async (_, _) =>
        {
            if (hostRead == null) await CheckHostAsync();
            else { ResetHostCheck(); RenderHostCheck(); }
        };
        HostExclude.Click += (_, _) =>
        {
            if (!OnHostTab || !HostExclude.IsVisible || hostResult is not { } result) return;
            if (HostResults.Children.FirstOrDefault() is Border { Tag: HostRouteCheck })
                HostResults.Children.RemoveAt(0);
            else
            {
                RenderHostActions(result);
                HostCheckScroll.ScrollToHome();
            }
        };
    }

    private void ResetHostCheck()
    {
        hostRead?.Cancel();
        hostRead = null;
        hostIssue = null;
        hostCacheUnavailable = false;
        hostResult = null;
        HostExclude.IsVisible = false;
        HostResults.Children.Clear();
        HostCheckStatus.Text = "";
    }

    private async Task CheckHostAsync()
    {
        if (!OnHostTab || !CheckHost.IsEnabled || hostRead != null || report is not { } snapshot) return;
        ResetHostCheck();
        var target = HostDestination.Parse(HostInput.Text ?? "");
        if (target == null)
        {
            hostIssue = "HostInvalid";
            RenderHostCheck();
            return;
        }
        // Не храним путь, параметры или фрагмент вставленной ссылки.
        HostInput.Text = target.Name;
        var client = connected ? session : null;
        var source = VisiblePlan;
        using var request = new CancellationTokenSource();
        var token = request.Token;
        hostRead = request;
        RenderHostCheck();
        try
        {
            var addresses = await target.ResolveAsync(resolveDomain, token);
            token.ThrowIfCancellationRequested();
            var lists = source?.DnsLists;
            var rows = ViewingCache ? activeRows : null;
            Dictionary<string, DnsListStatus>? cache = null;
            if (client != null && addresses.Length > 0)
            {
                // Запрос DNS может изменить таблицу роутера. Сначала получаем адреса, затем свежие маршруты.
                rows = await client.ReadActiveRoutesAsync(token);
                token.ThrowIfCancellationRequested();
                if (lists?.Lists.Any() == true)
                {
                    try { cache = await client.ReadDnsListsAsync(token); }
                    catch (RouterException ex) when (ex.Kind != RouterError.AuthenticationFailed) { }
                }
            }
            var result = await Task.Run(() => HostRouteCheck.Build(target, addresses, snapshot, lists, rows ?? [], cache), token);
            if (token.IsCancellationRequested || !OnHostTab || snapshot != report || source != VisiblePlan || client != session) return;
            if (client != null && rows != null)
            {
                activeRows = rows;
                activeReadAt = DateTimeOffset.Now;
                activeError = null;
                ClearActiveLabels();
                SaveRouteCache();
            }
            hostCacheUnavailable = client != null && rows != null && lists?.Lists.Any() == true && cache == null;
            hostResult = result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (RouterException ex)
        {
            if (hostRead == request) hostIssue = ActiveReadIssue(ex);
        }
        finally
        {
            if (hostRead == request)
            {
                hostRead = null;
                RenderHostCheck();
                HostCheckScroll.ScrollToHome();
            }
        }
    }

    private void RenderHostCheck()
    {
        HostCheckTab.Header = T("HostCheck");
        if (!OnHostTab) return;
        HostInput.Watermark = T("HostInputHint");
        Avalonia.Automation.AutomationProperties.SetName(HostInput, HostInput.Watermark);
        CheckHost.Content = T(hostRead == null ? "HostRun" : "Cancel");
        HostExclude.Content = T("HostExclude") + "…";
        CheckHost.IsEnabled = hostRead != null || report != null && !string.IsNullOrWhiteSpace(HostInput.Text) &&
            connectionCancellation == null && applyCancellation == null && !openingFile;
        HostCheckHint.Text = T(connected ? "HostScope" : ViewingCache ? "HostCached" : "HostOffline");
        HostResults.Children.Clear();
        HostCheckStatus.Text = hostRead != null ? T("HostReading") : hostIssue != null ? T(hostIssue) :
            report == null ? T("ActiveNeedsRouter") : "";
        if (hostResult is not { } result) return;
        var hasTable = connected || ViewingCache && activeRows != null;
        var exits = result.Paths.Select(p => p.Exit).Where(exit => exit != "").Distinct().ToArray();
        var summary = result.Paths.Length == 0 ? T("HostNoAddress") : !hasTable ? T("ActiveNeedsRouter") :
            exits.Length > 1 ? T("HostMixed") : exits.Length == 1 && result.Paths.All(p => p.Exit != "") ?
            HostExit(exits[0]) : T("PathUnknown");
        HostCheckStatus.Text = $"{result.Host}   ·   {summary}" +
            (hasTable && result.Paths.Length > 0 ? $"   ·   {PathSource()}" : "");
        if (hostCacheUnavailable) HostResults.Children.Add(HostText(T("DnsListReadFailed")));
        if (report?.Skipped > 0) HostResults.Children.Add(HostText(T("HostIncomplete")));
        if (result.Domains.Length > 0)
        {
            var card = HostCard(T("HostDns"));
            foreach (var match in result.Domains) card.Children.Add(HostText(HostDnsLine(match)));
        }
        foreach (var path in result.Paths)
        {
            var chosen = path.Exit != "" ? HostExit(path.Exit) : !hasTable ? T("PathUnknown") :
                T(path.Routes.Length == 0 ? "HostNoRoute" : "HostAmbiguous");
            var card = HostCard($"{path.Address}   →   {chosen}");
            if (path.Routes.Length != 0)
            {
                var best = path.Routes[0].Network;
                var reason = best == "0.0.0.0/0" ? "HostDefault" : path.Routes.Length > 1 &&
                    path.Routes[1].Network == best ? "HostMetric" : "HostLongest";
                card.Children.Add(HostText($"{T(reason)} · {best}", true));
                foreach (var route in path.Routes)
                {
                    var via = route.Gateway is "" or "0.0.0.0" ? "" : $" · {T("Gateway")} {route.DisplayGateway}";
                    var metric = route.Metric == null ? "" : $" · {T("Metric")} {route.Metric}";
                    card.Children.Add(HostText($"{route.Network} → {ExitLabel(route.Exit)}{via}{metric}"));
                }
            }
            if (path.Saved.Length > 0)
            {
                card.Children.Add(HostText(T("HostSaved"), true));
                foreach (var rule in path.Saved)
                {
                    var comment = rule.Fields.DisplayComment;
                    card.Children.Add(HostText($"{rule.Network} → {ExitLabel(rule.Fields.Exit)}" +
                        (comment.Length > 0 ? " · " + comment : "")));
                }
            }
            if (path.Dns.Length > 0)
            {
                card.Children.Add(HostText(T("HostDnsIp"), true));
                foreach (var match in path.Dns) card.Children.Add(HostText(HostDnsLine(match)));
            }
            if (path.Exit != "" && result.Domains.Concat(path.Dns).Any(match => match.Exclusion == null &&
                match.List is { Unsupported: null, Route: { } route } && route.Interface != path.Exit))
                card.Children.Add(HostText(T("HostMismatch"), true));
        }
        HostExclude.IsVisible = connected && draft != null && result.Paths.Length > 0 &&
            (result.Paths.Any(HasHostVpn) || result.Domains.Any(IsVpnList));
    }

    private static bool IsVpnList(HostDnsMatch match) => !match.Cached && match.Exclusion == null &&
        match.List.Route is { } route && RouteDraft.IsTunnelInterface(route.Interface);

    private static bool HasHostVpn(HostPath path) =>
        RouteDraft.IsTunnelInterface(path.Exit) || path.Dns.Any(IsVpnList);

    private string HostExit(string exit) => ExitMode(exit) == RoutingMode.Unknown ? ExitLabel(exit) :
        $"{PathLabel(ExitMode(exit))} · {ExitLabel(exit)}";

    private string HostDnsLine(HostDnsMatch match)
    {
        var list = match.List;
        var exit = list.Unsupported != null ? T("DnsListAdvanced") :
            list.Route == null ? T("DnsListNone") : ExitLabel(list.Route.Interface);
        var detail = match.Exclusion != null ? $"{T("HostExcluded")} {match.Exclusion}" : exit;
        return (match.Cached ? T("HostCache") + " · " : "") + $"{list.Name} · {match.Entry} → {detail}";
    }

    private static SelectableTextBlock HostText(string text, bool heading = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = heading ? FontWeight.SemiBold : FontWeight.Normal,
        Margin = new Thickness(0, heading ? 5 : 0, 0, 0)
    };

    private StackPanel HostCard(string title)
    {
        var panel = new StackPanel { Spacing = 5 };
        var heading = HostText(title, true);
        heading.FontSize = 16;
        heading.Margin = default;
        panel.Children.Add(heading);
        HostResults.Children.Add(new Border { Classes = { "settingsCard" }, Child = panel });
        return panel;
    }

    private void RenderHostActions(HostRouteCheck result)
    {
        if (!connected || draft is not { } source || activeRows is not { } active) return;
        var addresses = result.Paths.Where(HasHostVpn).ToArray();
        var panel = new StackPanel { Spacing = 5 };
        HostResults.Children.Insert(0, new Border { Tag = result, Classes = { "settingsCard" }, Child = panel });
        if (!CanStartRoutePlan)
        {
            panel.Children.Add(HostText(T("ServicePendingPlan")));
            return;
        }
        bool isDomain = !System.Net.IPAddress.TryParse(result.Host, out _);
        var choices = new List<string>();
        if (isDomain) choices.Add($"{result.Host} · DNS");
        choices.AddRange(addresses.Select(path => $"{path.Address}/32"));
        var scope = new ComboBox { Name = "HostScopePicker", ItemsSource = choices, SelectedIndex = 0, MaxWidth = 300 };
        var via = new ComboBox { ItemTemplate = ServiceProvider.ItemTemplate, PlaceholderText = T("ChooseExit"), MaxWidth = 300 };
        SetServiceDestinations(via, source.ServiceProviders);
        var stage = new Button { Name = "HostDirect", Content = T("HostDirect"), Classes = { "accent" } };
        var note = HostText("");
        var actions = new WrapPanel();
        foreach (var control in new Control[] { scope, via, stage })
        {
            control.Margin = new Thickness(0, 5, 8, 3);
            actions.Children.Add(control);
        }
        panel.Children.Add(actions);
        panel.Children.Add(note);
        var remove = new StackPanel { Spacing = 6 };
        panel.Children.Add(remove);
        HostPath? Selected() => isDomain && scope.SelectedIndex == 0 ? null :
            addresses[scope.SelectedIndex - (isDomain ? 1 : 0)];
        bool Current() => OnHostTab && source == draft && result == hostResult && active == activeRows &&
            CanStartRoutePlan && scope.SelectedIndex >= 0;
        void Finish(string? issue)
        {
            if (issue == null) OpenDraft();
            else note.Text = T(issue);
        }
        void Choice(string label, string description, Func<string?> prepare)
        {
            var selection = scope.SelectedIndex;
            var button = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 305 }, Classes = { "excludeRule" } };
            button.Click += (_, _) =>
            {
                if (Current() && selection == scope.SelectedIndex) Finish(prepare());
            };
            remove.Children.Add(button);
            remove.Children.Add(HostText(description));
        }
        void Update()
        {
            remove.Children.Clear();
            if (scope.SelectedIndex < 0) return;
            var path = Selected();
            var value = path?.Address.ToString() ?? result.Host;
            var matches = path?.Dns ?? result.Domains;
            var blocked = path == null ? result.Paths.Any(p => source.IsProtectedHost(p.Address)) :
                source.IsProtectedHost(path.Address);
            var conflict = path != null && !RouteDraft.IsTunnelInterface(path.Exit);
            stage.IsEnabled = !blocked && !conflict && via.SelectedItem != null;
            note.Text = T(blocked ? "HostProtected" : conflict ? "HostConflict" :
                via.ItemCount == 0 ? "NoServiceProvider" : path == null ? "HostDnsScope" : "HostIpScope");
            if (blocked) return;
            if (path != null && source.HostRule(path, active) is { } rule)
            {
                var fallback = path.Without(rule.Network);
                var count = 32 - System.Net.IPNetwork.Parse(rule.Network).PrefixLength;
                var details = count == 0 ? T("HostRemoveExact") : string.Format(culture, T("HostSplit"), count, value);
                Choice($"{T("HostRemoveRule")} {rule.Network}…", details + " " + T("HostFallback") + " · " +
                    (fallback.Length == 0 ? T("PathUnknown") : HostExit(fallback)),
                    () => source.StageHostExclusion(path, active));
            }
            foreach (var match in matches.DistinctBy(m => m.List.Id).Where(m => source.CanExcludeFromDns(m, value)))
            {
                var only = match.List.Includes.SetEquals([value]);
                Choice($"{T("HostRemoveDns")} «{match.List.Name}»…", T(only ? "HostUnbind" : "HostOneList"),
                    () => source.StageHostDnsExclusion(match, value));
            }
            if (remove.Children.Count == 0)
                remove.Children.Add(HostText(T("HostNoRemoval")));
        }
        scope.SelectionChanged += (_, _) => Update();
        via.SelectionChanged += (_, _) => Update();
        Update();
        stage.Click += (_, _) =>
        {
            if (!Current() || !stage.IsEnabled || via.SelectedItem is not string provider) return;
            Finish(Selected() is { } path ? source.StageHostAddress(path, provider) : source.StageHostDomain(result, provider));
        };
    }
}
