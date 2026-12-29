using System.Net;
using System.Net.Http.Json;
using KeeneticManager.Core.Router;
using KeeneticManager.Desktop;
using Xunit;

namespace KeeneticManager.Tests;

public partial class RouteApplyTests
{
    [Theory]
    [InlineData("applied", "JournalSaved", false)]
    [InlineData("original", "JournalOriginal", false)]
    [InlineData("unchanged", null, false)]
    [InlineData("different", "JournalSaveUnconfirmed", true)]
    [InlineData("external", "JournalExternal", true)]
    [InlineData("enabled", "JournalReadFailed", true)]
    [InlineData("countdown", "FailSafePending", true)]
    public async Task Reconnecting_after_client_save_only_reads_and_preserves_unresolved_differences(
        string mode, string? message, bool blocked)
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = ApplyJournal.FileFor(Path.Combine(folder.FullName, "address.txt"), RegistrationOrigin);
        try
        {
            using (var pending = new ApplyJournal(path))
                pending.BeginClientSave(RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients));
            Assert.True(ApplyJournal.HasPending(path));
            var saved = mode switch
            {
                "original" or "unchanged" or "different" => SavedClients,
                "external" => LiveClients + "\nhostname changed",
                _ => LiveClients
            };
            var running = mode switch
            {
                "original" or "external" => saved,
                "different" => LiveClients + "\nhostname changed",
                _ => LiveClients
            };
            using var client = new RouterClient(RegistrationOrigin, new ClientRecoveryDevice(saved, running, mode));
            RouteDraft? snapshot = null;
            using (var journal = new ApplyJournal(path))
            {
                var review = await journal.InspectAsync(client, saved, default, readback: result => snapshot = result);
                Assert.Equal(message, review?.Message);
                Assert.Equal(blocked, review?.Blocks == true);
                Assert.Null(review?.Commands);
                Assert.Null(review?.Resume);
                Assert.Null(review?.Confirmation);
            }
            Assert.Equal(blocked, ApplyJournal.HasPending(path));
            if (blocked) Assert.Null(snapshot);
            else
            {
                Assert.NotNull(snapshot);
                Assert.Equal(saved, snapshot.SavedBaseline);
                Assert.Equal(running, snapshot.Baseline);
                Assert.Equal(mode == "unchanged", snapshot.InitialDifference != null);
            }
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Client_save_journal_rejects_mixed_changes_and_cannot_close_a_different_operation()
    {
        var folder = Directory.CreateTempSubdirectory();
        var path = ApplyJournal.FileFor(Path.Combine(folder.FullName, "address.txt"), RegistrationOrigin);
        try
        {
            using var journal = new ApplyJournal(path);
            var mixed = RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients + "\nhostname other");
            Assert.Throws<RouterException>(() => journal.BeginClientSave(mixed));
            journal.EnsureNoPending();
            journal.BeginClientSave(RouteDraft.FromRouter(RegistrationOrigin, SavedClients, LiveClients));
            journal.FinishClientSave();
            journal.EnsureNoPending();
            journal.BeginMaintenance(SavedClients, LiveClients, null);
            Assert.Throws<InvalidDataException>(() => journal.FinishClientSave());
            Assert.Throws<RouterException>(() => journal.EnsureNoPending());
        }
        finally { folder.Delete(true); }
    }

    private sealed class ClientRecoveryDevice(string saved, string running, string mode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath switch
                {
                    "/ci/startup-config.txt" => new StringContent(saved),
                    "/rci/show/running-config" => JsonContent.Create(new { message = running.Split('\n') }),
                    "/rci/show/last-change" => JsonContent.Create(new Dictionary<string, object>
                    {
                        ["fail-safe"] = new Dictionary<string, object>
                        {
                            ["action"] = mode is "enabled" or "countdown" ? "reboot" : "",
                            ["time-left"] = mode == "countdown" ? 120 : 0,
                            ["unsaved"] = mode == "countdown", ["rollback"] = false, ["blocked"] = false
                        }
                    }),
                    _ => throw new InvalidOperationException()
                }
            };
            return Task.FromResult(response);
        }
    }
}
