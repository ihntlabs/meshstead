using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http;
using Meshstead.Web.Lifecycle;
using Wolverine;
using Wolverine.Tracking;

using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// What the HTTP surface looks like from outside, pinned so that a refactor of how the endpoints are written can prove it
/// changed none of it: who is refused with what (the fixed RFC problem body since Task 1.3), and the writes that change nothing.
/// </summary>
[Collection("meshstead")]
public class WireSurfaceTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private const string AdminName = "Admin display name";
    private const string OwnerName = "Owner display name";
    private const string MemberName = "Member display name";
    private const string OutsiderName = "Outsider display name";
    private const string RoomName = "Room display name";

    /// <summary>
    /// An org of an admin, a room's owner, its member and an outsider (in the org, in no room). The owner's shared room
    /// holds the owner and the member and has one chat the owner started; the owner also has a private room.
    /// </summary>
    private sealed record Org(Guid Admin, Guid Owner, Guid Member, Guid Outsider, Guid Shared, Guid Thread, Guid Private);

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync(AdminName)).PersonId;
        var owner = (await f.AddPersonAsync(admin, OwnerName)).PersonId;
        var member = (await f.AddPersonAsync(admin, MemberName)).PersonId;
        var outsider = (await f.AddPersonAsync(admin, OutsiderName)).PersonId;
        await f.CreateAgentAsync(admin);
        var shared = await f.CreateSharedRoomAsync(owner, RoomName, [member], ["jules"]);
        var thread = await f.StartThreadAsync(owner, shared);
        var mine = await f.PrivateRoomAsync(owner);
        return new Org(admin, owner, member, outsider, shared, thread, mine);
    }

    /// <summary>The routes a refusal is pinned for. Each name is the verb and the last part of the path.</summary>
    public enum Route
    {
        PutName, PutAgents, PutOwner, PutPeople, PutOpenToOrg, PutAllowMemberYolo, PostArchive, PostRestore, DeleteRoom,
        PostLeave, PostThreads, PostMessages, PostSendAway, PostStopTurn, PostRetryTurn, PostBranchThread, PostRegenerateTurn, PostEditAndResend, PutHidden, DeleteHidden, DeleteThread,
        PostArchiveWithARoomBody, PostThreadsToAnArchivedRoom, PostMessagesToAnArchivedRoom, GetRunningTurns, GetThreadActivity,
        GetMailCalConfigRequests, PostMailCalConfigRequestCancel, GetEgressApprovals, PostEgressApprovalDecide,
        GetBrowserSession, PostSaveBrowserSession, PostStartBrowserRecording, PostStopBrowserRecording,
        GetRoomWorkspaceBinding, PutRoomWorkspaceBinding, PutRoomRetention,
        PutRoomPin, DeleteRoomPin, PutRoomFolder, DeleteRoomFolder,
        PutThreadPin, DeleteThreadPin, PutChatFolder, DeleteChatFolder,
    }

    public enum Caller { Member, Outsider, OwnerOnPrivateRoom }

    private static readonly Route[] Managed =
        [Route.PutName, Route.PutAgents, Route.PutOwner, Route.PutPeople, Route.PutOpenToOrg, Route.PutAllowMemberYolo, Route.PostArchive, Route.PostRestore, Route.DeleteRoom];

    private static readonly Route[] MemberWrites =
        [Route.PostLeave, Route.PostThreads, Route.PostThreadsToAnArchivedRoom, Route.PostMessages, Route.PostMessagesToAnArchivedRoom, Route.PostSendAway, Route.PostStopTurn, Route.PostRetryTurn, Route.PostBranchThread, Route.PostRegenerateTurn, Route.PostEditAndResend, Route.PutHidden, Route.DeleteHidden, Route.DeleteThread,
            Route.PutRoomPin, Route.DeleteRoomPin, Route.PutRoomFolder, Route.DeleteRoomFolder, Route.PutThreadPin, Route.DeleteThreadPin];

    public static TheoryData<Route, Caller, int> Refusals()
    {
        var rows = new TheoryData<Route, Caller, int>();
        foreach (var route in Managed)
        {
            rows.Add(route, Caller.Member, 403);
            rows.Add(route, Caller.Outsider, 404);
            rows.Add(route, Caller.OwnerOnPrivateRoom, 404);
        }
        foreach (var route in MemberWrites) rows.Add(route, Caller.Outsider, 404);
        // Leave's own refusal, from its Validate (after the member gate): a private room is not left, even by its only person.
        rows.Add(Route.PostLeave, Caller.OwnerOnPrivateRoom, 404);
        rows.Add(Route.DeleteThread, Caller.Member, 403);
        rows.Add(Route.PostArchiveWithARoomBody, Caller.Outsider, 404);
        // A read, in the same table: a 404 for someone in the org but not in the room, never the list of running turns or activity.
        rows.Add(Route.GetRunningTurns, Caller.Outsider, 404);
        rows.Add(Route.GetThreadActivity, Caller.Outsider, 404);
        rows.Add(Route.GetMailCalConfigRequests, Caller.Outsider, 404);
        rows.Add(Route.PostMailCalConfigRequestCancel, Caller.Outsider, 404);
        rows.Add(Route.GetEgressApprovals, Caller.Outsider, 404);
        rows.Add(Route.PostEgressApprovalDecide, Caller.Outsider, 404);
        rows.Add(Route.GetBrowserSession, Caller.Outsider, 404);
        rows.Add(Route.PostSaveBrowserSession, Caller.Outsider, 404);
        rows.Add(Route.PostStartBrowserRecording, Caller.Outsider, 404);
        rows.Add(Route.PostStopBrowserRecording, Caller.Outsider, 404);
        rows.Add(Route.GetRoomWorkspaceBinding, Caller.Outsider, 404);
        rows.Add(Route.PutRoomWorkspaceBinding, Caller.Outsider, 404);
        rows.Add(Route.PutRoomWorkspaceBinding, Caller.Member, 403);
        rows.Add(Route.PutRoomRetention, Caller.Outsider, 404);
        rows.Add(Route.PutRoomRetention, Caller.Member, 403);
        rows.Add(Route.PutChatFolder, Caller.Outsider, 404);
        rows.Add(Route.DeleteChatFolder, Caller.Outsider, 404);
        return rows;
    }

    /// <summary>
    /// The request for <paramref name="route"/>. Every route that takes a body is sent an invalid one, so a check that ran before
    /// the gate would answer 400 where the gate says 403 or 404.
    /// </summary>
    private static void Request(Alba.Scenario s, Route route, Org org, Guid room, Room roomDocument)
    {
        var thread = org.Thread;
        switch (route)
        {
            case Route.PutName: s.Put.Json(new { name = " " }).ToUrl($"/api/rooms/{room}/name"); break;
            case Route.PutAgents: s.Put.Json(new[] { "no-such-agent" }).ToUrl($"/api/rooms/{room}/agents"); break;
            case Route.PutOwner: s.Put.Json(new { personId = org.Outsider }).ToUrl($"/api/rooms/{room}/owner"); break;
            case Route.PutPeople: s.Put.Json(new[] { Guid.NewGuid() }).ToUrl($"/api/rooms/{room}/people"); break;
            case Route.PutOpenToOrg: s.Put.Json(new { openToOrg = true }).ToUrl($"/api/rooms/{room}/open-to-org"); break;
            case Route.PutAllowMemberYolo: s.Put.Json(new { }).ToUrl($"/api/rooms/{room}/allow-member-yolo"); break;
            case Route.PostArchive: s.Post.Url($"/api/rooms/{room}/archive"); break;
            case Route.PostRestore: s.Post.Url($"/api/rooms/{room}/restore"); break;
            case Route.DeleteRoom: s.Delete.Url($"/api/rooms/{room}"); break;
            case Route.PostLeave: s.Post.Url($"/api/rooms/{room}/leave"); break;
            case Route.PostThreads: s.Post.Json(new { title = new string('t', 201) }).ToUrl($"/api/rooms/{room}/threads"); break;
            // The archived room also refuses a start (409), as does the title: a caller who is refused at the gate is told neither.
            // Only this row has an archived room, so it alone catches a loader that checks Archived before membership (a 409 to an
            // outsider, which tells them the room exists). A Validate declared before LoadAsync is caught by the PostThreads row
            // as well: a refused caller's Validate always gets a null room, so both rows answer 500 then.
            case Route.PostThreadsToAnArchivedRoom: s.Post.Json(new { title = new string('t', 201) }).ToUrl($"/api/rooms/{room}/threads"); break;
            case Route.PostMessages: s.Post.Json(new { text = "" }).ToUrl($"/api/threads/{thread}/messages"); break;
            // As the archived start above: the room refuses a post (409), as does the empty text (400), and a caller refused at the gate is
            // told neither. Only this row has an archived room, so it alone catches a loader that checks Archived before membership.
            case Route.PostMessagesToAnArchivedRoom: s.Post.Json(new { text = "" }).ToUrl($"/api/threads/{thread}/messages"); break;
            case Route.PostSendAway: s.Post.Url($"/api/threads/{thread}/agents/jules/send-away"); break;
            case Route.PostStopTurn: s.Post.Url($"/api/threads/{thread}/turns/{Guid.NewGuid()}/stop"); break;
            case Route.PostRetryTurn: s.Post.Url($"/api/threads/{thread}/turns/{Guid.NewGuid()}/retry"); break;
            case Route.PostBranchThread: s.Post.Json(new { messageId = Guid.NewGuid(), title = new string('t', 201) }).ToUrl($"/api/threads/{thread}/branch"); break;
            case Route.PostRegenerateTurn: s.Post.Url($"/api/threads/{thread}/turns/{Guid.NewGuid()}/regenerate"); break;
            case Route.PostEditAndResend: s.Post.Json(new { text = "" }).ToUrl($"/api/threads/{thread}/messages/{Guid.NewGuid()}/resend"); break;
            case Route.GetRunningTurns: s.Get.Url($"/api/threads/{thread}/turns/running"); break;
            case Route.GetThreadActivity: s.Get.Url($"/api/threads/{thread}/activity"); break;
            case Route.GetMailCalConfigRequests: s.Get.Url($"/api/threads/{thread}/mail-cal-config-requests"); break;
            case Route.PostMailCalConfigRequestCancel: s.Post.Url($"/api/threads/{thread}/mail-cal-config-requests/{Guid.NewGuid()}/cancel"); break;
            case Route.GetEgressApprovals: s.Get.Url($"/api/threads/{thread}/egress-approvals"); break;
            case Route.PostEgressApprovalDecide: s.Post.Json(new { decision = "once" }).ToUrl($"/api/egress-approvals/{Guid.NewGuid()}/decide"); break;
            case Route.GetBrowserSession: s.Get.Url($"/api/threads/{thread}/browser-session?agent=jules"); break;
            case Route.PostSaveBrowserSession: s.Post.Json(new { agent = "" }).ToUrl($"/api/threads/{thread}/browser-session/save"); break;
            case Route.PostStartBrowserRecording: s.Post.Json(new { agent = "" }).ToUrl($"/api/threads/{thread}/screen/recording/start"); break;
            case Route.PostStopBrowserRecording: s.Post.Json(new { agent = "" }).ToUrl($"/api/threads/{thread}/screen/recording/stop"); break;
            case Route.GetRoomWorkspaceBinding: s.Get.Url($"/api/rooms/{room}/workspace-binding"); break;
            case Route.PutRoomWorkspaceBinding: s.Put.Json(new { targetKind = "invalid_kind" }).ToUrl($"/api/rooms/{room}/workspace-binding"); break;
            case Route.PutRoomRetention: s.Put.Json(new { }).ToUrl($"/api/rooms/{room}/retention"); break;
            case Route.PutHidden: s.Put.Url($"/api/threads/{thread}/hidden"); break;
            case Route.DeleteHidden: s.Delete.Url($"/api/threads/{thread}/hidden"); break;
            case Route.DeleteThread: s.Delete.Url($"/api/threads/{thread}"); break;
            case Route.PutRoomPin: s.Put.Url($"/api/rooms/{room}/pin"); break;
            case Route.DeleteRoomPin: s.Delete.Url($"/api/rooms/{room}/pin"); break;
            case Route.PutRoomFolder: s.Put.Json(new { }).ToUrl($"/api/rooms/{room}/folder"); break;
            case Route.DeleteRoomFolder: s.Delete.Url($"/api/rooms/{room}/folder"); break;
            case Route.PutThreadPin: s.Put.Url($"/api/threads/{thread}/pin"); break;
            case Route.DeleteThreadPin: s.Delete.Url($"/api/threads/{thread}/pin"); break;
            case Route.PutChatFolder: s.Put.Json(new { name = "" }).ToUrl($"/api/me/chat-folders/{Guid.NewGuid()}"); break;
            case Route.DeleteChatFolder: s.Delete.Url($"/api/me/chat-folders/{Guid.NewGuid()}"); break;
            // A route that takes no body, sent one: the room's own document, which a bodyless endpoint's loaded room could be mistaken for.
            case Route.PostArchiveWithARoomBody: s.Post.Json(roomDocument).ToUrl($"/api/rooms/{room}/archive"); break;
            default: throw new ArgumentOutOfRangeException(nameof(route));
        }
    }

    /// <summary>Everything a refused request must leave as it was found.</summary>
    private sealed record World(string Room, int Rooms, int Audit, int Notices, int Threads, int Events, int RoomDeletions, int ThreadDeletions, int Hidden, string ChatOrganizations);

    private async Task<World> WorldAsync(Guid room)
    {
        await using var q = f.Query();
        return new World(
            JsonSerializer.Serialize(await q.LoadAsync<Room>(room)),
            await q.Query<Room>().CountAsync(),
            await q.Query<RoomAudit>().CountAsync(a => a.RoomId == room),
            await q.Query<RoomNotice>().CountAsync(n => n.RoomId == room),
            await q.Query<ConversationThread>().CountAsync(),
            await q.Events.QueryAllRawEvents().CountAsync(),
            await q.Query<RoomDeletion>().CountAsync(),
            await q.Query<ThreadDeletion>().CountAsync(),
            await q.Query<HiddenThread>().CountAsync(),
            JsonSerializer.Serialize(await q.Query<PersonChatOrganization>().OrderBy(o => o.Id).ToListAsync()));
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task refusals_keep_their_status_and_their_body(Route route, Caller caller, int expected)
    {
        var org = await OrgAsync();
        var person = caller switch
        {
            Caller.Member => org.Member,
            Caller.Outsider => org.Outsider,
            Caller.OwnerOnPrivateRoom => org.Owner,
            _ => throw new ArgumentOutOfRangeException(nameof(caller)),
        };
        var room = caller == Caller.OwnerOnPrivateRoom ? org.Private : org.Shared;
        if (route is Route.PostThreadsToAnArchivedRoom or Route.PostMessagesToAnArchivedRoom)
        {
            // Straight into the store: archiving through the endpoint would cascade messages into the tracked window.
            await using var s = f.Host.DocumentStore().LightweightSession();
            var archiving = (await s.LoadAsync<Room>(room))!;
            archiving.ArchivedAt = DateTimeOffset.UtcNow;
            s.Store(archiving);
            await s.SaveChangesAsync();
        }
        await using var q = f.Query();
        var document = (await q.LoadAsync<Room>(room))!;
        var before = await WorldAsync(room);

        IScenarioResult? result = null;
        var tracked = await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            result = await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                Request(s, route, org, room, document);
                s.IgnoreStatusCode();
            })));

        result!.Context.Response.StatusCode.ShouldBe(expected);
        // Every row's gate refuses with a problem since Task 1.3 (Lifecycle, Chat, then Admin: the people and the room create): the
        // fixed RFC body for the status (owner's default 1), where each answered an empty body before.
        (await result.ReadAsTextAsync()).ShouldBe(ProblemBodies.For(expected), "the fixed RFC body: the same for every request with this status, nothing about the room");
        result.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        (await WorldAsync(room)).ShouldBe(before);
        // A refusal cascades nothing: no notice, no people change, nothing published before a commit that never came.
        tracked.Sent.AllMessages().ShouldBeEmpty();
    }

    /// <summary>The skill routes a refusal is pinned for.</summary>
    public enum ActRoute { Share, UndoRoomsSkill, UndoRemovedRoomsSkill, UndoAgentsOwn, UndoRemovedAgentsOwn, DeleteRoomsSkill, DeleteRemovedRoomsSkill, DeleteAgentsOwn, DeleteRemovedAgentsOwn }

    public static TheoryData<ActRoute, Caller, int> ActRefusals() => new()
    {
        { ActRoute.Share, Caller.Member, 403 },
        { ActRoute.Share, Caller.Outsider, 404 },
        { ActRoute.UndoRoomsSkill, Caller.Outsider, 404 },
        // A removed skill is seen by no one, so its gate asks only who may undo: anyone else is still told it is not there.
        { ActRoute.UndoRemovedRoomsSkill, Caller.Outsider, 404 },
        { ActRoute.UndoAgentsOwn, Caller.Member, 403 },
        // A removed skill is never "forbidden": a member who may see the agent's own skill and may not undo its removal is told it is not there.
        { ActRoute.UndoRemovedAgentsOwn, Caller.Member, 404 },
        { ActRoute.DeleteRoomsSkill, Caller.Outsider, 404 },
        // A person may erase a skill the agent already removed, but only whoever could see it live: anyone else is told it is not there.
        { ActRoute.DeleteRemovedRoomsSkill, Caller.Outsider, 404 },
        { ActRoute.DeleteAgentsOwn, Caller.Member, 403 },
        // Nor for Delete: a member who may not erase a removed agent's own skill is told it is not there, as for an unknown id.
        { ActRoute.DeleteRemovedAgentsOwn, Caller.Member, 404 },
    };

    /// <summary>
    /// The skill acts keep a refusal's status, answer the fixed RFC problem body for it (owner's default 1: the same bytes for every
    /// request with that status, nothing about the skill), and change nothing. A refused caller who also sends a share body for a
    /// version that is long gone is told the refusal, not the 409 for the stale version (Template note 2: the gate is the loader's,
    /// and runs first).
    /// </summary>
    [Theory]
    [MemberData(nameof(ActRefusals))]
    public async Task a_refused_act_keeps_its_status_and_answers_the_fixed_body(ActRoute route, Caller caller, int expected)
    {
        var org = await OrgAsync();
        var orgId = await f.OrgOfAsync(org.Admin);
        var inRoom = await f.SeedSkillAsync(orgId, "jules", ReachOf(org.Shared), "room-steps", "1. Build.");
        var agents = await f.SeedLibrarySkillAsync(orgId, "shared-steps", "1. Ship.", sharedAgents: ["jules"]);
        var person = caller switch { Caller.Member => org.Member, Caller.Outsider => org.Outsider, _ => throw new ArgumentOutOfRangeException(nameof(caller)) };
        var skill = route is ActRoute.UndoAgentsOwn or ActRoute.UndoRemovedAgentsOwn or ActRoute.DeleteAgentsOwn or ActRoute.DeleteRemovedAgentsOwn
            ? agents
            : inRoom;
        if (route is ActRoute.UndoRemovedAgentsOwn or ActRoute.DeleteRemovedAgentsOwn) await f.DeleteSkillAsync(agents);
        if (route is ActRoute.UndoRemovedRoomsSkill or ActRoute.DeleteRemovedRoomsSkill)
        {
            skill = await f.SeedSkillAsync(orgId, "jules", ReachOf(org.Shared), "removed-steps", "1. Gone.");
            await f.DeleteSkillAsync(skill);
        }
        var change = (await f.AllSkillVersionsAsync(skill.Id)).Single().Id;
        async Task<string> WorldOfSkillsAsync() =>
            JsonSerializer.Serialize(new { skills = (await f.AllSkillsAsync()).OrderBy(x => x.Id), versions = (await f.AllSkillVersionsAsync()).OrderBy(x => x.Id) });
        var before = await WorldOfSkillsAsync();

        IScenarioResult? result = null;
        var tracked = await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            result = await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                switch (route)
                {
                    case ActRoute.Share: s.Post.Json(new { version = 99 }).ToUrl($"/api/skills/{skill.Id}/share"); break;
                    case ActRoute.UndoRoomsSkill or ActRoute.UndoRemovedRoomsSkill or ActRoute.UndoAgentsOwn or ActRoute.UndoRemovedAgentsOwn: s.Post.Url($"/api/skill-changes/{change}/undo"); break;
                    default: s.Delete.Url($"/api/skills/{skill.Id}"); break;
                }
                s.IgnoreStatusCode();
            })));

        result!.Context.Response.StatusCode.ShouldBe(expected);
        (await result.ReadAsTextAsync()).ShouldBe(ProblemBodies.For(expected), "the fixed RFC body: the same for every request with this status, nothing about the skill");
        result.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        (await WorldOfSkillsAsync()).ShouldBe(before);
        tracked.Sent.AllMessages().ShouldBeEmpty();
    }

    /// <summary>The skill reads a refusal is pinned for: the page, a version, an agent's list and changes, and a chat's notices.</summary>
    public enum ReadRoute { Page, Version, UnknownAgentsSkills, UnknownAgentsChanges, ChatNotices }

    public static TheoryData<ReadRoute, Caller> ReadRefusals() => new()
    {
        { ReadRoute.Page, Caller.Outsider },
        { ReadRoute.Version, Caller.Outsider },
        { ReadRoute.ChatNotices, Caller.Outsider },
        { ReadRoute.UnknownAgentsSkills, Caller.Member },
        { ReadRoute.UnknownAgentsChanges, Caller.Member },
    };

    /// <summary>
    /// What people read of skills answers a refusal with the fixed RFC 404 body (owner's default 1), whoever asks: a skill, a version or a
    /// chat's notices of a room the caller is not in, and the lists of an agent that is not the org's.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReadRefusals))]
    public async Task a_refused_skill_read_answers_the_fixed_404(ReadRoute route, Caller caller)
    {
        var org = await OrgAsync();
        var orgId = await f.OrgOfAsync(org.Admin);
        var inRoom = await f.SeedSkillAsync(orgId, "jules", ReachOf(org.Shared), "room-steps", "1. Build.");
        var person = caller switch { Caller.Member => org.Member, Caller.Outsider => org.Outsider, _ => throw new ArgumentOutOfRangeException(nameof(caller)) };

        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url(route switch
            {
                ReadRoute.Page => $"/api/skills/{inRoom.Id}",
                ReadRoute.Version => $"/api/skills/{inRoom.Id}/versions/1",
                ReadRoute.ChatNotices => $"/api/threads/{org.Thread}/skill-changes",
                ReadRoute.UnknownAgentsSkills => "/api/agents/no-such-agent/skills",
                _ => "/api/agents/no-such-agent/skills/changes",
            });
            s.IgnoreStatusCode();
        });

        result.Context.Response.StatusCode.ShouldBe(404);
        (await result.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound, "the fixed RFC body: nothing about the skill, the chat or the agent");
        result.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);
    }

    [Fact]
    public async Task a_chat_started_answers_201_with_its_location_and_id_and_its_stream_is_there()
    {
        var org = await OrgAsync();

        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new { title = "  Plan  " }).ToUrl($"/api/rooms/{org.Shared}/threads");
            s.StatusCodeShouldBe(201);
        });

        var id = (await result.ReadAsJsonAsync<ThreadCreated>())!.ThreadId;
        result.Context.Response.Headers.Location.ToString().ShouldBe($"/api/threads/{id}");
        // A CreationResponse (owner's default 3): the body is the id and the same location as a url, and nothing else.
        using (var body = JsonDocument.Parse(await result.ReadAsTextAsync()))
        {
            body.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["threadId", "url"], ignoreOrder: true);
            body.RootElement.GetProperty("url").GetString().ShouldBe($"/api/threads/{id}");
        }
        var started = (await f.ThreadEventsAsync(id)).ShouldHaveSingleItem().ShouldBeOfType<ThreadStarted>();
        (started.Title, started.StartedBy, started.RoomId).ShouldBe(("Plan", org.Member, org.Shared));
    }

    [Fact]
    public async Task a_shared_room_created_answers_201_with_its_location_and_id()
    {
        var org = await OrgAsync();

        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Member);
            s.Post.Json(new { name = "  Plan  ", people = new[] { org.Owner }, agents = new[] { "jules" } }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });

        var id = (await result.ReadAsJsonAsync<Meshstead.Web.Admin.SharedRoomCreated>())!.RoomId;
        result.Context.Response.Headers.Location.ToString().ShouldBe($"/api/rooms/{id}");
        // A CreationResponse (owner's default 3): the body is the id the web client reads and the same location as a url, and nothing else.
        using (var body = JsonDocument.Parse(await result.ReadAsTextAsync()))
        {
            body.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["roomId", "url"], ignoreOrder: true);
            body.RootElement.GetProperty("url").GetString().ShouldBe($"/api/rooms/{id}");
        }
        await using var q = f.Query();
        var room = (await q.LoadAsync<Room>(id)).ShouldNotBeNull();
        (room.Name, room.Owner, room.OrgId).ShouldBe(("Plan", org.Member, await f.OrgOfAsync(org.Member)), "the creator, as the middleware read them, owns it in their org");
        room.People.ShouldBe([org.Member, org.Owner]);
    }

    [Fact]
    public async Task a_query_string_cannot_open_the_gate()
    {
        var org = await OrgAsync();
        var before = await WorldAsync(org.Shared);

        // The gate is the loader's answer, never a value a request can supply: asking for it by name, in either case, changes nothing.
        var tracked = await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            foreach (var (person, expected) in new[] { (org.Member, 403), (org.Outsider, 404) })
            {
                var result = await f.Host.Scenario(s =>
                {
                    s.AsPerson(person);
                    s.Put.Json(new { name = "Taken over" }).ToUrl($"/api/rooms/{org.Shared}/name");
                    s.ConfigureHttpContext(c => c.Request.QueryString = new QueryString("?gate=Allowed&Gate=0"));
                    s.IgnoreStatusCode();
                });

                result.Context.Response.StatusCode.ShouldBe(expected);
                (await result.ReadAsTextAsync()).ShouldBe(ProblemBodies.For(expected));
            }
        }));

        tracked.Sent.AllMessages().ShouldBeEmpty();
        (await WorldAsync(org.Shared)).ShouldBe(before);
    }

    [Fact]
    public async Task a_body_cannot_stand_in_for_the_loaded_room()
    {
        var org = await OrgAsync();
        // The owner may archive both rooms. A call for A that carries B's document as its body must change A, and only A.
        var other = await f.CreateSharedRoomAsync(org.Owner, "Other room", [org.Member], ["jules"]);
        await using var q = f.Query();
        var otherDocument = (await q.LoadAsync<Room>(other))!;
        var otherBefore = JsonSerializer.Serialize(otherDocument);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(org.Owner);
            s.Post.Json(otherDocument).ToUrl($"/api/rooms/{org.Shared}/archive");
            s.StatusCodeShouldBe(204);
        });

        await using var after = f.Query();
        (await after.LoadAsync<Room>(org.Shared))!.Archived.ShouldBeTrue("the room in the route is the one archived");
        JsonSerializer.Serialize(await after.LoadAsync<Room>(other)).ShouldBe(otherBefore);
    }

    [Fact]
    public async Task no_op_changes_write_and_send_nothing()
    {
        var org = await OrgAsync();
        // A room that is archived already, and one that is not; the owner of both is already its owner.
        var archived = await f.CreateSharedRoomAsync(org.Owner, "Archived room", [org.Member], ["jules"]);
        await f.Host.Scenario(s => { s.AsPerson(org.Owner); s.Post.Url($"/api/rooms/{archived}/archive"); s.StatusCodeShouldBe(204); });
        // A chat jules has been sent away from already. (Send away records a dismissal for an agent in the room whether or not it is
        // listening, so that one whose listening lapsed while it works can still be stopped: only a repeat is a no-op.)
        var chat = await f.StartThreadAsync(org.Owner, org.Shared, "Quiet chat");
        await f.Host.Scenario(s => { s.AsPerson(org.Owner); s.Post.Url($"/api/threads/{chat}/agents/jules/send-away"); s.StatusCodeShouldBe(204); });

        async Task<(int Audit, int Notices, int Events, string Rooms)> StateAsync()
        {
            await using var q = f.Query();
            return (await q.Query<RoomAudit>().CountAsync(), await q.Query<RoomNotice>().CountAsync(), await q.Events.QueryAllRawEvents().CountAsync(),
                JsonSerializer.Serialize(await q.Query<Room>().OrderBy(r => r.Id).ToListAsync()));
        }

        var before = await StateAsync();
        before.Audit.ShouldBeGreaterThan(0, "control: the records this test counts are written when something does change");

        async Task NoOpAsync(Action<Alba.Scenario> request) =>
            await f.Host.Scenario(s => { s.AsPerson(org.Owner); request(s); s.StatusCodeShouldBe(204); });

        var tracked = await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await NoOpAsync(s => s.Post.Url($"/api/rooms/{archived}/archive"));
            await NoOpAsync(s => s.Post.Url($"/api/rooms/{org.Shared}/restore"));
            await NoOpAsync(s => s.Put.Json(new { personId = org.Owner }).ToUrl($"/api/rooms/{org.Shared}/owner"));
            await NoOpAsync(s => s.Post.Url($"/api/threads/{chat}/agents/jules/send-away"));
        }));

        (await StateAsync()).ShouldBe(before);
        tracked.Sent.MessagesOf<LifecycleNotice>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<RoomArchived>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<EngagementChanged>().ShouldBeEmpty();
    }

    [Fact]
    public async Task apps_routes_refuse_with_fixed_problem_bodies()
    {
        var org = await OrgAsync();
        var missingAppId = Guid.NewGuid();
        var orgAppId = Guid.NewGuid();
        var personalAppId = Guid.NewGuid();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var orgInfo = await s.LoadAsync<Person>(org.Owner);
            var now = DateTimeOffset.UtcNow;
            s.Store(new Meshstead.Apps.MeshsteadApp
            {
                Id = orgAppId,
                OrgId = orgInfo!.OrgId,
                Slug = "org-tracker",
                Name = "Org Tracker",
                ScopeKind = Meshstead.Apps.AppScopeKind.Org,
                OwnerPersonId = org.Owner,
                CurrentVersion = 1,
                CurrentArtifactId = Meshstead.Artifacts.ArtifactIds.New(),
                BundleBytes = 10,
                BundleSha256 = "abc",
                CreatedAt = now,
                UpdatedAt = now,
            });
            s.Store(new Meshstead.Apps.MeshsteadApp
            {
                Id = personalAppId,
                OrgId = orgInfo.OrgId,
                Slug = "private-tracker",
                Name = "Private Tracker",
                ScopeKind = Meshstead.Apps.AppScopeKind.Personal,
                OwnerPersonId = org.Owner,
                CurrentVersion = 1,
                CurrentArtifactId = Meshstead.Artifacts.ArtifactIds.New(),
                BundleBytes = 10,
                BundleSha256 = "def",
                CreatedAt = now,
                UpdatedAt = now,
            });
            await s.SaveChangesAsync();
        }

        async Task ExpectProblemAsync(Guid caller, Action<Alba.Scenario> req, int status)
        {
            var res = await f.Host.Scenario(s =>
            {
                s.AsPerson(caller);
                req(s);
                s.StatusCodeShouldBe(status);
            });
            (await res.ReadAsTextAsync()).ShouldBe(ProblemBodies.For(status));
            res.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        }

        // Unseen personal app and missing app both return identical 404 problem bodies.
        foreach (var id in new[] { missingAppId, personalAppId })
        {
            await ExpectProblemAsync(org.Outsider, s => s.Get.Url($"/api/apps/{id}"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Get.Url($"/api/apps/{id}/bundle"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Put.Json(new { name = "x", scopeKind = "Org" }).ToUrl($"/api/apps/{id}"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Post.Json(new { version = 1 }).ToUrl($"/api/apps/{id}/rollback"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Delete.Url($"/api/apps/{id}"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Get.Url($"/api/apps/{id}/state"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Put.Json(new { value = 1 }).ToUrl($"/api/apps/{id}/state/count"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Delete.Url($"/api/apps/{id}/state/count"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Post.Json(new { sql = "SELECT 1" }).ToUrl($"/api/apps/{id}/db/query"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Post.Json(new { sql = "SELECT 1" }).ToUrl($"/api/apps/{id}/db/exec"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Get.Url($"/api/apps/{id}/files"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Post.Json(new { fileName = "a.txt", dataBase64 = "aGk=" }).ToUrl($"/api/apps/{id}/files"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Get.Url($"/api/apps/{id}/files/{Guid.NewGuid()}"), 404);
            await ExpectProblemAsync(org.Outsider, s => s.Delete.Url($"/api/apps/{id}/files/{Guid.NewGuid()}"), 404);
        }

        // Non-owner member can read Org app, cannot manage it (403 fixed problem body).
        await ExpectProblemAsync(org.Member, s => s.Put.Json(new { name = "", scopeKind = "Org" }).ToUrl($"/api/apps/{orgAppId}"), 403);
        await ExpectProblemAsync(org.Member, s => s.Post.Json(new { version = 0 }).ToUrl($"/api/apps/{orgAppId}/rollback"), 403);
        await ExpectProblemAsync(org.Member, s => s.Delete.Url($"/api/apps/{orgAppId}"), 403);
    }
}
