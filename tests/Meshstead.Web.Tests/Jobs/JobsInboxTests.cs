using System.Text.Json;
using Marten;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Jobs;

[Collection("meshstead")]
public class JobsInboxTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task inbox_lists_actionable_runs_with_excerpts_marks_read_and_continues_in_chat()
    {
        var fam = await f.FamilyAsync();
        var now = f.Clock.GetUtcNow();

        // Create a job owned by Jeff.
        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                name = "Morning Brief",
                agent = "jules",
                cron = "0 8 * * *",
                instruction = "Summarize overnight updates",
            }).ToUrl("/api/jobs");
            s.StatusCodeShouldBe(200);
        });
        var jobId = JsonDocument.Parse(createRes.ReadAsText()).RootElement.GetProperty("id").GetGuid();

        // Seed a posted message in Jeff's private thread and populate RecentRuns with posted, failed, and nothing-new runs.
        var postedMsgId = Guid.NewGuid();
        var postedRunId = Guid.NewGuid();
        var failedRunId = Guid.NewGuid();
        var nothingNewRunId = Guid.NewGuid();

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var thread = await session.LoadAsync<ConversationThread>(fam.PJThread);
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(fam.PJThread);
            stream.AppendOne(new MessagePosted(
                postedMsgId,
                fam.PJThread,
                fam.PJ,
                thread!.OrgId,
                AuthorKind.Agent,
                "jules",
                "All 3 overnight builds succeeded cleanly.",
                Scope.Room(new RoomId(fam.PJ)).ToString(),
                now.AddMinutes(-10),
                null));

            var job = await session.LoadAsync<Job>(jobId);
            job!.RecentRuns =
            [
                new JobRunRecord(failedRunId, now.AddMinutes(-2), now.AddMinutes(-2), now.AddMinutes(-1),
                    JobOutcomes.Failed, fam.PJ, fam.PJThread, null, null, 120, "Provider timed out."),
                new JobRunRecord(nothingNewRunId, now.AddMinutes(-6), now.AddMinutes(-6), now.AddMinutes(-5),
                    JobOutcomes.NothingNew, fam.PJ, fam.PJThread, null, null, 0, null),
                new JobRunRecord(postedRunId, now.AddMinutes(-11), now.AddMinutes(-11), now.AddMinutes(-10),
                    JobOutcomes.Posted, fam.PJ, fam.PJThread, null, postedMsgId, 450, null),
            ];
            session.Store(job);
            await session.SaveChangesAsync();
        }

        // Unread count should be 2 (posted + failed; nothing-new excluded).
        var unreadRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/jobs/inbox/unread");
            s.StatusCodeShouldBe(200);
        });
        (await unreadRes.ReadAsJsonAsync<JobsInboxUnreadView>())!.Count.ShouldBe(2);

        // Amanda must not see Jeff's job runs.
        var amandaUnread = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url("/api/jobs/inbox/unread");
            s.StatusCodeShouldBe(200);
        });
        (await amandaUnread.ReadAsJsonAsync<JobsInboxUnreadView>())!.Count.ShouldBe(0);

        // Inbox returns both actionable runs newest-first with visible message excerpt.
        var inboxRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/jobs/inbox");
            s.StatusCodeShouldBe(200);
        });
        var inbox = (await inboxRes.ReadAsJsonAsync<JobsInboxView>())!;
        inbox.UnreadCount.ShouldBe(2);
        inbox.Items.Count.ShouldBe(2);
        inbox.Items[0].RunId.ShouldBe(failedRunId);
        inbox.Items[0].Error.ShouldBe("Provider timed out.");
        inbox.Items[0].Unread.ShouldBeTrue();
        inbox.Items[1].RunId.ShouldBe(postedRunId);
        inbox.Items[1].Excerpt.ShouldBe("All 3 overnight builds succeeded cleanly.");
        inbox.Items[1].Unread.ShouldBeTrue();

        // Amanda cannot continue Jeff's job run (404).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new { replyText = "hi" }).ToUrl($"/api/jobs/{jobId}/runs/{postedRunId}/continue");
            s.StatusCodeShouldBe(404);
        });

        // Jeff clicks reply-to-continue -> creates a fresh interactive thread with quoted context and marks run read.
        var continueRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { replyText = (string?)null }).ToUrl($"/api/jobs/{jobId}/runs/{postedRunId}/continue");
            s.StatusCodeShouldBe(200);
        });
        var continued = (await continueRes.ReadAsJsonAsync<ContinueJobRunResponse>())!;
        continued.RoomId.ShouldBe(fam.PJ);
        continued.ThreadId.ShouldNotBe(fam.PJThread);

        await using (var q = f.Query())
        {
            var newThread = await q.LoadAsync<ConversationThread>(continued.ThreadId);
            newThread.ShouldNotBeNull();
            newThread!.Title.ShouldBe("Morning Brief — follow-up");
            var msgs = await q.Query<MessageRecord>().Where(m => m.ThreadId == continued.ThreadId).OrderBy(m => m.Version).ToListAsync();
            msgs.Count.ShouldBe(1);
            msgs[0].AuthorKind.ShouldBe(AuthorKind.Job);
            msgs[0].Text.ShouldContain("All 3 overnight builds succeeded cleanly.");
        }

        // Unread count dropped to 1 (failedRunId still unread).
        var afterContinueUnread = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/jobs/inbox/unread");
            s.StatusCodeShouldBe(200);
        });
        (await afterContinueUnread.ReadAsJsonAsync<JobsInboxUnreadView>())!.Count.ShouldBe(1);

        // Mark all read clears remaining unread runs.
        var markAllRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { all = true }).ToUrl("/api/jobs/inbox/read");
            s.StatusCodeShouldBe(200);
        });
        (await markAllRes.ReadAsJsonAsync<JobsInboxUnreadView>())!.Count.ShouldBe(0);
    }

    [Fact]
    public async Task continue_returns_conflict_when_target_room_is_archived()
    {
        var fam = await f.FamilyAsync();
        var now = f.Clock.GetUtcNow();

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new
            {
                name = "Shared Digest",
                agent = "jules",
                cron = "0 9 * * *",
                instruction = "Summarize room activity",
                targetRoomId = fam.G,
            }).ToUrl("/api/jobs");
            s.StatusCodeShouldBe(200);
        });
        var jobId = JsonDocument.Parse(createRes.ReadAsText()).RootElement.GetProperty("id").GetGuid();
        var runId = Guid.NewGuid();

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var job = await session.LoadAsync<Job>(jobId);
            job!.RecentRuns =
            [
                new JobRunRecord(runId, now.AddMinutes(-5), now.AddMinutes(-5), now.AddMinutes(-4),
                    JobOutcomes.Posted, fam.G, fam.GThread, null, null, 100, null),
            ];
            session.Store(job);
            await session.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/archive");
            s.StatusCodeShouldBe(204);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { replyText = (string?)null }).ToUrl($"/api/jobs/{jobId}/runs/{runId}/continue");
            s.StatusCodeShouldBe(409);
        });
    }
}
