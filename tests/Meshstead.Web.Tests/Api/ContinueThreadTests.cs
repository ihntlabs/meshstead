using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Wolverine.Http;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ContinueThreadTests(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public ValueTask InitializeAsync() => new(f.ResetAsync());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task continue_thread_creates_bidirectional_link_summary_at_v0_and_zero_phantom_turns()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var sourceId = await f.StartThreadAsync(fam.Jeff, fam.G, "Release checklist");
        await f.SeedMessageAsync(sourceId, fam.Jeff, "Ancient kickoff message.");
        await f.AppendSummaryAsync(sourceId, [fam.Jeff, fam.Amanda], "Earlier rollout context.");
        await f.SeedMessageAsync(sourceId, fam.Jeff, "First milestone is green.");
        await f.SeedMessageAsync(sourceId, fam.Amanda, "Ready for the canary deploy.");

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { }).ToUrl($"/api/threads/{sourceId}/continue");
            s.StatusCodeShouldBe(201);
        });

        var created = JsonSerializer.Deserialize<ThreadContinuedResponse>(await res.ReadAsTextAsync(), Web).ShouldNotBeNull();
        created.ThreadId.ShouldNotBe(Guid.Empty);
        created.ThreadId.ShouldNotBe(sourceId);
        created.Title.ShouldBe("Release checklist (cont.)");
        created.ContinuedFromThreadId.ShouldBe(sourceId);
        created.CarriedSummary.ShouldBeTrue();
        res.Context.Response.Headers.Location.ToString().ShouldBe($"/api/threads/{created.ThreadId}");

        // GET /api/rooms/{roomId}/threads exposes bidirectional links and compaction count.
        var listRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/rooms/{fam.G}/threads");
            s.StatusCodeShouldBe(200);
        });
        var views = JsonSerializer.Deserialize<List<ThreadView>>(await listRes.ReadAsTextAsync(), Web).ShouldNotBeNull();
        var sourceView = views.Single(v => v.Id == sourceId);
        sourceView.ContinuedToThreadId.ShouldBe(created.ThreadId);
        sourceView.ContinuedToTitle.ShouldBe("Release checklist (cont.)");
        sourceView.CompactionCount.ShouldBe(1);

        var childView = views.Single(v => v.Id == created.ThreadId);
        childView.ContinuedFromThreadId.ShouldBe(sourceId);
        childView.ContinuedFromTitle.ShouldBe("Release checklist");
        childView.CompactionCount.ShouldBe(0);

        // Zero phantom TurnRecord or ProviderCallRecord rows on the new continuation stream.
        await using (var q = f.Query())
        {
            (await q.Query<TurnRecord>().Where(t => t.ThreadId == created.ThreadId).ToListAsync()).ShouldBeEmpty();
            (await q.Query<ProviderCallRecord>().Where(c => c.ThreadId == created.ThreadId).ToListAsync()).ShouldBeEmpty();
        }

        // Posting a new message into the continuation thread stays visible alongside the UpToVersion = 0 summary.
        await f.SeedMessageAsync(created.ThreadId, fam.Amanda, "Canary passed all health checks.");

        using var scope = f.Host.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<IConversationReader>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var org = await snapshots.GetAsync(new OrgId(orgId), CancellationToken.None);
        var audience = new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) };

        var ctx = await reader.ReadContextAsync(new ThreadId(created.ThreadId), audience, org, CancellationToken.None);
        ctx.Summary.ShouldNotBeNull();
        ctx.Summary.UpToVersion.ShouldBe(0);
        ctx.Summary.Text.ShouldContain("Continued from \"Release checklist\".");
        ctx.Summary.Text.ShouldContain("Earlier rollout context.");
        ctx.Summary.Text.ShouldContain("First milestone is green.");
        ctx.Summary.Text.ShouldContain("Ready for the canary deploy.");
        ctx.Messages.ShouldHaveSingleItem().Text.ShouldBe("Canary passed all health checks.");
    }

    [Fact]
    public async Task continue_thread_enforces_wall1_gates_main_thread_and_validation()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var outsider = (await f.AddPersonAsync(fam.Jeff, "Outsider")).PersonId;
        var sourceId = await f.StartThreadAsync(fam.Jeff, fam.G, "Team thread");

        // Outsider gets 404 (fixed RFC body), even with an over-long title.
        var outsiderRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(outsider);
            s.Post.Json(new { title = new string('t', 201) }).ToUrl($"/api/threads/{sourceId}/continue");
            s.StatusCodeShouldBe(404);
        });
        (await outsiderRes.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);

        // Over-long title for a member returns 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { title = new string('t', 201) }).ToUrl($"/api/threads/{sourceId}/continue");
            s.StatusCodeShouldBe(400);
        });

        // Main channel thread returns 409 Conflict.
        var mainRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/main-thread");
            s.StatusCodeShouldBe(200);
        });
        using var mainDoc = JsonDocument.Parse(await mainRes.ReadAsTextAsync());
        var mainThreadId = mainDoc.RootElement.GetProperty("threadId").GetGuid();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { }).ToUrl($"/api/threads/{mainThreadId}/continue");
            s.StatusCodeShouldBe(409);
        });

        // Archived room returns 409 for a member, still 404 for an outsider.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/archive");
            s.StatusCodeShouldBe(204);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { }).ToUrl($"/api/threads/{sourceId}/continue");
            s.StatusCodeShouldBe(409);
        });

        var archivedOutsider = await f.Host.Scenario(s =>
        {
            s.AsPerson(outsider);
            s.Post.Json(new { }).ToUrl($"/api/threads/{sourceId}/continue");
            s.StatusCodeShouldBe(404);
        });
        (await archivedOutsider.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
    }

    [Fact]
    public async Task continue_thread_excludes_personal_scoped_and_historical_off_record_messages_and_summaries()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var sourceId = await f.StartThreadAsync(fam.Jeff, fam.G, "Mixed thread");

        // Room-visible message, personal-scoped message (must not leak to room audience), and historical off-record message + compaction.
        await f.SeedMessageAsync(sourceId, fam.Jeff, "Shared room note.");
        await f.SeedMessageAsync(sourceId, fam.Jeff, "JEFF_PERSONAL_ONLY_SECRET", scope: $"person:{fam.Jeff}");

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var thread = (await session.LoadAsync<ConversationThread>(sourceId)).ShouldNotBeNull();
            var offAt = DateTimeOffset.UtcNow.AddMinutes(-10);
            session.Events.Append(sourceId, new MessagePosted(
                Guid.NewGuid(),
                sourceId,
                thread.RoomId,
                thread.OrgId,
                AuthorKind.Person,
                fam.Jeff.ToString(),
                "HISTORICAL_OFF_RECORD_SECRET",
                $"room:{thread.RoomId}",
                offAt,
                null,
                OffRecord: true));
            await session.SaveChangesAsync();

            var version = (await session.Events.FetchStreamStateAsync(sourceId)).ShouldNotBeNull().Version;
            session.Events.Append(sourceId, new ThreadCompacted(
                Guid.NewGuid(),
                sourceId,
                thread.RoomId,
                thread.OrgId,
                Guid.NewGuid(),
                "jules",
                [.. new[] { fam.Jeff, fam.Amanda }.Order()],
                version,
                "COMPACTED_OFF_RECORD_SUMMARY_LEAK",
                null,
                offAt.AddMinutes(1)));
            await session.SaveChangesAsync();
        }

        // Seed an on-record message after the compaction while thread.OffRecord is false.
        await f.SeedMessageAsync(sourceId, fam.Amanda, "Post-resume on-record follow-up.");

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { title = "Clean continuation" }).ToUrl($"/api/threads/{sourceId}/continue");
            s.StatusCodeShouldBe(201);
        });
        var created = JsonSerializer.Deserialize<ThreadContinuedResponse>(await res.ReadAsTextAsync(), Web).ShouldNotBeNull();
        created.Title.ShouldBe("Clean continuation");
        created.CarriedSummary.ShouldBeTrue();

        using var scope = f.Host.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<IConversationReader>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
        var org = await snapshots.GetAsync(new OrgId(await f.OrgOfAsync(fam.Jeff)), CancellationToken.None);
        var audience = new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) };

        var ctx = await reader.ReadContextAsync(new ThreadId(created.ThreadId), audience, org, CancellationToken.None);
        ctx.Summary.ShouldNotBeNull();
        ctx.Summary.Text.ShouldContain("Post-resume on-record follow-up.");
        ctx.Summary.Text.ShouldNotContain("JEFF_PERSONAL_ONLY_SECRET");
        ctx.Summary.Text.ShouldNotContain("HISTORICAL_OFF_RECORD_SECRET");
        ctx.Summary.Text.ShouldNotContain("COMPACTED_OFF_RECORD_SUMMARY_LEAK");
    }

    [Fact]
    public async Task continue_thread_preserves_off_record_first_at_and_survives_source_erasure()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var sourceId = await f.StartThreadAsync(fam.Jeff, fam.G, "Private brainstorm");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { offRecord = true }).ToUrl($"/api/threads/{sourceId}/record");
            s.StatusCodeShouldBe(204);
        });

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var thread = (await session.LoadAsync<ConversationThread>(sourceId)).ShouldNotBeNull();
            session.Events.Append(sourceId, new MessagePosted(
                Guid.NewGuid(),
                sourceId,
                thread.RoomId,
                thread.OrgId,
                AuthorKind.Person,
                fam.Jeff.ToString(),
                "Off-record brainstorm note.",
                $"room:{thread.RoomId}",
                DateTimeOffset.UtcNow,
                null,
                OffRecord: true));
            await session.SaveChangesAsync();
        }

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { }).ToUrl($"/api/threads/{sourceId}/continue");
            s.StatusCodeShouldBe(201);
        });
        var created = JsonSerializer.Deserialize<ThreadContinuedResponse>(await res.ReadAsTextAsync(), Web).ShouldNotBeNull();
        created.CarriedSummary.ShouldBeTrue();

        await using (var q = f.Query())
        {
            var child = (await q.LoadAsync<ConversationThread>(created.ThreadId)).ShouldNotBeNull();
            child.OffRecord.ShouldBeTrue();
            child.FirstOffRecordAt.ShouldNotBeNull();
        }

        // Erase the source thread via ThreadEraser; the continuation thread and its handoff summary stay intact and readable.
        using (var eraseScope = f.Host.Services.CreateScope())
        {
            var eraser = eraseScope.ServiceProvider.GetRequiredService<ThreadEraser>();
            await using var session = f.Host.DocumentStore().LightweightSession();
            await eraser.EraseAsync(session, sourceId, CancellationToken.None);
            await session.SaveChangesAsync();
        }

        await f.SeedMessageAsync(created.ThreadId, fam.Amanda, "Continuing after source delete.");

        using var readScope = f.Host.Services.CreateScope();
        var reader = readScope.ServiceProvider.GetRequiredService<IConversationReader>();
        var snapshots = readScope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
        var org = await snapshots.GetAsync(new OrgId(await f.OrgOfAsync(fam.Jeff)), CancellationToken.None);
        var audience = new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) };

        var ctx = await reader.ReadContextAsync(new ThreadId(created.ThreadId), audience, org, CancellationToken.None);
        ctx.Summary.ShouldNotBeNull();
        ctx.Summary.Text.ShouldContain("Off-record brainstorm note.");
        ctx.Messages.ShouldHaveSingleItem().Text.ShouldBe("Continuing after source delete.");
    }

    [Fact]
    public async Task continue_thread_carries_live_audience_eligible_checklists_and_excludes_narrower_ones()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var sourceId = await f.StartThreadAsync(fam.Jeff, fam.G, "Checklist work");
        await f.SeedMessageAsync(sourceId, fam.Jeff, "Track these steps.");

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var now = DateTimeOffset.UtcNow;
            // Eligible: covers both Jeff and Amanda.
            session.Events.Append(sourceId, new TurnChecklistUpdated(
                Guid.NewGuid(),
                "jules",
                [new ChecklistItem("1", "Verify migrations", ChecklistStatus.InProgress)],
                now,
                Audience: [fam.Jeff, fam.Amanda]));
            // Narrower audience (missing Amanda): must NOT be carried over.
            session.Events.Append(sourceId, new TurnChecklistUpdated(
                Guid.NewGuid(),
                "private-agent",
                [new ChecklistItem("2", "Jeff-only secret task", ChecklistStatus.Pending)],
                now,
                Audience: [fam.Jeff]));
            await session.SaveChangesAsync();
        }

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { }).ToUrl($"/api/threads/{sourceId}/continue");
            s.StatusCodeShouldBe(201);
        });
        var created = JsonSerializer.Deserialize<ThreadContinuedResponse>(await res.ReadAsTextAsync(), Web).ShouldNotBeNull();

        await using var q = f.Query();
        var child = (await q.LoadAsync<ConversationThread>(created.ThreadId)).ShouldNotBeNull();
        child.ActiveChecklists.ShouldContainKey("jules");
        child.ActiveChecklists["jules"].Tasks.ShouldHaveSingleItem().Title.ShouldBe("Verify migrations");
        child.ActiveChecklists["jules"].Audience.ShouldBe(new[] { fam.Jeff, fam.Amanda }.OrderBy(g => g).ToList());
        child.ActiveChecklists.ShouldNotContainKey("private-agent");
    }

    [Fact]
    public async Task continue_thread_drops_summary_when_source_message_is_deleted_or_edited_between_load_and_lock()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var sourceId = await f.StartThreadAsync(fam.Jeff, fam.G, "Race check");
        var msgId = await f.SeedMessageAsync(sourceId, fam.Jeff, "Sensitive draft text.");

        using var scope = f.Host.Services.CreateScope();
        var querySession = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var reader = scope.ServiceProvider.GetRequiredService<IConversationReader>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
        var caller = (await querySession.LoadAsync<Person>(fam.Jeff)).ShouldNotBeNull();

        var (gate, loadedCtx) = await ContinueThreadEndpoint.LoadAsync(
            sourceId, caller, querySession, reader, snapshots, CancellationToken.None);
        gate.ShouldBeSameAs(WolverineContinue.NoProblems);
        loadedCtx.ShouldNotBeNull();
        loadedCtx.HandoffText.ShouldNotBeNull().ShouldContain("Sensitive draft text.");

        // Concurrently delete the message before Post acquires the exclusive stream lock.
        await using (var deleteSession = f.Host.DocumentStore().LightweightSession())
        {
            var thread = (await deleteSession.LoadAsync<ConversationThread>(sourceId)).ShouldNotBeNull();
            deleteSession.Events.Append(sourceId, new MessageDeleted(
                msgId, sourceId, thread.RoomId, thread.OrgId, fam.Jeff, DateTimeOffset.UtcNow));
            await deleteSession.SaveChangesAsync();
        }

        await using var writeSession = f.Host.DocumentStore().LightweightSession();
        var (result, _) = await ContinueThreadEndpoint.Post(
            sourceId,
            new ContinueThreadRequest(),
            loadedCtx,
            caller,
            writeSession,
            f.Clock,
            CancellationToken.None);
        await writeSession.SaveChangesAsync();

        var createdResult = result.ShouldBeOfType<Microsoft.AspNetCore.Http.HttpResults.Created<ThreadContinuedResponse>>();
        createdResult.Value.ShouldNotBeNull().CarriedSummary.ShouldBeFalse();

        // Child stream must have no carried summary containing the deleted text.
        var org = await snapshots.GetAsync(new OrgId(await f.OrgOfAsync(fam.Jeff)), CancellationToken.None);
        var audience = new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) };
        var childCtx = await reader.ReadContextAsync(new ThreadId(createdResult.Value.ThreadId), audience, org, CancellationToken.None);
        childCtx.Summary.ShouldBeNull();
    }
}
