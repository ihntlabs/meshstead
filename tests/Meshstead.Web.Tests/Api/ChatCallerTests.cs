using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The caller arrives on the Chat routes Task 1.3 converted, through the registration in <c>Program.cs</c> (the caller middleware):
/// the endpoints take a <c>[NotBody] Person caller</c> and read no principal. Without the registration a chain that takes one builds
/// it blank (<c>new Person()</c>, empty ids), and a blank caller is in no room: the member's own lists coming back, and the chat they
/// start being started by them, are what show the middleware ran. Every gate that moved into a <c>LoadAsync</c> refuses with the fixed
/// RFC problem body (owner's default 1): each read for someone outside the room, an admin outside it, and a chat that is closed; the
/// writes whose verdict is decided under a lock (grant, deny, undo, redo) for someone outside the room, before any lock is asked for;
/// and the refusals those writes decide inside the lock carry the same bytes as the gate's.
/// </summary>
[Collection("meshstead")]
public class ChatCallerTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The family (Jeff the admin and Amanda in room G, with its chat), an outsider in the org, and an admin who is in no room.</summary>
    private sealed record Org(Family Fam, Guid Outsider, Guid OtherAdmin, string File);

    private async Task<Org> OrgAsync()
    {
        var fam = await f.FamilyAsync();
        var outsider = (await f.AddPersonAsync(fam.Jeff, "Outsider")).PersonId;
        var otherAdmin = (await f.AddPersonAsync(fam.Jeff, "Other admin", OrgRole.Admin)).PersonId;
        var file = await f.SeedFileAsync(fam.GThread, $"room:{fam.G}");
        return new Org(fam, outsider, otherAdmin, file);
    }

    private static async Task ShouldBeTheFixedRefusalAsync(Alba.IScenarioResult r, int status, string why)
    {
        r.Context.Response.StatusCode.ShouldBe(status, why);
        (await r.ReadAsTextAsync()).ShouldBe(ProblemBodies.For(status), why);
        r.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType, customMessage: why);
    }

    private Task<Alba.IScenarioResult> GetAsync(Guid person, string url) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.IgnoreStatusCode(); });

    private Task<Alba.IScenarioResult> PostAsync(Guid person, string url) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url(url); s.IgnoreStatusCode(); });

    private async Task CloseAsync(Guid thread, Guid by)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(thread);
        ThreadCloser.Close(stream, by, DateTimeOffset.UtcNow).ShouldBeTrue();
        await session.SaveChangesAsync();
    }

    /// <summary>Straight into the store: archiving through the endpoint would cascade work this test does not wait for.</summary>
    private async Task ArchiveAsync(Guid room)
    {
        await using var s = f.Host.DocumentStore().LightweightSession();
        var archiving = (await s.LoadAsync<Room>(room)).ShouldNotBeNull();
        archiving.ArchivedAt = DateTimeOffset.UtcNow;
        s.Store(archiving);
        await s.SaveChangesAsync();
    }

    [Fact]
    public async Task the_caller_arrives_a_member_sees_their_own_rooms_and_starts_a_chat_as_themselves()
    {
        var org = await OrgAsync();
        var fam = org.Fam;

        // The rooms list is the signed-in person's: Amanda is in G, not in Jeff's private room; the outsider is in none.
        var amandas = await GetAsync(fam.Amanda, "/api/rooms");
        amandas.Context.Response.StatusCode.ShouldBe(200);
        using (var rooms = JsonDocument.Parse(await amandas.ReadAsTextAsync()))
            rooms.RootElement.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ShouldBe([fam.G]);
        (await (await GetAsync(org.Outsider, "/api/rooms")).ReadAsTextAsync()).ShouldBe("[]");

        // A chat Amanda starts is started by her: the caller is the one signed in.
        var started = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Post.Json(new { title = "Hers" }).ToUrl($"/api/rooms/{fam.G}/threads"); s.StatusCodeShouldBe(201); });
        var id = (await started.ReadAsJsonAsync<ThreadCreated>())!.ThreadId;
        (await f.ThreadEventsAsync(id)).OfType<ThreadStarted>().ShouldHaveSingleItem().StartedBy.ShouldBe(fam.Amanda);

        // Her private room with jules is hers alone.
        var opened = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Post.Url("/api/agents/jules/private-room"); s.StatusCodeShouldBe(200); });
        var mine = (await opened.ReadAsJsonAsync<RoomRef>())!.RoomId;
        await using var q = f.Query();
        (await q.LoadAsync<Room>(mine)).ShouldNotBeNull().People.ShouldBe([fam.Amanda]);

        // And the outsider is refused the start with the fixed body.
        await ShouldBeTheFixedRefusalAsync(
            await f.Host.Scenario(s => { s.AsPerson(org.Outsider); s.Post.Json(new { title = "Not theirs" }).ToUrl($"/api/rooms/{fam.G}/threads"); s.IgnoreStatusCode(); }),
            404, "the outsider's start");
    }

    public enum Read { Messages, Approvals, Checkpoints, Files, Artifact, RunningTurns, Threads }

    private static string Url(Read read, Org org) => read switch
    {
        Read.Messages => $"/api/threads/{org.Fam.GThread}/messages",
        Read.Approvals => $"/api/threads/{org.Fam.GThread}/approvals",
        Read.Checkpoints => $"/api/threads/{org.Fam.GThread}/checkpoints",
        Read.Files => $"/api/threads/{org.Fam.GThread}/files",
        Read.Artifact => $"/api/threads/{org.Fam.GThread}/artifacts/{org.File}",
        Read.RunningTurns => $"/api/threads/{org.Fam.GThread}/turns/running",
        _ => $"/api/rooms/{org.Fam.G}/threads",
    };

    [Theory]
    [InlineData(Read.Messages)]
    [InlineData(Read.Approvals)]
    [InlineData(Read.Checkpoints)]
    [InlineData(Read.Files)]
    [InlineData(Read.Artifact)]
    [InlineData(Read.RunningTurns)]
    [InlineData(Read.Threads)]
    public async Task a_read_whose_gate_moved_into_its_loader_answers_a_member_and_refuses_anyone_outside_the_room_with_the_fixed_404(Read read)
    {
        var org = await OrgAsync();

        // Control: someone in the room is let through, as themselves.
        (await GetAsync(org.Fam.Amanda, Url(read, org))).Context.Response.StatusCode.ShouldBe(200);

        await ShouldBeTheFixedRefusalAsync(await GetAsync(org.Outsider, Url(read, org)), 404, "someone in the org but not in the room");
        // An admin who is not in the room is not told what is in it either: reading is for the room's people.
        await ShouldBeTheFixedRefusalAsync(await GetAsync(org.OtherAdmin, Url(read, org)), 404, "an admin outside the room");
    }

    /// <summary>
    /// The gate's own check, which no read behind it repeats: a chat that is closed (being deleted) is gone, even to someone still in
    /// its room (the file store, for one, checks only the room). For the room's list of chats, a room being deleted.
    /// </summary>
    [Theory]
    [InlineData(Read.Messages)]
    [InlineData(Read.Approvals)]
    [InlineData(Read.Checkpoints)]
    [InlineData(Read.Files)]
    [InlineData(Read.Artifact)]
    [InlineData(Read.RunningTurns)]
    [InlineData(Read.Threads)]
    public async Task a_read_of_a_closed_chat_or_a_room_being_deleted_is_refused_to_its_own_members_with_the_fixed_404(Read read)
    {
        var org = await OrgAsync();
        if (read == Read.Threads)
        {
            await using var s = f.Host.DocumentStore().LightweightSession();
            var deleting = (await s.LoadAsync<Room>(org.Fam.G)).ShouldNotBeNull();
            deleting.DeletingAt = DateTimeOffset.UtcNow;
            s.Store(deleting);
            await s.SaveChangesAsync();
        }
        else await CloseAsync(org.Fam.GThread, org.Fam.Jeff);

        await ShouldBeTheFixedRefusalAsync(await GetAsync(org.Fam.Amanda, Url(read, org)), 404, "a member, of a chat that is gone");
    }

    public enum Act { Grant, Deny, Undo, Redo }

    private static string Url(Act act, Guid thread) => act switch
    {
        Act.Grant => $"/api/threads/{thread}/approvals/{Guid.NewGuid()}/c1/grant",
        Act.Deny => $"/api/threads/{thread}/approvals/{Guid.NewGuid()}/c1/deny",
        Act.Undo => $"/api/threads/{thread}/checkpoints/{Guid.NewGuid()}/undo",
        _ => $"/api/threads/{thread}/checkpoints/{Guid.NewGuid()}/redo",
    };

    /// <summary>
    /// The four writes whose verdict is decided under a lock answer every 404 with the same bytes: someone outside the room, and someone
    /// in it who names no card or checkpoint (refused inside the write). This pins the bytes, not where the refusal comes from: with the
    /// gate removed, an outsider would reach the write, name nothing there, and get the same 404. That the gate itself refuses is proved
    /// by <see cref="an_outsider_is_refused_a_grant_or_deny_without_waiting_for_the_chats_lock"/> (grant, deny: no lock is asked for) and
    /// <see cref="in_an_archived_room_an_undo_is_refused_to_an_outsider_as_not_there_and_to_a_member_as_archived"/> (undo, redo: the gate
    /// answers before the archive check).
    /// </summary>
    [Theory]
    [InlineData(Act.Grant)]
    [InlineData(Act.Deny)]
    [InlineData(Act.Undo)]
    [InlineData(Act.Redo)]
    public async Task a_write_decided_under_a_lock_refuses_an_outsider_and_a_member_naming_nothing_with_the_same_404(Act act)
    {
        var org = await OrgAsync();

        await ShouldBeTheFixedRefusalAsync(await PostAsync(org.Outsider, Url(act, org.Fam.GThread)), 404, "someone outside the room");
        await ShouldBeTheFixedRefusalAsync(await PostAsync(org.OtherAdmin, Url(act, org.Fam.GThread)), 404, "an admin outside the room");
        await ShouldBeTheFixedRefusalAsync(await PostAsync(org.Fam.Amanda, Url(act, org.Fam.GThread)), 404, "a member naming nothing, inside the write");
    }

    /// <summary>
    /// The undo and redo gate comes before the archive check: in an archived room someone outside it is told the chat is not there (never
    /// the 409, which would say the room exists and is archived), and someone in it is told it is archived.
    /// </summary>
    [Theory]
    [InlineData(Act.Undo)]
    [InlineData(Act.Redo)]
    public async Task in_an_archived_room_an_undo_is_refused_to_an_outsider_as_not_there_and_to_a_member_as_archived(Act act)
    {
        var org = await OrgAsync();
        await ArchiveAsync(org.Fam.G);

        await ShouldBeTheFixedRefusalAsync(await PostAsync(org.Outsider, Url(act, org.Fam.GThread)), 404, "an outsider: the gate, before the archive check");

        var member = await PostAsync(org.Fam.Amanda, Url(act, org.Fam.GThread));
        member.Context.Response.StatusCode.ShouldBe(409);
        using var body = JsonDocument.Parse(await member.ReadAsTextAsync());
        body.RootElement.GetProperty("title").GetString().ShouldBe(RoomAccess.ArchivedTitle);
    }

    /// <summary>
    /// The gate decides before the chat's lock is asked for: someone outside the room never waits behind a turn holding the chat, so
    /// the 404 comes back as fast as an absent chat's (no timing tells them the chat is there and busy).
    /// </summary>
    [Theory]
    [InlineData(Act.Grant)]
    [InlineData(Act.Deny)]
    public async Task an_outsider_is_refused_a_grant_or_deny_without_waiting_for_the_chats_lock(Act act)
    {
        var org = await OrgAsync();

        await f.AssertRefusedWithoutTheLockAsync(org.Fam.GThread, s =>
        {
            s.AsPerson(org.Outsider);
            s.Post.Url(Url(act, org.Fam.GThread));
            s.StatusCodeShouldBe(404);
        });
    }

    /// <summary>
    /// A grant's mode is the request's own check, and comes before the gate as it always did: a mode that is none of the three is a 400
    /// for anyone signed in, in the room or not. It says nothing about the chat.
    /// </summary>
    [Fact]
    public async Task an_unknown_grant_mode_is_a_400_before_the_gate()
    {
        var org = await OrgAsync();
        var url = $"/api/threads/{org.Fam.GThread}/approvals/{Guid.NewGuid()}/c1/grant?mode=sometimes";

        foreach (var person in new[] { org.Outsider, org.Fam.Amanda })
        {
            var r = await PostAsync(person, url);
            r.Context.Response.StatusCode.ShouldBe(400);
            using var body = JsonDocument.Parse(await r.ReadAsTextAsync());
            body.RootElement.GetProperty("title").GetString().ShouldBe(GrantApprovalEndpoint.ModeTitle);
        }
    }

    /// <summary>A standing rule of <paramref name="owner"/>'s, as an "always allow" makes it.</summary>
    private async Task<Guid> RuleAsync(Guid org, Guid owner, string target)
    {
        var id = StandingApprovals.IdFor(owner, "write_file", target, "key");
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.StartStream<StandingApprovalRule>(id, new StandingApprovalCreated(id, org, owner, "write_file", target, "key",
            "label", Guid.NewGuid(), Guid.NewGuid(), "c1", DateTimeOffset.UtcNow, Guid.NewGuid()));
        await session.SaveChangesAsync();
        return id;
    }

    private Task<Alba.IScenarioResult> RevokeAsync(Guid person, Guid rule) =>
        f.Host.Scenario(s => { s.AsPerson(person); s.Delete.Url($"/api/me/standing-approvals/{rule}"); s.IgnoreStatusCode(); });

    private async Task<IReadOnlyList<object>> RuleEventsAsync(Guid rule)
    {
        await using var q = f.Query();
        return [.. (await q.Events.FetchStreamAsync(rule)).Select(e => e.Data)];
    }

    /// <summary>
    /// Taking back a standing rule is its owner's: someone else's rule, one already taken back, and one that does not exist are all the
    /// same 404 with the fixed body (not told apart), and only the owner's first revoke writes anything.
    /// </summary>
    [Fact]
    public async Task a_standing_rule_is_taken_back_by_its_owner_alone_and_every_refusal_is_the_same_404()
    {
        var org = await OrgAsync();
        var orgId = await f.OrgOfAsync(org.Fam.Jeff);
        var rule = await RuleAsync(orgId, org.Fam.Amanda, "room:x");

        await ShouldBeTheFixedRefusalAsync(await RevokeAsync(org.Fam.Jeff, rule), 404, "an admin's revoke of someone else's rule, on this route");
        (await RuleEventsAsync(rule)).ShouldHaveSingleItem().ShouldBeOfType<StandingApprovalCreated>("a refusal writes nothing");

        (await RevokeAsync(org.Fam.Amanda, rule)).Context.Response.StatusCode.ShouldBe(204);
        var revoked = (await RuleEventsAsync(rule)).Last().ShouldBeOfType<StandingApprovalRevoked>();
        revoked.By.ShouldBe(org.Fam.Amanda, "the caller is the one signed in");

        await ShouldBeTheFixedRefusalAsync(await RevokeAsync(org.Fam.Amanda, rule), 404, "already taken back");
        await ShouldBeTheFixedRefusalAsync(await RevokeAsync(org.Fam.Amanda, Guid.NewGuid()), 404, "no such rule");
        (await RuleEventsAsync(rule)).Count.ShouldBe(2, "only the first revoke wrote");
    }
}
