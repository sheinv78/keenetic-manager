using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class RouteExclusivityTests : IDisposable
{
    private static readonly Uri Address = new("http://192.0.2.1");
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory();
    public void Dispose() => folder.Delete(true);
    private const string Header = "interface Wireguard0\nexit\ninterface ISP\n    ip global 1000\nexit\n";
    private const string Bare = @"ip route 20.36.0.0/14 Wireguard0 !Work  (\xd0\x90)";
    private const string Auto = "ip route 203.0.113.1/32 ISP auto !KM:Work+Calls";
    private const string Exclusive = "ip route 203.0.113.2/32 Wireguard0 auto reject !Video";
    private const string Config = Header + Bare + "\n" + Auto + "\n" + Exclusive;
    private const string Save = "system configuration save";

    [Fact]
    public void Changes_only_missing_flags_and_preserves_raw_comments_owners_and_interfaces()
    {
        var plan = new RouteDraft(Address, Config);
        Assert.Equal(2, plan.StageRouteExclusivity(plan.Report.Routes, true).Count);
        var changes = plan.Changes.ToArray();
        Assert.Equal(Bare.Replace(" !", " auto reject !"), changes[0].AddCommand);
        Assert.Equal(Auto.Replace("auto", "auto reject"), changes[1].AddCommand);
        Assert.All(changes, c => Assert.False(c.IsCommentOnly));
        Assert.False(plan.Stage([changes[0].Route], "ISP"));
        plan.Undo(changes[0].Route.Line);
        Assert.Single(plan.Changes);
        Assert.False(plan.CanBatchRoutes);
        plan.Undo(changes[1].Route.Line);
        Assert.Equal(1, plan.StageRouteExclusivity(plan.Report.Routes, false).Count);
        Assert.Equal(Exclusive.Replace(" reject", ""), Assert.Single(plan.Changes).AddCommand);
        plan.Undo(plan.Report.Routes.Last().Line);
        Assert.Equal(0, plan.StageRouteExclusivity([plan.Report.Routes.Last()], true).Count);
        Assert.Empty(plan.Changes);
        Assert.True(plan.Stage([plan.Report.Routes[1]], "Wireguard0"));
        Assert.Equal("203.0.113.1/32", plan.StageRouteExclusivity(plan.Report.Routes, true).Conflict);
        Assert.Equal("Wireguard0", Assert.Single(plan.Changes).Target);
    }

    [Theory]
    [InlineData("default ISP")]
    [InlineData("203.0.113.1/32 ISP")]
    [InlineData("203.0.113.3/32 Unknown")]
    [InlineData("203.0.113.3/32 192.0.2.2 ISP")]
    [InlineData("203.0.113.3/32 ISP metric 2")]
    [InlineData("203.0.113.3/32 ISP reject")]
    [InlineData("203.0.113.3/32 ISP auto !Bad; comment")]
    public void One_unsafe_rule_blocks_the_whole_selection(string rule)
    {
        var plan = new RouteDraft(Address, Config + "\nip route " + rule);
        Assert.NotNull(plan.StageRouteExclusivity(plan.Report.Routes, true).Conflict);
        Assert.Empty(plan.Changes);
    }

    [Theory]
    [InlineData(true, 1288)]
    [InlineData(false, 3)]
    public async Task Replaces_adjacent_pairs_checks_each_batch_and_saves_once(bool batch, int count)
    {
        var router = new Device(Header + string.Join('\n', Enumerable.Range(0, count)
            .Select(i => $"ip route 100.64.{i / 256}.{i % 256}/32 Wireguard0 auto !Work")));
        var plan = new RouteDraft(Address, router.Saved) { BatchRoutes = batch };
        Assert.Equal(count, plan.StageRouteExclusivity(plan.Report.Routes, true).Count);
        using var client = new RouterClient(Address, router);
        var saved = await ApplyJournal.ApplyAsync(Path.Combine(folder.FullName, "plan.db"), client, plan, _ => { }, default);
        Assert.Equal(router.Running, saved);
        Assert.Equal((batch ? (count + 15) / 16 : 2 * count) + 1, router.Writes.Count);
        Assert.Equal(Save, Assert.Single(router.Writes[^1]));
        var rules = new RouteDraft(Address, saved).Report.Routes;
        Assert.Equal(count, rules.Count);
        Assert.All(rules, r => Assert.Equal("Wireguard0 auto reject !Work", r.Parameters));
    }

    [Fact]
    public async Task Restart_in_the_middle_of_an_exclusivity_pair_only_adds_the_missing_rule_before_saving()
    {
        var path = Path.Combine(folder.FullName, "plan.db");
        var plan = new RouteDraft(Address, Config) { BatchRoutes = true };
        Assert.Equal(2, plan.StageRouteExclusivity(plan.Report.Routes, true).Count);
        using (var journal = new ApplyJournal(path)) journal.Begin(plan);
        var changes = plan.Changes.ToArray();
        var router = new Device(Header + changes[0].AddCommand + "\n" + Exclusive) { Saved = Config };
        using var client = new RouterClient(Address, router);
        using var reopened = new ApplyJournal(path);
        var preview = await reopened.InspectAsync(client, Config, default);
        Assert.Empty(router.Writes);
        Assert.Equal(new[] { changes[1].AddCommand, Save }, preview!.Resume!.Commands);
        var result = await reopened.InspectAsync(client, Config, default, preview, resume: true);
        Assert.Equal("JournalSaved", result!.Message);
        Assert.Equal(preview.Resume.Commands, router.Writes.SelectMany(batch => batch));
        Assert.Equal(3, new RouteDraft(Address, router.Saved).Report.Routes.Count(r => r.Fields.Options == "auto reject"));
    }

    [Fact]
    public async Task Interrupted_batch_restores_a_replaced_rule_and_one_missing_its_second_command()
    {
        var router = new Device(Config, interrupt: true);
        var plan = new RouteDraft(Address, Config) { BatchRoutes = true };
        Assert.Equal(2, plan.StageRouteExclusivity(plan.Report.Routes, true).Count);
        using var client = new RouterClient(Address, router);
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            ApplyJournal.ApplyAsync(Path.Combine(folder.FullName, "plan.db"), client, plan, _ => { }, default));
        Assert.Equal(RouterError.RoutesRestored, error.Kind);
        Assert.True(plan.MatchesSnapshot(router.Running));
        Assert.Equal(Config, router.Saved);
        Assert.DoesNotContain(Save, router.Writes.SelectMany(batch => batch));
        var changes = plan.Changes.ToArray();
        var partial = Config.Replace(Bare, changes[0].AddCommand).Replace(Auto, "");
        var recovery = RouterClient.PreviewInterruptedRoutes(Config, partial, RouterClient.RouteStepHashes(plan).ToArray());
        Assert.NotNull(recovery);
        Assert.Equal([Auto, changes[0].RemoveCommand!, Bare], recovery);
    }

    [AvaloniaTheory]
    [InlineData("ru", 720)]
    [InlineData("en", 1120)]
    public async Task Select_visible_previews_only_changed_rules_and_supports_bulk_cancel(string language, int width)
    {
        var path = Path.Combine(folder.FullName, "router.txt");
        File.WriteAllText(path + ".language", language);
        var router = new Device(Config);
        var window = new MainWindow(path, address => new RouterClient(address, router)) { Width = width, Height = 680 };
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        void Click(string name) => Find<Button>(name).Press();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.Show();
        try
        {
            Find<TextBox>("Address").Text = Address.ToString();
            Find<TextBox>("Password").Text = "example";
            Click("ConnectButton");
            while (!Find<Grid>("GroupView").IsEffectivelyVisible) await Task.Delay(10, timeout.Token);
            Click("ShowRouteTable");
            var edit = Find<Button>("RouteExclusivity");
            Assert.False(edit.IsVisible);
            var list = Find<ListBox>("PlanList");
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Click("ChooseRoutes");
                Assert.False(edit.IsEnabled);
                Find<TextBox>("Search").Text = attempt == 0 ? "Work" : "";
                Dispatcher.UIThread.RunJobs();
                Click("SelectVisible");
                window.UpdateLayout();
                Assert.True(edit.IsEffectivelyVisible && edit.IsEnabled);
                await DocumentationTests.CaptureAfterLayoutAsync(window, $"exclusivity-select-{language}");
                edit.Press();
                var flyout = Assert.IsType<Flyout>(FlyoutBase.GetAttachedFlyout(edit));
                var buttons = Assert.IsType<StackPanel>(flyout.Content).Children.OfType<Button>().ToArray();
                Assert.Equal(attempt == 1, buttons[1].IsEnabled);
                buttons[0].Press();
                Assert.Equal(2, list.ItemCount);
                Assert.All(list.Items.OfType<PlanRow>(), row => Assert.Contains("auto reject", row.Description));
                Assert.True(Find<CheckBox>("RouteBatch").IsChecked);
                Assert.Contains("16", Find<CheckBox>("RouteBatch").Content!.ToString());
                Assert.Empty(router.Writes);
                if (attempt == 0)
                {
                    await DocumentationTests.CaptureAfterLayoutAsync(window, $"exclusivity-plan-{language}");
                    Click("CancelExclusivity");
                    Assert.Empty(list.Items);
                }
            }
            Click("ApplyPlanButton");
            while (list.ItemCount != 0) await Task.Delay(10, timeout.Token);
            Assert.Equal(2, router.Writes.Count);
            Assert.Equal(Save, Assert.Single(router.Writes[^1]));
            Assert.Contains(Exclusive, router.Saved);
        }
        finally { window.Close(); }
    }

    private sealed class Device(string config, bool interrupt = false) : HttpMessageHandler
    {
        public string Saved { get; set; } = config;
        private readonly List<string> routes = config[Header.Length..].Split('\n').ToList();
        public string Running => Header + string.Join('\n', routes);
        public List<string[]> Writes { get; } = [];
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/auth": return new(HttpStatusCode.OK);
                case "/ci/startup-config.txt": return new(HttpStatusCode.OK) { Content = new StringContent(Saved) };
                case "/rci/show/running-config": return Json(new { message = Running.Split('\n') });
                case "/rci/":
                    using (var doc = await request.Content!.ReadFromJsonAsync<JsonDocument>(token))
                    {
                        var body = doc!.RootElement;
                        bool batch = body.ValueKind == JsonValueKind.Array;
                        var commands = (batch ? body.EnumerateArray().ToArray() : [body])
                            .Select(item => item.GetProperty("parse").GetString()!).ToArray();
                        Writes.Add(commands);
                        if (batch)
                        {
                            Assert.InRange(commands.Length, 2, 32);
                            foreach (var pair in commands.Chunk(2)) Assert.StartsWith(pair[0][3..] + " ", pair[1]);
                        }
                        for (int i = 0; i < commands.Length; i++)
                        {
                            if (interrupt && Writes.Count == 1 && i == 3) throw new HttpRequestException();
                            var command = commands[i];
                            if (command == Save) Saved = Running;
                            else if (command.StartsWith("no ip route "))
                                Assert.Equal(1, routes.RemoveAll(r => r == command[3..] || r.StartsWith(command[3..] + " ")));
                            else routes.Add(command);
                        }
                        var ok = new { parse = new { status = new[] { new { status = "message" } } } };
                        return batch ? Json(Enumerable.Repeat(ok, commands.Length)) : Json(ok);
                    }
                default: throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
        }
    }
}
