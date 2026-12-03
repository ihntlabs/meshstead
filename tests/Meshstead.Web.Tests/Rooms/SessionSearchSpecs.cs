using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Rooms;

[Collection("meshstead")]
public class SessionSearchSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> OrgAsync(Guid threadId)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(threadId))!.OrgId;
    }

    private async Task SeedPostAsync(
        Guid threadId,
        AuthorKind authorKind,
        string authorId,
        string text,
        DateTimeOffset? at = null,
        string? scope = null,
        bool offRecord = false)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var thread = (await session.LoadAsync<ConversationThread>(threadId))!;
        session.Events.Append(threadId, new MessagePosted(
            Guid.NewGuid(),
            threadId,
            thread.RoomId,
            thread.OrgId,
            authorKind,
            authorId,
            text,
            scope ?? $"room:{thread.RoomId}",
            at ?? DateTimeOffset.UtcNow,
            TurnId: null,
            OffRecord: offRecord));
        await session.SaveChangesAsync();
    }

    private async Task<ToolExecuted> SearchAsync(Guid threadId, Guid speaker, Guid[] audience, object args)
    {
        var orgId = await OrgAsync(threadId);
        await using var q = f.Query();
        var roomId = (await q.LoadAsync<ConversationThread>(threadId))!.RoomId;
        var turnId = Guid.NewGuid();
        var cmd = new ExecuteTool(
            threadId,
            turnId,
            1,
            new ToolCall("c1", SessionSearchTool.Name, JsonSerializer.Serialize(args)),
            new TurnContextWire(orgId, roomId, threadId, speaker, [.. audience], "jules", turnId),
            DateTimeOffset.UtcNow.AddMinutes(1),
            BudgetSeconds: 60);
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task private_chat_searches_across_own_and_shared_rooms_with_context_and_excludes_current_by_default()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [SessionSearchTool.Name]);
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        // Another private thread for Jeff with context neighbors.
        var otherPrivate = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Backup notes");
        await SeedPostAsync(otherPrivate, AuthorKind.Person, fam.Jeff.ToString(), "before neighbor message", t0);
        await SeedPostAsync(otherPrivate, AuthorKind.Agent, "jules", "We shipped deploy 48 yesterday cleanly.", t0.AddMinutes(1));
        await SeedPostAsync(otherPrivate, AuthorKind.Person, fam.Jeff.ToString(), "after neighbor message", t0.AddMinutes(2));

        // Shared room thread where Amanda mentions the same topic.
        await SeedPostAsync(fam.GThread, AuthorKind.Person, fam.Amanda.ToString(), "Amanda confirms deploy 48 status", t0.AddMinutes(5));

        // Current private thread also mentions it, excluded unless include_current is true.
        await SeedPostAsync(fam.PJThread, AuthorKind.Person, fam.Jeff.ToString(), "Current thread mentions deploy 48", t0.AddMinutes(10));

        var res = await SearchAsync(fam.PJThread, fam.Jeff, [fam.Jeff], new { query = "\"deploy 48\"", context = 1 });
        res.Outcome.ShouldBe(ToolOutcome.Succeeded, res.Content);
        res.Content.ShouldContain("Room \"Family\"");
        res.Content.ShouldContain("Amanda");
        res.Content.ShouldContain("Direct chat");
        res.Content.ShouldContain("Backup notes");
        res.Content.ShouldContain("before neighbor message");
        res.Content.ShouldContain("after neighbor message");
        res.Content.ShouldNotContain("Current thread mentions deploy 48");

        var withCurrent = await SearchAsync(fam.PJThread, fam.Jeff, [fam.Jeff], new { query = "\"deploy 48\"", include_current = true });
        withCurrent.Outcome.ShouldBe(ToolOutcome.Succeeded);
        withCurrent.Content.ShouldContain("Current thread mentions deploy 48");
    }

    [Fact]
    public async Task shared_room_search_never_leaks_private_chats_other_rooms_or_private_turns()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [SessionSearchTool.Name]);
        var pa = await f.PrivateRoomAsync(fam.Amanda);
        var paThread = await f.StartThreadAsync(fam.Amanda, pa, "Amanda Private");
        var guysRoom = await f.CreateSharedRoomAsync(fam.Jeff, "Guys", [fam.Jeff, fam.Gus], ["jules"]);
        var guysThread = await f.StartThreadAsync(fam.Jeff, guysRoom, "Guys Thread");
        var otherGroup = await f.CreateSharedRoomAsync(fam.Jeff, "Both", [fam.Jeff, fam.Amanda], ["jules"]);
        var bothThread = await f.StartThreadAsync(fam.Jeff, otherGroup, "Shared History");

        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        // Must NOT be visible to shared room G ({Jeff, Amanda}).
        await SeedPostAsync(fam.PJThread, AuthorKind.Person, fam.Jeff.ToString(), "secret-token jeff-private", t0);
        await SeedPostAsync(paThread, AuthorKind.Person, fam.Amanda.ToString(), "secret-token amanda-private", t0.AddMinutes(1));
        await SeedPostAsync(guysThread, AuthorKind.Person, fam.Jeff.ToString(), "secret-token jeff-gus-only", t0.AddMinutes(2));
        await SeedPostAsync(fam.GThread, AuthorKind.Agent, "jules", "secret-token private-to-jeff-in-room", t0.AddMinutes(3),
            scope: $"person:{fam.Jeff:N}");

        // Must BE visible to shared room G ({Jeff, Amanda}).
        await SeedPostAsync(bothThread, AuthorKind.Person, fam.Amanda.ToString(), "secret-token visible-to-both", t0.AddMinutes(4));

        var res = await SearchAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], new { query = "secret-token" });
        res.Outcome.ShouldBe(ToolOutcome.Succeeded, res.Content);
        res.Content.ShouldContain("visible-to-both");
        res.Content.ShouldNotContain("jeff-private");
        res.Content.ShouldNotContain("amanda-private");
        res.Content.ShouldNotContain("jeff-gus-only");
        res.Content.ShouldNotContain("private-to-jeff-in-room");

        // Shared-room empty search clarifies that private/narrower chats were not searched; DM empty search stays direct.
        var roomMiss = await SearchAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], new { query = "jeff-private" });
        roomMiss.Outcome.ShouldBe(ToolOutcome.Succeeded);
        roomMiss.Content.ShouldContain("visible to everyone in this room");

        var dmMiss = await SearchAsync(fam.PJThread, fam.Jeff, [fam.Jeff], new { query = "nonexistent-needle-xyz" });
        dmMiss.Outcome.ShouldBe(ToolOutcome.Succeeded);
        dmMiss.Content.ShouldBe("No matching past messages found.");
    }

    [Fact]
    public async Task leaving_room_closed_threads_deleting_rooms_off_record_and_other_orgs_are_excluded()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [SessionSearchTool.Name]);
        var pa = await f.PrivateRoomAsync(fam.Amanda);
        var amandaSearchThread = await f.StartThreadAsync(fam.Amanda, pa, "Amanda Search");

        var closedThread = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Closed Chat");
        var deletingRoom = await f.CreateSharedRoomAsync(fam.Jeff, "Deleting Room", [fam.Jeff, fam.Amanda], ["jules"]);
        var deletingThread = await f.StartThreadAsync(fam.Jeff, deletingRoom, "Doomed Thread");

        var (otherOrg, otherPerson, otherRoom, otherThread) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new Organization { Id = otherOrg, Name = "Other org" });
            s.Store(new Person { Id = otherPerson, OrgId = otherOrg, Role = OrgRole.Admin, DisplayName = "Outsider" });
            s.Store(new Room { Id = otherRoom, OrgId = otherOrg, Kind = RoomKind.Private, Name = "Other", People = [otherPerson], Agents = ["jules"] });
            s.Events.StartStream<ConversationThread>(otherThread, new ThreadStarted(otherThread, otherRoom, otherOrg, "Other Org", otherPerson));
            await s.SaveChangesAsync();
        }

        var t0 = DateTimeOffset.UtcNow.AddMinutes(-20);
        // 1. Off-record post + off-record context neighbor.
        await SeedPostAsync(fam.GThread, AuthorKind.Person, fam.Jeff.ToString(), "alpha offrecord-neighbor", t0, offRecord: true);
        await SeedPostAsync(fam.GThread, AuthorKind.Person, fam.Jeff.ToString(), "alpha visible-hit", t0.AddMinutes(1), offRecord: false);
        await SeedPostAsync(fam.GThread, AuthorKind.Person, fam.Jeff.ToString(), "alpha offrecord-hit", t0.AddMinutes(2), offRecord: true);

        // 2. Closed thread post.
        await SeedPostAsync(closedThread, AuthorKind.Person, fam.Jeff.ToString(), "alpha closed-hit", t0.AddMinutes(3));
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(closedThread, new ThreadClosed(fam.Jeff, DateTimeOffset.UtcNow));
            var r = (await s.LoadAsync<Room>(deletingRoom))!;
            r.DeletingAt = DateTimeOffset.UtcNow;
            s.Store(r);
            await s.SaveChangesAsync();
        }

        // 3. Deleting room + other org.
        await SeedPostAsync(deletingThread, AuthorKind.Person, fam.Jeff.ToString(), "alpha deleting-hit", t0.AddMinutes(4));
        await SeedPostAsync(otherThread, AuthorKind.Person, otherPerson.ToString(), "alpha other-org-hit", t0.AddMinutes(5));

        var jeffSearch = await SearchAsync(fam.PJThread, fam.Jeff, [fam.Jeff], new { query = "alpha", context = 1 });
        jeffSearch.Outcome.ShouldBe(ToolOutcome.Succeeded, jeffSearch.Content);
        jeffSearch.Content.ShouldContain("visible-hit");
        jeffSearch.Content.ShouldNotContain("offrecord-neighbor");
        jeffSearch.Content.ShouldNotContain("offrecord-hit");
        jeffSearch.Content.ShouldNotContain("closed-hit");
        jeffSearch.Content.ShouldNotContain("deleting-hit");
        jeffSearch.Content.ShouldNotContain("other-org-hit");

        // Amanda sees G before leaving, and stops seeing it immediately after leaving room G.
        var amandaBefore = await SearchAsync(amandaSearchThread, fam.Amanda, [fam.Amanda], new { query = "alpha" });
        amandaBefore.Content.ShouldContain("visible-hit");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/rooms/{fam.G}/leave");
            s.StatusCodeShouldBe(204);
        });

        var amandaAfter = await SearchAsync(amandaSearchThread, fam.Amanda, [fam.Amanda], new { query = "alpha" });
        amandaAfter.Outcome.ShouldBe(ToolOutcome.Succeeded);
        amandaAfter.Content.ShouldNotContain("visible-hit");
    }

    [Fact]
    public async Task supports_room_role_date_thread_filters_and_rejects_bad_arguments()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [SessionSearchTool.Name]);
        var t1 = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Old Plan");
        var t2 = await f.StartThreadAsync(fam.Jeff, fam.G, "Room Plan");

        await SeedPostAsync(t1, AuthorKind.Person, fam.Jeff.ToString(), "horizon beta item", new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero));
        await SeedPostAsync(t1, AuthorKind.Agent, "jules", "horizon agent reply", new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero));
        await SeedPostAsync(t2, AuthorKind.Person, fam.Amanda.ToString(), "horizon room item", new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));

        // room = "current" from PJThread should find t1 (in PJ) but not t2 (in G).
        var roomOnly = await SearchAsync(fam.PJThread, fam.Jeff, [fam.Jeff], new { query = "horizon", room = "current" });
        roomOnly.Content.ShouldContain("beta item");
        roomOnly.Content.ShouldNotContain("room item");

        // role = "agent" and date range filter (context = 0 so neighboring person message isn't shown as context).
        var agentRecent = await SearchAsync(fam.PJThread, fam.Jeff, [fam.Jeff], new
        {
            query = "horizon",
            role = "agent",
            after = "2026-11-05T00:00:00Z",
            before = "2026-11-12T00:00:00Z",
            context = 0,
        });
        agentRecent.Content.ShouldContain("agent reply");
        agentRecent.Content.ShouldNotContain("beta item");
        agentRecent.Content.ShouldNotContain("room item");

        // thread_id filter.
        var oneThread = await SearchAsync(fam.PJThread, fam.Jeff, [fam.Jeff], new { query = "horizon", thread_id = t2.ToString() });
        oneThread.Content.ShouldContain("room item");
        oneThread.Content.ShouldNotContain("agent reply");

        // Bad query / bad args fail cleanly.
        var bad = await SearchAsync(fam.PJThread, fam.Jeff, [fam.Jeff], new { query = "   " });
        bad.Outcome.ShouldBe(ToolOutcome.Failed);

        var badDates = await SearchAsync(fam.PJThread, fam.Jeff, [fam.Jeff], new
        {
            query = "horizon",
            after = "2026-11-20T00:00:00Z",
            before = "2026-11-10T00:00:00Z",
        });
        badDates.Outcome.ShouldBe(ToolOutcome.Failed);
    }
}
