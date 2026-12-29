using System.Net;
using System.Net.Http.Json;
using KeeneticManager.Core.Router;
using Xunit;

namespace KeeneticManager.Tests;

public sealed class BackgroundFirmwareTests
{
    private static readonly Uri Address = new("https://router.example.test");
    private const string Config = "interface Wireguard3\n    up\nexit";

    [Fact]
    public async Task Pending_catalog_does_not_block_plan_checks_and_cancellation_invalidates_the_old_offer()
    {
        var device = new Device();
        using var client = new RouterClient(Address, device);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var old = await client.CheckFirmwareAsync(limit.Token);
        Assert.True(old.CanInstall);
        var plan = new RouteDraft(Address, Config);
        Assert.True(plan.StageAddition("203.0.113.42", "Wireguard3"));

        device.HoldCatalog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var pending = client.CheckFirmwareAsync(stop.Token, background: true);
        try
        {
            await device.HoldCatalog.Task.WaitAsync(limit.Token);
            await client.CheckPlanSnapshotAsync(plan, limit.Token);
            Assert.False(pending.IsCompleted);
        }
        finally { stop.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var rejected = await Assert.ThrowsAsync<RouterException>(() =>
            client.InstallFirmwareAsync(old, new(Address, Config), limit.Token, () => Assert.Fail()));
        Assert.Equal(RouterError.StateMismatch, rejected.Kind);
        device.HoldCatalog = null;
        Assert.True((await client.CheckFirmwareAsync(limit.Token)).CanInstall);
    }

    [Theory]
    [InlineData("/rci/show/version")]
    [InlineData("/rci/show/components/status")]
    [InlineData("/rci/components/list")]
    public async Task Background_get_401_does_not_renew_or_expire_the_session(string path)
    {
        var device = new Device { DenyGet = path };
        using var client = new RouterClient(Address, device);
        client.SessionExpired += () => Assert.Fail("Unexpected session expiry");
        await client.ReadStartupConfigurationAsync("example", "example");
        var error = await Assert.ThrowsAsync<RouterException>(() =>
            client.CheckFirmwareAsync(default, background: true));
        Assert.Equal(RouterError.AuthenticationFailed, error.Kind);
        Assert.Equal(401, error.HttpStatus);
        Assert.Equal(1, device.Logins);
        Assert.Equal(Config, await client.RefreshStartupConfigurationAsync());
    }

    private sealed class Device : HttpMessageHandler
    {
        internal TaskCompletionSource? HoldCatalog;
        internal string? DenyGet;
        internal int Logins;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == DenyGet) return new(HttpStatusCode.Unauthorized);
            switch (request.Method + " " + path)
            {
                case "GET /auth":
                    Logins++;
                    var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    challenge.Headers.Add("X-NDM-Realm", "Keenetic");
                    challenge.Headers.Add("X-NDM-Challenge", "xyz");
                    return challenge;
                case "POST /auth": return new(HttpStatusCode.OK);
                case "GET /ci/startup-config.txt": return new(HttpStatusCode.OK) { Content = new StringContent(Config) };
                case "GET /rci/show/running-config": return Reply(new { message = Config.Split('\n') });
                case "GET /rci/show/version": return Reply(new { release = "5.02.B.4.0-0", sandbox = "preview" });
                case "GET /rci/show/components/status": return Reply(new { update = new { state = "idle" } });
                case "POST /rci/components/list":
                    if (DenyGet == path) return Reply(new { continued = true });
                    if (HoldCatalog is { } gate)
                    {
                        gate.SetResult();
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    return Reply(new { firmware = new { version = "5.02.C.3.0-0" }, sandbox = "preview",
                        component = new { @base = new { installed = "1", queued = true } } });
                default: throw new InvalidOperationException("Unexpected request");
            }
        }
    }
}
