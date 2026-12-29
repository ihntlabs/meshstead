using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class TurnLeaseHeartbeatTests(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private TurnSettings Settings => f.Host.Services.GetRequiredService<TurnSettings>();
    private TimeSpan Lease => TurnSettings.Lease(Settings.Timeout);

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    private async Task<RunningTurnView[]> RunningAsync(Guid person, Guid thread)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url($"/api/threads/{thread}/turns/running");
            s.StatusCodeShouldBe(200);
        });
        return JsonSerializer.Deserialize<RunningTurnView[]>(await result.ReadAsTextAsync(), JsonSerializerOptions.Web)!;
    }

    [Fact]
    public async Task heartbeat_keeps_running_turns_watchdog_and_thread_claim_alive_with_zero_stream_events_and_cleans_up_on_settle()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var store = f.Host.DocumentStore();
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();
        var now = f.Clock.GetUtcNow();
        var staleStart = now - Lease - TimeSpan.FromSeconds(30);

        var trigger1 = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "long external turn");
        var turn1 = TurnIds.ForTrigger(trigger1, "jules").Value;
        await AppendAsync(
            fam.GThread,
            new TurnStarted(turn1, fam.Jeff, "jules", trigger1, Audience: [fam.Jeff, fam.Amanda], At: staleStart));

        // Without a heartbeat, the stale turn is past its lease and omitted from ListRunningTurns.
        (await RunningAsync(fam.Amanda, fam.GThread)).ShouldBeEmpty();

        // Wrong threadId refuses to write an orphaned TurnLeaseRecord.
        (await TurnLease.HeartbeatAsync(store, Guid.NewGuid(), turn1, now, CancellationToken.None)).ShouldBeFalse();

        // Heartbeat inserts and updates TurnLeaseRecord in place with zero TurnLeaseExtended events in mt_events.
        (await TurnLease.HeartbeatAsync(store, fam.GThread, turn1, now - TimeSpan.FromSeconds(5), CancellationToken.None)).ShouldBeTrue();
        (await TurnLease.HeartbeatAsync(store, fam.GThread, turn1, now, CancellationToken.None)).ShouldBeTrue();

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnLeaseExtended>().ShouldBeEmpty();

        await using (var q = f.Query())
        {
            var leaseDoc = await q.LoadAsync<TurnLeaseRecord>(turn1);
            leaseDoc.ShouldNotBeNull();
            leaseDoc.ThreadId.ShouldBe(fam.GThread);
            leaseDoc.LastActivityAt.ShouldBe(now);
            leaseDoc.UpdatedAt.ShouldBe(now);
        }

        // 1. ListRunningTurnsEndpoint sees the fresh TurnLeaseRecord and lists the turn as running.
        var running = (await RunningAsync(fam.Amanda, fam.GThread)).ShouldHaveSingleItem();
        running.TurnId.ShouldBe(turn1);

        // 2. CheckTurnHandler reschedules CheckTurn instead of interrupting the turn.
        var checkTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .InvokeMessageAndWaitAsync(new CheckTurn(fam.GThread, turn1));
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldBeEmpty();
        var rescheduled = checkTracked.Scheduled.Envelopes().Where(e => e.Message is CheckTurn).ShouldHaveSingleItem();
        rescheduled.ScheduledTime.ShouldNotBeNull().ShouldBeGreaterThan(now + Lease - TimeSpan.FromSeconds(5));

        // 3a. ThreadClaim on a redelivered RunTurn for the same turn returns RetryAfter instead of marking interrupted.
        var selfClaim = await ThreadClaim.TakeAsync(
            writer,
            fam.GThread,
            turn1,
            ClaimKind.Start,
            new RunTurn(fam.GThread, trigger1, "jules"),
            _ => throw new InvalidOperationException("Should not re-start an active turn"),
            Settings,
            f.Clock,
            NullLogger.Instance,
            CancellationToken.None);
        selfClaim.Outcome.ShouldBe(ClaimOutcome.RetryAfter);
        selfClaim.Interrupted.ShouldBeEmpty();

        // 3b. ThreadClaim for a second arriving message queues TurnWaiting instead of interrupting the active turn.
        var trigger2 = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "second message while ACP runs");
        var turn2 = TurnIds.ForTrigger(trigger2, "jules").Value;
        var otherClaim = await ThreadClaim.TakeAsync(
            writer,
            fam.GThread,
            turn2,
            ClaimKind.Start,
            new RunTurn(fam.GThread, trigger2, "jules"),
            _ => throw new InvalidOperationException("Should wait behind active turn"),
            Settings,
            f.Clock,
            NullLogger.Instance,
            CancellationToken.None);
        otherClaim.Outcome.ShouldBe(ClaimOutcome.RetryAfter);
        otherClaim.Interrupted.ShouldBeEmpty();
        var eventsAfterQueue = await f.ThreadEventsAsync(fam.GThread);
        eventsAfterQueue.OfType<TurnFailed>().ShouldBeEmpty();
        eventsAfterQueue.OfType<TurnWaiting>().ShouldHaveSingleItem().TurnId.ShouldBe(turn2);

        // 4. Settling turn1 via TurnWriter atomically deletes TurnLeaseRecord (and late heartbeats return false without writing).
        f.Model.Reply = _ => "Answered second turn";
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var settled = await writer.WriteAsync(
                fam.GThread,
                turn1,
                r => r?.Status == TurnStatus.Started,
                w =>
                {
                    w.Stream.AppendOne(new TurnCompleted(turn1));
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None);
            settled.ShouldBeTrue();
        }));

        await using (var q = f.Query())
            (await q.LoadAsync<TurnLeaseRecord>(turn1)).ShouldBeNull();

        (await TurnLease.HeartbeatAsync(store, fam.GThread, turn1, f.Clock.GetUtcNow(), CancellationToken.None)).ShouldBeFalse();
        await using (var q = f.Query())
            (await q.LoadAsync<TurnLeaseRecord>(turn1)).ShouldBeNull();
    }

    [Fact]
    public async Task expired_lease_record_stops_listing_and_watchdog_marks_interrupted_and_deletes_lease_record()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var store = f.Host.DocumentStore();
        var now = f.Clock.GetUtcNow();
        var expiredAt = now - Lease - TimeSpan.FromSeconds(10);

        var trigger = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "stalled external turn");
        var turn = TurnIds.ForTrigger(trigger, "jules").Value;
        await AppendAsync(
            fam.PJThread,
            new TurnStarted(turn, fam.Jeff, "jules", trigger, Audience: [fam.Jeff], At: expiredAt - TimeSpan.FromMinutes(5)));

        (await TurnLease.HeartbeatAsync(store, fam.PJThread, turn, expiredAt, CancellationToken.None)).ShouldBeTrue();

        // Once TurnLeaseRecord.LastActivityAt is also past the lease, ListRunningTurns stops listing it.
        (await RunningAsync(fam.Jeff, fam.PJThread)).ShouldBeEmpty();

        // CheckTurn marks the turn interrupted and TurnWriter deletes the stale TurnLeaseRecord in the same commit.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .InvokeMessageAndWaitAsync(new CheckTurn(fam.PJThread, turn));

        var failed = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldHaveSingleItem();
        failed.TurnId.ShouldBe(turn);
        failed.Reason.ShouldBe("interrupted");

        await using var q = f.Query();
        (await q.LoadAsync<TurnLeaseRecord>(turn)).ShouldBeNull();
    }

    [Fact]
    public async Task delete_thread_and_sweep_deleted_thread_erase_turn_lease_records()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var store = f.Host.DocumentStore();
        var now = f.Clock.GetUtcNow();

        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "active before delete");
        var turn = TurnIds.ForTrigger(trigger, "jules").Value;
        await AppendAsync(fam.GThread, new TurnStarted(turn, fam.Jeff, "jules", trigger, Audience: [fam.Jeff, fam.Amanda], At: now));
        (await TurnLease.HeartbeatAsync(store, fam.GThread, turn, now, CancellationToken.None)).ShouldBeTrue();

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url($"/api/threads/{fam.GThread}");
                s.StatusCodeShouldBe(202);
            });
        }));

        await using (var q = f.Query())
            (await q.LoadAsync<TurnLeaseRecord>(turn)).ShouldBeNull();

        // Seed a late orphaned TurnLeaseRecord for the deleted thread and verify SweepDeletedThread cleans it up.
        var lateTurnId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            session.Store(new TurnLeaseRecord
            {
                Id = lateTurnId,
                ThreadId = fam.GThread,
                LastActivityAt = now,
                UpdatedAt = now,
            });
            await session.SaveChangesAsync();
        }

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .InvokeMessageAndWaitAsync(new SweepDeletedThread(fam.GThread, [turn, lateTurnId]));

        await using (var q = f.Query())
            (await q.LoadAsync<TurnLeaseRecord>(lateTurnId)).ShouldBeNull();
    }

    [Fact]
    public async Task deleted_draft_attachment_is_not_resurrected_and_memory_save_enforces_live_membership_and_secret_scrubbing()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var store = f.Host.DocumentStore();

        // 1. Upload draft attachment, delete it before PostMessage, and verify PostMessage returns 400 without resurrecting ChatAttachment.
        using var client = f.Host.Server.CreateClient();
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(PngBytes);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("image/png");
        form.Add(fileContent, "file", "draft.png");
        using var uploadReq = new HttpRequestMessage(HttpMethod.Post, $"/api/threads/{fam.GThread}/attachments") { Content = form };
        uploadReq.Headers.Add(TestAuthHandler.HeaderName, fam.Jeff.ToString());
        using var uploadResp = await client.SendAsync(uploadReq);
        uploadResp.StatusCode.ShouldBe(HttpStatusCode.Created);
        var uploaded = JsonSerializer.Deserialize<UploadedAttachmentView>(await uploadResp.Content.ReadAsStringAsync(), WebJson)!;

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url($"/api/threads/{fam.GThread}/attachments/{uploaded.AttachmentId}");
                s.StatusCodeShouldBe(204);
            });
        }));

        var postDeletedDraft = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "attaching deleted draft", attachmentIds = new[] { uploaded.AttachmentId } })
                .ToUrl($"/api/threads/{fam.GThread}/messages");
            s.IgnoreStatusCode();
        });
        postDeletedDraft.Status().ShouldBe(400);

        await using (var q = f.Query())
            (await q.LoadAsync<ChatAttachment>(uploaded.AttachmentId)).ShouldBeNull();

        // 2. Configure external memory provider (whose API key is registered in IKnownSecrets) to verify secret scrubbing on MemorySaveTool.
        const string HeldSecret = "ext-mem-known-secret-4242";
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = "https://hindsight.example.com",
                bankPrefix = "mesh",
                apiKey = HeldSecret,
                mode = "Augment",
                timeoutSeconds = 3,
            }).ToUrl("/api/admin/memory-provider");
            s.StatusCodeShouldBe(204);
        });

        var orgId = await f.OrgOfAsync(fam.Jeff);
        var trigger = await f.SeedMessageAsync(fam.GThread, fam.Amanda, "remember team note");
        var turn = TurnIds.ForTrigger(trigger, "jules").Value;
        await AppendAsync(fam.GThread, new TurnStarted(turn, fam.Amanda, "jules", trigger, Audience: [fam.Jeff, fam.Amanda], At: f.Clock.GetUtcNow()));

        var sharedCtx = new TurnContext(
            new OrgId(orgId),
            new RoomId(fam.G),
            new ThreadId(fam.GThread),
            new PersonId(fam.Amanda),
            new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) },
            new AgentId("jules"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(fam.Amanda))],
            new TurnId(turn));

        // 2a. Saved text containing a known secret saves locally in Marten but NEVER dispatches SyncExternalMemory.
        var saveTool = new MemorySaveTool(f.Clock);
        var secretSaveTracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                await using var scope = f.Host.Services.CreateAsyncScope();
                var res = await saveTool.InvokeAsync(
                    new ToolCall("m-secret", MemoryTools.Save, $$"""{"text":"Token is {{HeldSecret}}"}"""),
                    sharedCtx,
                    scope.ServiceProvider,
                    CancellationToken.None);
                res.Outcome.ShouldBe(ToolOutcome.Succeeded);
                res.Content.ShouldBe("Remembered.");
            }));
        secretSaveTracked.Sent.MessagesOf<SyncExternalMemory>().ShouldBeEmpty();
        await using (var q = f.Query())
            (await q.Query<Memory>().CountAsync(m => m.ThreadId == fam.GThread)).ShouldBe(1);

        // 2b. Removing Amanda from the room causes MemorySaveTool to fail closed (NotHere) without saving or dispatching SyncExternalMemory.
        await f.SetRoomPeopleAsync(fam.Jeff, fam.G, fam.Jeff);
        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var res = await saveTool.InvokeAsync(
                new ToolCall("m-left", MemoryTools.Save, """{"text":"After speaker left room"}"""),
                sharedCtx,
                scope.ServiceProvider,
                CancellationToken.None);
            res.Outcome.ShouldBe(ToolOutcome.Failed);
            res.Content.ShouldContain("can't be remembered here any more");
        }

        await using (var q = f.Query())
            (await q.Query<Memory>().CountAsync(m => m.ThreadId == fam.GThread)).ShouldBe(1);
    }
}
