using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class RetryTurnAndAttachmentSweepTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<(int Status, JsonDocument? Body)> RetryAsync(Guid person, Guid threadId, Guid turnId)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Post.Url($"/api/threads/{threadId}/turns/{turnId}/retry");
            s.IgnoreStatusCode();
        });
        var text = await r.ReadAsTextAsync();
        return (r.Status(), string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text));
    }

    private async Task<string> UploadAsync(Guid person, Guid threadId, byte[] bytes, string fileName)
    {
        using var client = f.Host.Server.CreateClient();
        using var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain");
        form.Add(content, "file", fileName);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/threads/{threadId}/attachments") { Content = form };
        req.Headers.Add(TestAuthHandler.HeaderName, person.ToString());
        var resp = await client.SendAsync(req);
        resp.StatusCode.ShouldBe(HttpStatusCode.Created);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.GetProperty("attachmentId").GetString()!;
    }

    [Fact]
    public async Task retry_failed_turn_completes_with_new_turn_id_and_preserves_original_failed_record()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(
            new FakeStep(Throw: new ProviderException("HTTP 400: bad", ErrorDecision.Fail, 400)),
            new FakeStep("Recovered reply"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules please answer");

        var events = await f.ThreadEventsAsync(fam.GThread);
        var failed = events.OfType<TurnFailed>().ShouldHaveSingleItem();
        var originalTurnId = failed.TurnId;
        var expectedRetryTurnId = TurnIds.ForRetry(originalTurnId).Value;

        Guid? returnedTurnId = null;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var (status, body) = await RetryAsync(fam.Jeff, fam.GThread, originalTurnId);
            status.ShouldBe(202);
            returnedTurnId = body!.RootElement.GetProperty("turnId").GetGuid();
        }));

        returnedTurnId.ShouldBe(expectedRetryTurnId);

        await using var q = f.Query();
        var originalRecord = (await q.LoadAsync<TurnRecord>(originalTurnId)).ShouldNotBeNull();
        originalRecord.Status.ShouldBe(TurnStatus.Failed);

        var retryRecord = (await q.LoadAsync<TurnRecord>(expectedRetryTurnId)).ShouldNotBeNull();
        retryRecord.Status.ShouldBe(TurnStatus.Completed);

        var agentMsgs = await f.AgentMessagesAsync(fam.GThread);
        agentMsgs.ShouldHaveSingleItem().TurnId.ShouldBe(expectedRetryTurnId);
    }

    [Fact]
    public async Task double_retry_is_idempotent_and_retrying_a_second_failure_creates_distinct_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(
            new FakeStep(Throw: new ProviderException("HTTP 400: first fail", ErrorDecision.Fail, 400)),
            new FakeStep(Throw: new ProviderException("HTTP 400: second fail", ErrorDecision.Fail, 400)),
            new FakeStep("Third time works"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules try again");
        var firstTurnId = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldHaveSingleItem().TurnId;
        var retry1TurnId = TurnIds.ForRetry(firstTurnId).Value;

        // First retry (also fails)
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var (status, body) = await RetryAsync(fam.Jeff, fam.GThread, firstTurnId);
            status.ShouldBe(202);
            body!.RootElement.GetProperty("turnId").GetGuid().ShouldBe(retry1TurnId);
        }));

        // Duplicate retry of the first failed turn -> idempotent 202 with same retry1TurnId
        var (dupStatus, dupBody) = await RetryAsync(fam.Jeff, fam.GThread, firstTurnId);
        dupStatus.ShouldBe(202);
        dupBody!.RootElement.GetProperty("turnId").GetGuid().ShouldBe(retry1TurnId);

        // Retry the second failed turn -> distinct retry2TurnId that succeeds
        var retry2TurnId = TurnIds.ForRetry(retry1TurnId).Value;
        retry2TurnId.ShouldNotBe(retry1TurnId);

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var (status, body) = await RetryAsync(fam.Jeff, fam.GThread, retry1TurnId);
            status.ShouldBe(202);
            body!.RootElement.GetProperty("turnId").GetGuid().ShouldBe(retry2TurnId);
        }));

        (await f.AgentMessagesAsync(fam.GThread)).ShouldHaveSingleItem().TurnId.ShouldBe(retry2TurnId);
    }

    [Fact]
    public async Task retry_turn_authorization_and_state_guards()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var outsider = (await f.AddPersonAsync(fam.Jeff, "Outsider")).PersonId;

        f.Model.Script(
            new FakeStep(Throw: new ProviderException("HTTP 400: bad", ErrorDecision.Fail, 400)),
            new FakeStep("Completed ok"));

        // 1. Failed turn by Jeff in GThread (shared room with Jeff and Amanda)
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules fail once");
        var failedTurnId = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldHaveSingleItem().TurnId;

        // Outsider -> 404
        (await RetryAsync(outsider, fam.GThread, failedTurnId)).Status.ShouldBe(404);
        // Non-speaker member (Amanda) -> 404
        (await RetryAsync(fam.Amanda, fam.GThread, failedTurnId)).Status.ShouldBe(404);

        // 2. Non-failed (Completed) turn by Jeff -> 409
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules succeed");
        var completedTurnId = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnCompleted>().ShouldHaveSingleItem().TurnId;
        (await RetryAsync(fam.Jeff, fam.GThread, completedTurnId)).Status.ShouldBe(409);

        // 3. Removed agent -> 409
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Delete<Meshstead.Agents.AgentDefinition>("jules");
            await session.SaveChangesAsync();
        }
        (await RetryAsync(fam.Jeff, fam.GThread, failedTurnId)).Status.ShouldBe(409);

        // 4. Archived room -> 409
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Url($"/api/rooms/{fam.G}/archive"); s.StatusCodeShouldBe(204); });
        (await RetryAsync(fam.Jeff, fam.GThread, failedTurnId)).Status.ShouldBe(409);
    }

    [Fact]
    public async Task sweep_orphaned_draft_attachments_deletes_expired_drafts_and_preserves_recent_claimed_and_closed()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var files = f.Host.Services.GetRequiredService<IArtifactFileStore>();

        var expiredId = await UploadAsync(fam.Jeff, fam.GThread, "old-draft"u8.ToArray(), "old.txt");
        var recentId = await UploadAsync(fam.Jeff, fam.GThread, "new-draft"u8.ToArray(), "new.txt");
        var claimedId = await UploadAsync(fam.Jeff, fam.GThread, "claimed"u8.ToArray(), "claimed.txt");

        // Claim claimedId on a message
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "with attachment", attachmentIds = new[] { claimedId } }).ToUrl($"/api/threads/{fam.GThread}/messages");
            s.StatusCodeShouldBe(202);
        });

        // Closed thread with an expired draft -> safe no-op
        var closedThread = await f.StartThreadAsync(fam.Jeff, fam.G, "To close");
        var closedDraftId = await UploadAsync(fam.Jeff, closedThread, "closed-draft"u8.ToArray(), "closed.txt");

        var now = DateTimeOffset.UtcNow;
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var expired = (await session.LoadAsync<ChatAttachment>(expiredId)).ShouldNotBeNull();
            expired.CreatedAt = now - TimeSpan.FromHours(25);
            session.Store(expired);

            var claimed = (await session.LoadAsync<ChatAttachment>(claimedId)).ShouldNotBeNull();
            claimed.CreatedAt = now - TimeSpan.FromHours(25);
            session.Store(claimed);

            var recent = (await session.LoadAsync<ChatAttachment>(recentId)).ShouldNotBeNull();
            recent.CreatedAt = now - TimeSpan.FromHours(1);
            session.Store(recent);

            var closedAtt = (await session.LoadAsync<ChatAttachment>(closedDraftId)).ShouldNotBeNull();
            closedAtt.CreatedAt = now - TimeSpan.FromHours(25);
            session.Store(closedAtt);

            session.Events.Append(closedThread, new ThreadClosed(fam.Jeff, now));
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            await bus.InvokeAsync(new SweepOrphanedDraftAttachments(now));
        }));

        await using (var q = f.Query())
        {
            (await q.LoadAsync<ChatAttachment>(expiredId)).ShouldBeNull();
            (await q.LoadAsync<ChatAttachment>(recentId)).ShouldNotBeNull();
            (await q.LoadAsync<ChatAttachment>(claimedId)).ShouldNotBeNull();
            (await q.LoadAsync<ChatAttachment>(closedDraftId)).ShouldNotBeNull();
        }

        (await files.OpenReadAsync(fam.GThread, expiredId, CancellationToken.None)).ShouldBeNull();
        await using (var s1 = await files.OpenReadAsync(fam.GThread, recentId, CancellationToken.None))
            s1.ShouldNotBeNull();
        await using (var s2 = await files.OpenReadAsync(fam.GThread, claimedId, CancellationToken.None))
            s2.ShouldNotBeNull();
    }
}
