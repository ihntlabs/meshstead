using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.SignalR;
using Npgsql;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// "Delete this room": who may, the erase of every chat and everything kept for the room, the room last, and the record that
/// holds no name. A delete is sent inside a tracked session, which waits until the erase and everything it sent have run (the
/// drain); what it scheduled is played when a test says the clock has moved on.
/// </summary>
[Collection("meshstead")]
public class RoomDeleteTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private const string RoomName = "room-name-marker";

    /// <summary>
    /// An org: an admin (in the room), another admin (in none), the room's owner, a member, an outsider; one agent that writes
    /// files. The room holds the owner, the member and the admin.
    /// </summary>
    private sealed record Org(Guid Id, Guid Admin, Guid OtherAdmin, Guid Owner, Guid Member, Guid Outsider, Guid Room, Guid Thread);

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var otherAdmin = (await f.AddPersonAsync(admin, "Other admin", OrgRole.Admin)).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin, provider: "fake", tools: CheckpointTestData.Tools);
        var room = await f.CreateSharedRoomAsync(owner, RoomName, [owner, member, admin], ["jules"]);
        var thread = await f.StartThreadAsync(owner, room, "Chat title marker-title");
        return new Org(await f.OrgOfAsync(admin), admin, otherAdmin, owner, member, outsider, room, thread);
    }

    private sealed record Answer(int Status, string Body, ITrackedSession Tracked)
    {
        public RoomDeletionView View => JsonSerializer.Deserialize<RoomDeletionView>(Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    /// <summary>DELETE as <paramref name="person"/>, then the drain: everything the delete set going has run.</summary>
    private async Task<Answer> DeleteAsync(Guid person, Guid room, ITrackedCondition? until = null)
    {
        IScenarioResult? result = null;
        var tracking = f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected();
        if (until is not null) tracking = tracking.WaitForCondition(until);
        var tracked = await tracking.ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            result = await f.Host.Scenario(s => { s.AsPerson(person); s.Delete.Url($"/api/rooms/{room}"); s.IgnoreStatusCode(); })));
        return new Answer(result!.Context.Response.StatusCode, await result.ReadAsTextAsync(), tracked);
    }

    /// <summary>Ends a tracked session at the first failed attempt that is set aside for a retry.</summary>
    private sealed class FirstRetry : ITrackedCondition
    {
        private volatile bool _seen;
        public void Record(EnvelopeRecord record) { if (record.MessageEventType == MessageEventType.Requeued) _seen = true; }
        public bool IsCompleted() => _seen;
    }

    /// <summary>
    /// For a request that should send no <see cref="DeleteRoom"/> to an erase that cannot finish: ends the tracked session as soon as the
    /// request is done if it sent none, and otherwise at the first failed attempt of what it sent. A request that wrongly sends one
    /// then fails on what it sent, not on a timeout waiting for a retry that is not played (<see cref="FirstRetry"/> alone would never
    /// end a session that sends nothing; a session with no condition waits for that retry). It sees only what is sent by the time
    /// the request has returned (the endpoint's outbox flush, inside its chain): a send made later, by some other handler, would end
    /// the session unnoticed, so these pins do not cover that.
    /// </summary>
    private sealed class FirstRetryIfSent : ITrackedCondition
    {
        private volatile bool _sent, _retried;
        public void Record(EnvelopeRecord record)
        {
            if (record.MessageEventType == MessageEventType.Sent && record.Envelope?.Message is DeleteRoom) _sent = true;
            if (record.MessageEventType == MessageEventType.Requeued) _retried = true;
        }
        public bool IsCompleted() => !_sent || _retried;
    }

    /// <summary>Ends a tracked session when the workspace's removal has failed once: the erase's last commit is behind it.</summary>
    private sealed class WorkspaceRemovalFailed : ITrackedCondition
    {
        private volatile bool _seen;
        public void Record(EnvelopeRecord record)
        {
            if (record.MessageEventType == MessageEventType.Requeued && record.Envelope?.Message is RemoveWorkspace) _seen = true;
        }
        public bool IsCompleted() => _seen;
    }

    /// <summary>
    /// How many <typeparamref name="T"/> a tracked session scheduled for later: each envelope once, however many records it has.
    /// A failed delivery's retry is not one (its record is made before it is rescheduled).
    /// </summary>
    private static int ScheduledCount<T>(ITrackedSession tracked) =>
        tracked.Scheduled.RecordsInOrder().Where(r => r.Message is T).Select(r => r.Envelope!.Id).Distinct().Count();

    /// <summary>
    /// <c>tracked.PlayScheduledMessagesAsync</c>, once every failed attempt the session set aside for a retry is really scheduled.
    /// Wolverine writes a retry's <c>Requeued</c> record first and only afterwards marks its envelope <c>Scheduled</c> (after two
    /// debug logs), and a tracked session that ends on that record (<see cref="FirstRetry"/>) can reach the play before the mark is
    /// made: the play then finds no scheduled message, or finds only the others and never replays the retry. The envelope in the
    /// record is the live one, so this waits, for a bound, until each reads <see cref="EnvelopeStatus.Scheduled"/>. It never waits
    /// for something that is not about to happen: a session with no <c>Requeued</c> record plays at once.
    /// </summary>
    private static async Task<ITrackedSession> PlayScheduledAsync(ITrackedSession tracked)
    {
        var bound = TimeSpan.FromSeconds(10);
        var deadline = DateTime.UtcNow + bound;
        string[] Unscheduled() => tracked.AllRecordsInOrder(MessageEventType.Requeued)
            .Where(r => r.Envelope is { Status: not EnvelopeStatus.Scheduled })
            .Select(r => $"{r.Envelope!.MessageType}#{r.Envelope.Id} is {r.Envelope.Status}")
            .Distinct().ToArray();
        for (var waiting = Unscheduled(); waiting.Length > 0; waiting = Unscheduled())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Waited {bound.TotalSeconds:0}s for every requeued envelope to read Scheduled before playing the scheduled messages; still not: {string.Join("; ", waiting)}");
            await Task.Delay(20);
        }
        return await tracked.PlayScheduledMessagesAsync(Wait);
    }

    private async Task<RoomDeletion?> DeletionAsync(Guid room)
    {
        await using var q = f.Query();
        return await q.LoadAsync<RoomDeletion>(room);
    }

    private async Task<ThreadDeletion?> ThreadDeletionAsync(Guid thread)
    {
        await using var q = f.Query();
        return await q.LoadAsync<ThreadDeletion>(thread);
    }

    private async Task<Room?> RoomAsync(Guid room)
    {
        await using var q = f.Query();
        return await q.LoadAsync<Room>(room);
    }

    private async Task<int> StatusAsync(Guid person, Action<Scenario> request)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); request(s); s.IgnoreStatusCode(); });
        return r.Context.Response.StatusCode;
    }

    private async Task<List<RoomAudit>> AuditAsync(Guid room)
    {
        await using var q = f.Query();
        return [.. await q.Query<RoomAudit>().Where(a => a.RoomId == room).ToListAsync()];
    }

    private async Task<List<ThreadDeletion>> ThreadDeletionsAsync(Guid room)
    {
        await using var q = f.Query();
        return [.. await q.Query<ThreadDeletion>().Where(d => d.RoomId == room).ToListAsync()];
    }

    public enum Who { Owner, NonMemberAdmin, MemberAdmin, Member, Outsider }

    [Theory]
    [InlineData(Who.Owner, 202)]
    [InlineData(Who.NonMemberAdmin, 202)]
    [InlineData(Who.MemberAdmin, 202)]
    [InlineData(Who.Member, 403)]
    [InlineData(Who.Outsider, 404)]
    public async Task only_the_owner_or_an_admin_deletes_a_room(Who who, int expect)
    {
        var org = await OrgAsync();
        await f.SeedMessageAsync(org.Thread, org.Owner, "hello");
        var caller = who switch
        {
            Who.Owner => org.Owner,
            Who.NonMemberAdmin => org.OtherAdmin,
            Who.MemberAdmin => org.Admin,
            Who.Member => org.Member,
            _ => org.Outsider,
        };

        var answer = await DeleteAsync(caller, org.Room);

        answer.Status.ShouldBe(expect);
        if (expect == 202)
        {
            answer.View.RoomId.ShouldBe(org.Room);
            (await DeletionAsync(org.Room)).ShouldNotBeNull().RequestedBy.ShouldBe(caller);
            (await RoomAsync(org.Room)).ShouldBeNull();
        }
        else
        {
            // Refused: nothing recorded, nothing closed, and the room still reads.
            (await DeletionAsync(org.Room)).ShouldBeNull();
            (await RoomAsync(org.Room)).ShouldNotBeNull().Gone.ShouldBeFalse();
            (await f.MessagesAsync(org.Owner, org.Thread)).Texts().ShouldBe(["hello"]);
            (await AuditAsync(org.Room)).ShouldNotContain(a => a.Kind == RoomEventKind.Deleted);
        }
    }

    [Fact]
    public async Task a_private_room_is_not_deleted_this_way()
    {
        var org = await OrgAsync();
        var mine = await f.PrivateRoomAsync(org.Owner);

        (await DeleteAsync(org.Owner, mine)).Status.ShouldBe(404);
        (await DeleteAsync(org.Admin, mine)).Status.ShouldBe(404);

        (await RoomAsync(mine)).ShouldNotBeNull();
        (await DeletionAsync(mine)).ShouldBeNull();
        // A room that is not there answers the same.
        (await DeleteAsync(org.Admin, Guid.NewGuid())).Status.ShouldBe(404);
    }

    /// <summary>What <see cref="FillAsync"/> made in one chat.</summary>
    private sealed record Filled(Guid Thread, Guid Turn, string FileId);

    /// <summary>
    /// A chat with one of everything: messages, a turn with a tool step and usage, a pending approval, a summary, a run with its
    /// reply, a spilled result, a shared file with its bytes, a hidden mark and a checkpoint (a real write through the tools
    /// module, in the workspace the audience's turn uses).
    /// </summary>
    private async Task<Filled> FillAsync(Guid thread, Guid speaker, Guid[] audience, string marker)
    {
        Guid org, room;
        await using (var q = f.Query())
        {
            var t = (await q.LoadAsync<ConversationThread>(thread))!;
            (org, room) = (t.OrgId, t.RoomId);
        }
        var scope = $"room:{room}";
        var turn = Guid.NewGuid();
        await f.WriteAsync(thread, speaker, audience, $"{marker}.txt", $"written {marker}", turn: turn, callId: "c3");

        var trigger = await f.SeedMessageAsync(thread, speaker, $"asked {marker}");
        await f.SeedMessageAsync(thread, speaker, $"again {marker}");
        var now = DateTimeOffset.UtcNow;
        var usage = new TokenUsage("fake", "m", 10, 5, null);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.Append(thread,
                new TurnStarted(turn, speaker, "jules", trigger, At: now, Audience: [.. audience]),
                new TurnStepDecided(turn, 1, trigger, "jules", $"step {marker}",
                    [new RequestedCall("c1", "write_file", "{}"), new RequestedCall("c2", "terminal", "{}")], usage, now),
                new ApprovalRequested(turn, 1, "c2", "jules", "terminal", "{}", speaker, scope, [.. audience], $"why {marker}",
                    now.AddHours(1), now),
                new ThreadCompacted(Guid.NewGuid(), thread, room, org, turn, "jules", [.. audience], 1, $"summary {marker}", usage, now));
            session.Store(new ToolRun
            {
                Id = ToolRun.IdFor(turn, "c1"), Tool = "write_file", StartedAt = now, FinishedAt = now,
                Reply = new ToolExecuted(thread, turn, 1, "c1", ToolOutcome.Succeeded, $"reply {marker}", scope, false),
            });
            session.Store(new HiddenThread { Id = HiddenThread.IdFor(speaker, thread), PersonId = speaker, ThreadId = thread, At = now });
            await session.SaveChangesAsync();
        }
        await f.SeedArtifactAsync(org, scope, $"spilled {marker}", id: ToolRun.IdFor(turn, "c1"));
        var file = await f.SeedFileAsync(thread, scope, SeedFile.Text($"file {marker}", $"notes {marker}.txt"));
        return new Filled(thread, turn, file);
    }

    /// <summary>How many rows of each document type the chat has.</summary>
    private async Task<Dictionary<string, int>> RowsAsync(Filled c)
    {
        var prefix = $"{c.Turn:N}:";
        await using var q = f.Query();
        return new()
        {
            [nameof(MessageRecord)] = await q.Query<MessageRecord>().CountAsync(m => m.ThreadId == c.Thread),
            [nameof(TurnRecord)] = await q.Query<TurnRecord>().CountAsync(t => t.ThreadId == c.Thread),
            [nameof(TurnStepRecord)] = await q.Query<TurnStepRecord>().CountAsync(s => s.ThreadId == c.Thread),
            [nameof(ThreadSummaryRecord)] = await q.Query<ThreadSummaryRecord>().CountAsync(s => s.ThreadId == c.Thread),
            [nameof(ChatArtifact)] = await q.Query<ChatArtifact>().CountAsync(a => a.ThreadId == c.Thread),
            [nameof(HiddenThread)] = await q.Query<HiddenThread>().CountAsync(h => h.ThreadId == c.Thread),
            [nameof(WorkspaceCheckpoint)] = await q.Query<WorkspaceCheckpoint>().CountAsync(w => w.ThreadId == c.Thread),
            [nameof(ToolRun)] = await q.Query<ToolRun>().CountAsync(r => r.Id.StartsWith(prefix)),
            [nameof(Artifact)] = await q.Query<Artifact>().CountAsync(a => a.Id.StartsWith(prefix)),
            [nameof(ConversationThread)] = await q.LoadAsync<ConversationThread>(c.Thread) is null ? 0 : 1,
            ["stream"] = await q.Events.FetchStreamStateAsync(c.Thread) is null ? 0 : 1,
        };
    }

    private string FolderOf(Guid thread) => Path.Combine(f.ArtifactsRoot, thread.ToString("N"));

    /// <summary>A standing rule of <paramref name="owner"/>'s for <paramref name="target"/>, as an "always allow" makes it.</summary>
    private async Task<Guid> RuleAsync(Guid org, Guid owner, string target, string key)
    {
        var id = StandingApprovals.IdFor(owner, "write_file", target, key);
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.StartStream<StandingApprovalRule>(id, new StandingApprovalCreated(id, org, owner, "write_file", target, key,
            "label", Guid.NewGuid(), Guid.NewGuid(), "c1", DateTimeOffset.UtcNow, Guid.NewGuid()));
        await session.SaveChangesAsync();
        return id;
    }

    private async Task NoticeAsync(Guid room, Guid actor)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Insert(new RoomNotice { Id = Guid.NewGuid(), RoomId = room, At = DateTimeOffset.UtcNow, Kind = RoomEventKind.OwnerChanged, Actor = actor });
        await session.SaveChangesAsync();
    }

    private async Task<bool> RuleExistsAsync(Guid rule)
    {
        await using var q = f.Query();
        var stream = await q.Events.FetchStreamStateAsync(rule);
        var snapshot = await q.LoadAsync<StandingApprovalRule>(rule);
        (stream is not null).ShouldBe(snapshot is not null, "a rule's stream and snapshot go together or stay together");
        return snapshot is not null;
    }

    [Fact]
    public async Task deleting_a_room_leaves_no_event_document_or_file_of_it()
    {
        var org = await OrgAsync();
        var audience = new[] { org.Owner, org.Member };
        var second = await f.StartThreadAsync(org.Member, org.Room, "Second");
        var third = await f.StartThreadAsync(org.Owner, org.Room, "Third");
        Filled[] chats =
        [
            await FillAsync(org.Thread, org.Owner, audience, "one"),
            await FillAsync(second, org.Owner, audience, "two"),
            await FillAsync(third, org.Member, audience, "three"),
        ];
        var scope = $"room:{org.Room}";
        var roomKey = CheckpointTestData.RoomKey(org.Room);
        await f.SeedListAsync(org.Id, scope, "Groceries list-marker", org.Owner, "milk");
        await f.SeedListAsync(org.Id, scope, "Chores", org.Member, "dishes");
        await NoticeAsync(org.Room, org.Owner);
        var roomRule = await RuleAsync(org.Id, org.Owner, scope, "room-key");
        var privateRule = await RuleAsync(org.Id, org.Owner, $"person:{org.Owner}", "private-key");

        // The room beside it, in every way the same, and the person's own things.
        var beside = await f.CreateSharedRoomAsync(org.Owner, "Beside", [org.Owner, org.Member], ["jules"]);
        var besideThread = await f.StartThreadAsync(org.Owner, beside);
        var kept = await FillAsync(besideThread, org.Owner, audience, "kept");
        var besideScope = $"room:{beside}";
        var besideKey = CheckpointTestData.RoomKey(beside);
        await f.SeedListAsync(org.Id, besideScope, "Beside list", org.Owner, "eggs");
        await f.SeedListAsync(org.Id, $"person:{org.Owner}", "Mine", org.Owner, "keys");
        await NoticeAsync(beside, org.Owner);
        var besideRule = await RuleAsync(org.Id, org.Owner, besideScope, "beside-key");

        // Before: every kind of row is there, in each chat.
        foreach (var chat in chats) (await RowsAsync(chat)).ShouldAllBe(r => r.Value > 0, "each chat to delete has every kind of row");
        await using (var q = f.Query())
        {
            (await q.Query<WorkspaceCheckpoint>().CountAsync(c => c.Workspace == roomKey)).ShouldBeGreaterThan(0);
            (await q.Query<SharedList>().CountAsync(l => l.Scope == scope)).ShouldBe(2);
            (await q.Query<RoomNotice>().CountAsync(n => n.RoomId == org.Room)).ShouldBe(1);
        }
        (await RuleExistsAsync(roomRule)).ShouldBeTrue();
        foreach (var chat in chats) Directory.Exists(FolderOf(chat.Thread)).ShouldBeTrue();
        // A checkpoint record whose chat is gone already: the last write of a tool call that was running when its chat was erased.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new WorkspaceCheckpoint
            {
                Id = "orphan", OrgId = org.Id, Workspace = roomKey, Scope = scope, ThreadId = Guid.NewGuid(), RoomId = org.Room,
                TurnId = Guid.NewGuid(), Speaker = org.Owner, Agent = "jules", CreatedAt = DateTimeOffset.UtcNow,
                LastChangedAt = DateTimeOffset.UtcNow,
            });
            await session.SaveChangesAsync();
        }
        var peopleBefore = await CountAsync<Person>();
        var agentsBefore = await CountAsync<AgentDefinition>();

        var answer = await DeleteAsync(org.Owner, org.Room);

        answer.Status.ShouldBe(202);
        (await RoomAsync(org.Room)).ShouldBeNull();
        foreach (var chat in chats)
        {
            (await RowsAsync(chat)).Where(r => r.Value != 0).ShouldBeEmpty();
            Directory.Exists(FolderOf(chat.Thread)).ShouldBeFalse();
        }
        await using (var q = f.Query())
        {
            (await q.Query<WorkspaceCheckpoint>().CountAsync(c => c.Workspace == roomKey || c.RoomId == org.Room)).ShouldBe(0);
            (await q.Query<SharedList>().CountAsync(l => l.Scope == scope)).ShouldBe(0);
            (await q.Query<RoomNotice>().CountAsync(n => n.RoomId == org.Room)).ShouldBe(0);
            (await q.Query<ConversationThread>().CountAsync(t => t.RoomId == org.Room)).ShouldBe(0);
            (await q.Events.FetchStreamStateAsync(roomRule)).ShouldBeNull();
            (await q.LoadAsync<StandingApprovalRule>(roomRule)).ShouldBeNull();
        }
        // Both the shared room workspace and legacy per-agent workspace are asked to go, once each (the second ask is the sweep's).
        f.Sandbox.DeletedWorkspaces.ShouldBe([roomKey, WorkspaceKey.ForRoom(org.Room, "jules")], ignoreOrder: true);
        // The closing step schedules the sweep and each workspace's second removal once; taking a chat schedules nothing
        // (each chat here was closed by this erase, with the room not yet complete).
        ScheduledCount<DeleteRoom>(answer.Tracked).ShouldBe(1);
        ScheduledCount<RemoveWorkspace>(answer.Tracked).ShouldBe(2);

        // What stays: the records of what was done, each person's other things, the people and the agents.
        var deletion = (await DeletionAsync(org.Room)).ShouldNotBeNull();
        deletion.CompletedAt.ShouldNotBeNull();
        (deletion.Chats, deletion.Lists, deletion.StandingApprovals).ShouldBe((3, 2, 1));
        (await ThreadDeletionsAsync(org.Room)).Select(d => d.Id).ShouldBe([org.Thread, second, third], ignoreOrder: true);
        (await ThreadDeletionsAsync(org.Room)).ShouldAllBe(d => d.CompletedAt != null && d.RequestedBy == org.Owner);
        (await AuditAsync(org.Room)).ShouldContain(a => a.Kind == RoomEventKind.Deleted && a.Actor == org.Owner);
        (await RuleExistsAsync(privateRule)).ShouldBeTrue("the person's other rule is theirs");
        (await CountAsync<Person>()).ShouldBe(peopleBefore);
        (await CountAsync<AgentDefinition>()).ShouldBe(agentsBefore);

        // Control: the room beside it has all of it.
        (await RoomAsync(beside)).ShouldNotBeNull();
        (await RowsAsync(kept)).Where(r => r.Value == 0).ShouldBeEmpty();
        Directory.Exists(FolderOf(kept.Thread)).ShouldBeTrue();
        await using (var q = f.Query())
        {
            (await q.Query<WorkspaceCheckpoint>().CountAsync(c => c.Workspace == besideKey)).ShouldBeGreaterThan(0);
            (await q.Query<SharedList>().CountAsync(l => l.Scope == besideScope)).ShouldBe(1);
            (await q.Query<SharedList>().CountAsync(l => l.Scope == $"person:{org.Owner}")).ShouldBe(1);
            (await q.Query<RoomNotice>().CountAsync(n => n.RoomId == beside)).ShouldBe(1);
        }
        (await RuleExistsAsync(besideRule)).ShouldBeTrue();
        (await f.MessagesAsync(org.Owner, besideThread)).Texts().ShouldContain("asked kept");
    }

    private async Task<int> CountAsync<T>() where T : notnull
    {
        await using var q = f.Query();
        return await q.Query<T>().CountAsync();
    }

    [Fact]
    public async Task a_room_delete_interrupted_half_way_finishes_when_run_again()
    {
        var org = await OrgAsync();
        var audience = new[] { org.Owner, org.Member };
        var second = await f.StartThreadAsync(org.Member, org.Room, "Second");
        var third = await f.StartThreadAsync(org.Owner, org.Room, "Third");
        Filled[] chats =
        [
            await FillAsync(org.Thread, org.Owner, audience, "one"),
            await FillAsync(second, org.Owner, audience, "two"),
            await FillAsync(third, org.Member, audience, "three"),
        ];
        var roomKey = CheckpointTestData.RoomKey(org.Room);
        // The second chat's erase commit is the one that fails, once.
        var seen = 0;
        f.CommitFailure.ArmCommit(u => u.DeletionsFor<MessageRecord>().Any() && Interlocked.Increment(ref seen) == 2);

        var answer = await DeleteAsync(org.Owner, org.Room, until: new FirstRetry());

        answer.Status.ShouldBe(202);
        f.CommitFailure.Fired.ShouldBe(1, "the second chat's erase commit was the one that failed");
        // The room is there still, so that a retry can find what is left; and it is gone to everyone meanwhile.
        (await RoomAsync(org.Room)).ShouldNotBeNull().Gone.ShouldBeTrue();
        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldBeNull();
        var states = new List<int>();
        foreach (var chat in chats) states.Add((await RowsAsync(chat))["stream"]);
        states.Count(s => s == 0).ShouldBe(1, "one chat is erased; the one whose erase failed, and the one not yet taken, are not");
        var records = await ThreadDeletionsAsync(org.Room);
        records.Count.ShouldBe(2);
        records.Count(r => r.CompletedAt is null).ShouldBe(1);
        await f.MessagesAsync(org.Owner, org.Thread, expect: 404);
        (await StatusAsync(org.Owner, s => s.Get.Url($"/api/rooms/{org.Room}/threads"))).ShouldBe(404);
        (await StatusAsync(org.Admin, s => s.Put.Json(new[] { org.Owner }).ToUrl($"/api/rooms/{org.Room}/people"))).ShouldBe(404);
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();

        // The retry, a minute later by the wall clock, is played: it takes up where the room was left.
        await PlayScheduledAsync(answer.Tracked);

        (await RoomAsync(org.Room)).ShouldBeNull();
        foreach (var chat in chats) (await RowsAsync(chat)).Where(r => r.Value != 0).ShouldBeEmpty();
        var completed = (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        f.Sandbox.DeletedWorkspaces.ShouldBe([roomKey, WorkspaceKey.ForRoom(org.Room, "jules")], ignoreOrder: true);
        (await ThreadDeletionsAsync(org.Room)).ShouldAllBe(d => d.CompletedAt != null);

        // Delivered once more, it finds the record complete and does nothing.
        await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(new DeleteRoom(org.Room));
        (await DeletionAsync(org.Room))!.CompletedAt.ShouldBe(completed);
        f.Sandbox.DeletedWorkspaces.ShouldBe([roomKey, WorkspaceKey.ForRoom(org.Room, "jules")], ignoreOrder: true);
    }

    [Fact]
    public async Task the_room_deletion_record_holds_no_name_title_or_text()
    {
        var org = await OrgAsync();
        await FillAsync(org.Thread, org.Owner, [org.Owner, org.Member], "marker-text");
        await f.SeedListAsync(org.Id, $"room:{org.Room}", "list-name-marker", org.Owner, "item");

        (await DeleteAsync(org.Owner, org.Room)).Status.ShouldBe(202);

        string deletion, audit;
        await using (var q = f.Query())
        {
            deletion = (await q.Json.FindByIdAsync<RoomDeletion>(org.Room)).ShouldNotBeNull();
            var deleted = (await AuditAsync(org.Room)).Single(a => a.Kind == RoomEventKind.Deleted);
            audit = (await q.Json.FindByIdAsync<RoomAudit>(deleted.Id)).ShouldNotBeNull();
        }
        foreach (var json in new[] { deletion, audit })
            foreach (var marker in new[] { RoomName, "marker-title", "list-name-marker", "marker-text" })
                json.ShouldNotContain(marker);
        // The record says who, when and how many, in ids.
        deletion.ShouldContain(org.Owner.ToString());
        (await DeletionAsync(org.Room))!.Chats.ShouldBe(1);
        (await DeletionAsync(org.Room))!.Lists.ShouldBe(1);
    }

    [Fact]
    public async Task posting_and_reading_answer_404_from_the_first_commit()
    {
        var org = await OrgAsync();
        // Control: before, all three work.
        (await StatusAsync(org.Owner, s => s.Get.Url($"/api/rooms/{org.Room}/threads"))).ShouldBe(200);
        (await StatusAsync(org.Owner, s => s.Post.Json(new { text = "hi" }).ToUrl($"/api/threads/{org.Thread}/messages"))).ShouldBeLessThan(300);
        (await StatusAsync(org.Admin, s => s.Put.Json(new[] { org.Owner, org.Member, org.Admin }).ToUrl($"/api/rooms/{org.Room}/people"))).ShouldBe(204);

        // The handler's first commit fails, so no handler has done anything yet: the first commit is all there is.
        f.CommitFailure.ArmDocuments<ThreadDeletion>();
        var answer = await DeleteAsync(org.Owner, org.Room, until: new FirstRetry());

        answer.Status.ShouldBe(202);
        f.CommitFailure.Fired.ShouldBe(1);
        (await RoomAsync(org.Room)).ShouldNotBeNull();
        (await ThreadDeletionsAsync(org.Room)).ShouldBeEmpty("no chat was touched: this is the state after the first commit alone");
        (await StatusAsync(org.Owner, s => s.Get.Url($"/api/rooms/{org.Room}/threads"))).ShouldBe(404);
        (await StatusAsync(org.Member, s => s.Get.Url($"/api/threads/{org.Thread}/messages"))).ShouldBe(404);
        (await StatusAsync(org.Member, s => s.Post.Json(new { text = "late" }).ToUrl($"/api/threads/{org.Thread}/messages"))).ShouldBe(404);
        (await StatusAsync(org.Owner, s => s.Post.Json(new { title = "late" }).ToUrl($"/api/rooms/{org.Room}/threads"))).ShouldBe(404);
        (await StatusAsync(org.Admin, s => s.Put.Json(new[] { org.Owner }).ToUrl($"/api/rooms/{org.Room}/people"))).ShouldBe(404);
        (await StatusAsync(org.Admin, s => s.Post.Url($"/api/rooms/{org.Room}/archive"))).ShouldBe(404);

        await PlayScheduledAsync(answer.Tracked);
        (await RoomAsync(org.Room)).ShouldBeNull();
    }

    /// <summary>
    /// The 202 a room delete answers is exactly these properties, in this order, and no other: a client reads them, and reading
    /// the body back into <see cref="RoomDeletionView"/> would not see one more.
    /// </summary>
    [Fact]
    public async Task a_room_delete_answers_its_json()
    {
        var org = await OrgAsync();

        var answer = await DeleteAsync(org.Owner, org.Room);

        answer.Status.ShouldBe(202);
        using var json = JsonDocument.Parse(answer.Body);
        json.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["roomId", "requestedAt", "completedAt"]);
        json.RootElement.GetProperty("roomId").GetGuid().ShouldBe(org.Room);
        json.RootElement.GetProperty("completedAt").GetRawText().ShouldBe("null", "answered at the commit, before the erase has run");
    }

    [Fact]
    public async Task a_room_delete_asked_for_again_while_its_erase_is_unfinished_sends_the_erase_again()
    {
        var org = await OrgAsync();
        f.CommitFailure.ArmDocuments<ThreadDeletion>();
        var first = await DeleteAsync(org.Owner, org.Room, until: new FirstRetry());
        first.Status.ShouldBe(202);
        // The erase failed and its retries are not played: the record is left incomplete, as if they had run out.
        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldBeNull();
        (await RoomAsync(org.Room)).ShouldNotBeNull();
        // Asked again once the erase's retries have had their time: inside it, nothing is sent again.
        f.Clock.Advance(PastTheBudget);

        var again = await DeleteAsync(org.Owner, org.Room);

        again.Status.ShouldBe(202);
        again.View.CompletedAt.ShouldBeNull("the answer is the record as it stood");
        again.View.RequestedAt.ShouldBe(first.View.RequestedAt);
        again.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldNotBeEmpty();
        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull("the erase it sent has run");
        (await RoomAsync(org.Room)).ShouldBeNull();
        await using var q = f.Query();
        (await q.Events.FetchStreamStateAsync(org.Thread)).ShouldBeNull();
    }

    [Fact]
    public async Task a_room_delete_asked_for_again_after_its_erase_finished_sends_nothing()
    {
        var org = await OrgAsync();
        (await DeleteAsync(org.Owner, org.Room)).Status.ShouldBe(202);
        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        // Past the budget, where an unfinished erase would be sent again: inside it nothing would be, finished or not.
        f.Clock.Advance(PastTheBudget);

        var again = await DeleteAsync(org.Owner, org.Room);
        var byAdmin = await DeleteAsync(org.OtherAdmin, org.Room);

        again.Status.ShouldBe(202);
        again.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty();
        byAdmin.Status.ShouldBe(202);
        byAdmin.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_room_delete_asked_for_again_whose_commit_loses_answers_as_the_record_and_sends_nothing()
    {
        var org = await OrgAsync();
        f.CommitFailure.ArmDocuments<ThreadDeletion>();
        var first = await DeleteAsync(org.Owner, org.Room, until: new FirstRetry());
        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldBeNull();
        f.Clock.Advance(PastTheBudget);

        // The second ask stages only the erase it sends again, and when it sent it. Its commit is refused as a lost race, which the asked-again branch
        // answers as the first branch does: from the record, with what it published dropped.
        // A commit that changes no room and no chat's record: the erase's own commits do, so only the endpoint's can match.
        f.CommitFailure.ArmCommit(u => !u.AllChangedFor<Room>().Any() && !u.AllChangedFor<ThreadDeletion>().Any());
        var again = await DeleteAsync(org.Owner, org.Room);

        f.CommitFailure.Fired.ShouldBe(1, "the asked-again commit was the one that lost");
        again.Status.ShouldBe(202);
        again.View.RequestedAt.ShouldBe(first.View.RequestedAt);
        again.View.CompletedAt.ShouldBeNull("the answer is the record as it stood");
        again.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty("the lost commit stored no erase, so none goes out");
        var record = (await DeletionAsync(org.Room)).ShouldNotBeNull();
        record.CompletedAt.ShouldBeNull();
        record.ResentAt.ShouldBeNull("the lost commit stored no re-send either");
    }

    [Fact]
    public async Task someone_who_may_not_hear_the_room_answer_does_not_start_an_unfinished_erase_again()
    {
        var org = await OrgAsync();
        f.CommitFailure.ArmDocuments<ThreadDeletion>();
        await DeleteAsync(org.Owner, org.Room, until: new FirstRetry());
        // Past the budget, where the asker would send it again: inside it nobody would.
        f.Clock.Advance(PastTheBudget);

        var other = await DeleteAsync(org.Member, org.Room);

        other.Status.ShouldBe(404);
        other.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty();
        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldBeNull();
    }

    /// <summary>Just past the erase's retry budget: a delete asked for again this much later may send the erase again.</summary>
    private static readonly TimeSpan PastTheBudget = DeletionAnswer.ResendAfter + TimeSpan.FromSeconds(1);

    /// <summary>
    /// A room with no chat whose erase never finishes: every commit that would complete its record is refused (a store write that
    /// fails, not a lost race), so each delivery fails at its last step and is set aside for a retry that is not played. The
    /// record stays unfinished, and every <see cref="DeleteRoom"/> sent is one a delete sent.
    /// </summary>
    private async Task<(Org Org, Guid Room, Answer First)> StuckRoomAsync()
    {
        var org = await OrgAsync();
        var room = await f.CreateSharedRoomAsync(org.Owner, "Stuck", [org.Owner, org.Member], ["jules"]);
        f.CommitFailure.ArmUpdate(o => o is RoomDeletion { CompletedAt: not null });
        var first = await DeleteAsync(org.Owner, room, until: new FirstRetry());
        first.Status.ShouldBe(202);
        first.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldHaveSingleItem("the delete's own: its erase failed before it sent anything");
        var record = (await DeletionAsync(room)).ShouldNotBeNull();
        record.CompletedAt.ShouldBeNull();
        record.ResentAt.ShouldBeNull();
        return (org, room, first);
    }

    /// <summary>
    /// Inside the budget the erase it sent still has retries to run, so a delete asked for again answers as the record stands and
    /// sends nothing: just after the first ask, and a minute before the budget ends.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(24 * 60 + 10)]
    public async Task a_repeated_delete_inside_the_retry_window_sends_nothing_again(int minutesLater)
    {
        var (org, room, first) = await StuckRoomAsync();
        f.Clock.Advance(TimeSpan.FromMinutes(minutesLater));

        var again = await DeleteAsync(org.Owner, room);
        var byAdmin = await DeleteAsync(org.OtherAdmin, room);

        foreach (var answer in new[] { again, byAdmin })
        {
            answer.Status.ShouldBe(202);
            answer.View.ShouldBe(first.View, "the record as it stands");
            answer.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty();
        }
        (await DeletionAsync(room)).ShouldNotBeNull().ResentAt.ShouldBeNull("nothing was sent again");
    }

    [Fact]
    public async Task a_repeated_delete_after_the_window_sends_once_and_records_when()
    {
        var (org, room, first) = await StuckRoomAsync();
        f.Clock.Advance(PastTheBudget);

        var before = f.Clock.GetUtcNow();
        var again = await DeleteAsync(org.Owner, room, until: new FirstRetry());
        var after = f.Clock.GetUtcNow();

        again.Status.ShouldBe(202);
        again.View.ShouldBe(first.View, "the record as it stood");
        again.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldHaveSingleItem().RoomId.ShouldBe(room);
        var resent = (await DeletionAsync(room)).ShouldNotBeNull().ResentAt.ShouldNotBeNull("stored with the erase it sent");
        resent.ShouldBeInRange(before, after);

        // Asked again at once, by an admin who may hear it: the budget now runs from that re-send, so nothing more goes out.
        var soon = await DeleteAsync(org.OtherAdmin, room, until: new FirstRetryIfSent());
        soon.Status.ShouldBe(202);
        soon.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty();
        (await DeletionAsync(room)).ShouldNotBeNull().ResentAt.ShouldBe(resent);

        // Once that budget has passed too, it is sent again: a rate limit, not a cap.
        f.Clock.Advance(PastTheBudget);
        var later = await DeleteAsync(org.Owner, room, until: new FirstRetry());
        later.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldHaveSingleItem();
        (await DeletionAsync(room)).ShouldNotBeNull().ResentAt.ShouldNotBeNull().ShouldBeGreaterThan(resent + DeletionAnswer.ResendAfter);
    }

    [Fact]
    public async Task two_repeated_room_deletes_at_once_send_one_erase_and_both_answer_202()
    {
        var (org, room, first) = await StuckRoomAsync();
        f.Clock.Advance(PastTheBudget);

        // The first re-send has read the record and staged the erase and when it sent it, and is held at its commit.
        var held = f.CommitFailure.HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any(d => d.ResentAt != null));
        var firstAgain = PlainDeleteAsync(org.Owner, room);
        await held.Reached;

        // A second, past the same budget, reads the same record and commits its re-send.
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var secondAt = f.Clock.GetUtcNow();
        var second = await DeleteAsync(org.OtherAdmin, room, until: new FirstRetry());
        second.Status.ShouldBe(202);
        second.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldHaveSingleItem("the second's commit sent the erase");

        // The first goes on from a record that is out of date: its commit loses, and it answers as the record now reads.
        (int Status, RoomDeletionView? View) lost = default;
        var tracked = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().WaitForCondition(new FirstRetryIfSent())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                held.Release();
                lost = await firstAgain;
            }));

        lost.Status.ShouldBe(202, "the re-send that lost answers as the record reads, not 409");
        lost.View.ShouldBe(first.View);
        tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty("the loser's erase was never stored");
        (await DeletionAsync(room)).ShouldNotBeNull().ResentAt.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(secondAt, "the second's");
    }

    [Fact]
    public async Task a_repeated_delete_whose_erase_completes_meanwhile_answers_as_the_record_now_reads_and_sends_nothing()
    {
        var org = await OrgAsync();
        var room = await f.CreateSharedRoomAsync(org.Owner, "Emptied", [org.Owner, org.Member], ["jules"]);
        // The erase's last step (the commit that deletes the room) fails once, and its retry is not played.
        f.CommitFailure.ArmDeletions<Room>();
        var first = await DeleteAsync(org.Owner, room, until: new FirstRetry());
        (await DeletionAsync(room)).ShouldNotBeNull().CompletedAt.ShouldBeNull();
        f.Clock.Advance(PastTheBudget);

        var held = f.CommitFailure.HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any(d => d.ResentAt != null));
        var again = PlainDeleteAsync(org.Owner, room);
        await held.Reached;

        // The erase is delivered meanwhile (its own retry, say) and completes the record.
        await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(new DeleteRoom(room));
        var completed = (await DeletionAsync(room)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();

        (int Status, RoomDeletionView? View) lost = default;
        var tracked = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async _ =>
            {
                held.Release();
                lost = await again;
            }));

        lost.Status.ShouldBe(202, "the re-send that lost to the erase answers as the record reads, not 409");
        lost.View.ShouldBe(new RoomDeletionView(room, first.View.RequestedAt, completed), "finished");
        tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty("the loser's erase was never stored");
        var record = (await DeletionAsync(room)).ShouldNotBeNull();
        record.CompletedAt.ShouldBe(completed);
        record.ResentAt.ShouldBeNull("the lost commit wrote nothing over the finished record");
    }

    /// <summary>
    /// A record stored before <see cref="RoomDeletion.ResentAt"/> existed has no such field at all. It loads, reads null, and its
    /// budget runs from the first ask: past it, the erase is sent again and the time stored on that same record.
    /// </summary>
    [Fact]
    public async Task a_record_stored_before_it_had_a_resent_time_reads_and_is_sent_again_after_the_budget()
    {
        var (org, room, _) = await StuckRoomAsync();
        var table = $"{f.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_roomdeletion";
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.QueueSqlCommand($"update {table} set data = data - 'resentAt' - 'ResentAt' where id = ?", room);
            await s.SaveChangesAsync();
        }
        await using (var q = f.Query())
            (await q.QueryAsync<string>($"select data::text from {table} where id = ?", room)).Single().ShouldNotContain("resent", Case.Insensitive);
        (await DeletionAsync(room)).ShouldNotBeNull().ResentAt.ShouldBeNull();
        f.Clock.Advance(PastTheBudget);

        var again = await DeleteAsync(org.Owner, room, until: new FirstRetry());

        again.Status.ShouldBe(202);
        again.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldHaveSingleItem();
        (await DeletionAsync(room)).ShouldNotBeNull().ResentAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task an_archived_room_can_be_deleted_directly()
    {
        var org = await OrgAsync();
        await f.SeedMessageAsync(org.Thread, org.Owner, "hello");
        (await StatusAsync(org.Owner, s => s.Post.Url($"/api/rooms/{org.Room}/archive"))).ShouldBe(204);
        (await RoomAsync(org.Room)).ShouldNotBeNull().Archived.ShouldBeTrue();

        var answer = await DeleteAsync(org.Owner, org.Room);

        answer.Status.ShouldBe(202);
        (await RoomAsync(org.Room)).ShouldBeNull();
        await using var q = f.Query();
        (await q.Events.FetchStreamStateAsync(org.Thread)).ShouldBeNull();
        (await q.Query<MessageRecord>().CountAsync(m => m.ThreadId == org.Thread)).ShouldBe(0);
    }

    [Fact]
    public async Task deleting_a_room_twice_answers_the_same_and_records_once()
    {
        var org = await OrgAsync();

        var first = await DeleteAsync(org.Owner, org.Room);
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        var second = await DeleteAsync(org.Owner, org.Room);

        first.Status.ShouldBe(202);
        second.Status.ShouldBe(202);
        second.View.RequestedAt.ShouldBe(first.View.RequestedAt);
        second.View.CompletedAt.ShouldNotBeNull();
        // An admin of the org is answered the same; anyone else learns nothing, though they were in the room.
        var admin = await DeleteAsync(org.OtherAdmin, org.Room);
        admin.Status.ShouldBe(202);
        admin.View.RequestedAt.ShouldBe(first.View.RequestedAt);
        (await DeleteAsync(org.Member, org.Room)).Status.ShouldBe(404);
        (await DeleteAsync(org.Outsider, org.Room)).Status.ShouldBe(404);
        await using var q = f.Query();
        (await q.Query<RoomDeletion>().CountAsync()).ShouldBe(1);
        (await AuditAsync(org.Room)).Count(a => a.Kind == RoomEventKind.Deleted).ShouldBe(1);
    }

    /// <summary>Whether some connection is waiting on a lock in a statement that names <paramref name="table"/>.</summary>
    private async Task<bool> WaitingOnAsync(string table)
    {
        await using var q = f.Query();
        var waiting = await q.QueryAsync<int>(
            "select count(*)::int from pg_stat_activity where datname = current_database() and pid <> pg_backend_pid() "
            + "and wait_event_type = 'Lock' and query ilike '%' || ? || '%'", table);
        return waiting.Single() > 0;
    }

    private async Task WaitUntilWaitingOnAsync(string table, string never)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!await WaitingOnAsync(table))
        {
            DateTime.UtcNow.ShouldBeLessThan(until, never);
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// A connection holding <paramref name="table"/> until the transaction ends: against writes only (reads still work) or, with
    /// <paramref name="reads"/>, against reads too.
    /// </summary>
    private async Task<NpgsqlTransaction> HoldAsync(NpgsqlConnection connection, string table, bool reads = false)
    {
        await connection.OpenAsync();
        var hold = await connection.BeginTransactionAsync();
        var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;
        await using var command = new NpgsqlCommand($"lock table \"{schema}\".{table} in {(reads ? "access exclusive" : "share")} mode", connection, hold);
        await command.ExecuteNonQueryAsync();
        return hold;
    }

    [Fact]
    public async Task a_chat_started_as_the_room_is_deleted_goes_with_it()
    {
        // A room with no chat: the first look for one finds none, and the erase goes on to its last step. The standing rules
        // are read in that step (before the second look), so holding their table holds the step there, with the first look done.
        var org = await OrgAsync();
        var emptied = await f.CreateSharedRoomAsync(org.Owner, "Empty", [org.Owner, org.Member], ["jules"]);
        var straggler = Guid.NewGuid();

        await using var blocker = new NpgsqlConnection(f.ConnectionString);
        await using var hold = await HoldAsync(blocker, "mt_doc_standingapprovalrule", reads: true);

        Task<Answer> pending;
        try
        {
            pending = DeleteAsync(org.Owner, emptied);
            await WaitUntilWaitingOnAsync("mt_doc_standingapprovalrule", "the erase never reached its last step");

            // A chat started on a read of the room from before the delete committed lands now, as the step waits.
            await using var session = f.Host.DocumentStore().LightweightSession();
            session.Events.StartStream<ConversationThread>(straggler, new ThreadStarted(straggler, emptied, org.Id, "Late", org.Owner));
            await session.SaveChangesAsync();
        }
        finally
        {
            await hold.CommitAsync();
        }
        var answer = await pending;

        answer.Status.ShouldBe(202);
        await using var q = f.Query();
        (await q.Events.FetchStreamStateAsync(straggler)).ShouldBeNull();
        (await q.LoadAsync<ConversationThread>(straggler)).ShouldBeNull();
        (await q.LoadAsync<Room>(emptied)).ShouldBeNull();
        (await q.LoadAsync<ThreadDeletion>(straggler)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        (await q.LoadAsync<RoomDeletion>(emptied)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task a_chat_that_slips_in_after_the_room_is_gone_is_erased_by_the_sweep()
    {
        var org = await OrgAsync();
        var answer = await DeleteAsync(org.Owner, org.Room);
        answer.Status.ShouldBe(202);
        (await RoomAsync(org.Room)).ShouldBeNull();

        // A chat started on a read of the room from before it went commits after the erase has finished.
        var straggler = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.StartStream<ConversationThread>(straggler, new ThreadStarted(straggler, org.Room, org.Id, "Late", org.Owner));
            await session.SaveChangesAsync();
        }

        // Twelve minutes on.
        var sweep = await PlayScheduledAsync(answer.Tracked);

        await using var q = f.Query();
        (await q.Events.FetchStreamStateAsync(straggler)).ShouldBeNull();
        (await q.LoadAsync<ConversationThread>(straggler)).ShouldBeNull();
        (await q.LoadAsync<ThreadDeletion>(straggler)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        // The sweep that took a late chat looks again later, once: that chat's erase does not come back to a room that is gone.
        sweep.Sent.MessagesOf<DeleteThread>().ShouldHaveSingleItem().ThreadId.ShouldBe(straggler);
        ScheduledCount<DeleteRoom>(sweep).ShouldBe(1);
    }

    /// <summary>
    /// The sweep's step that takes a late chat returns the chat's <see cref="DeleteThread"/> and the next sweep. When its commit
    /// fails, neither goes out (both were in that commit's outbox), the chat is left as it was, and tried again it takes the chat.
    /// </summary>
    [Fact]
    public async Task a_failed_sweep_commit_sends_nothing_and_takes_the_late_chat_when_tried_again()
    {
        var org = await OrgAsync();
        (await DeleteAsync(org.Owner, org.Room)).Status.ShouldBe(202);
        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        var straggler = Guid.NewGuid();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.StartStream<ConversationThread>(straggler, new ThreadStarted(straggler, org.Room, org.Id, "Late", org.Owner));
            await session.SaveChangesAsync();
        }
        // The commit that closes the late chat and stores its record is the one that fails, once.
        f.CommitFailure.ArmDocuments<ThreadDeletion>();

        var failed = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().WaitForCondition(new FirstRetry())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.SendAsync(new DeleteRoom(org.Room)).AsTask()));

        f.CommitFailure.Fired.ShouldBe(1, "the sweep's commit was the one that failed");
        f.Logs.Entries.ShouldContain(e => e.Contains($"Erasing deleted room {org.Room} failed on attempt 1"));
        failed.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty("the chat's erase was in the failed commit's outbox");
        ScheduledCount<DeleteRoom>(failed).ShouldBe(0, "so was the next sweep");
        (await ThreadDeletionAsync(straggler)).ShouldBeNull();

        // Control: tried again, it takes the chat, and looks again later once.
        var retried = await PlayScheduledAsync(failed);
        retried.Sent.MessagesOf<DeleteThread>().ShouldHaveSingleItem().ThreadId.ShouldBe(straggler);
        ScheduledCount<DeleteRoom>(retried).ShouldBe(1);
        await using var q = f.Query();
        (await q.Events.FetchStreamStateAsync(straggler)).ShouldBeNull();
        (await q.LoadAsync<ThreadDeletion>(straggler)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task a_chat_deleted_on_its_own_just_before_goes_with_the_room()
    {
        var org = await OrgAsync();
        var audience = new[] { org.Owner, org.Member };
        var second = await f.StartThreadAsync(org.Member, org.Room, "Second");
        await FillAsync(org.Thread, org.Owner, audience, "one");
        await FillAsync(second, org.Owner, audience, "two");

        // The member deletes their chat, and its erase fails, to be tried again in a minute: closed, not erased.
        f.CommitFailure.ArmDeletions<MessageRecord>();
        IScenarioResult? deleted = null;
        var chat = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().WaitForCondition(new FirstRetry())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
                deleted = await f.Host.Scenario(s => { s.AsPerson(org.Member); s.Delete.Url($"/api/threads/{second}"); s.StatusCodeShouldBe(202); })));
        f.CommitFailure.Fired.ShouldBe(1);
        (await ThreadDeletionsAsync(org.Room)).ShouldHaveSingleItem().CompletedAt.ShouldBeNull();

        var answer = await DeleteAsync(org.Owner, org.Room);

        answer.Status.ShouldBe(202);
        (await RoomAsync(org.Room)).ShouldBeNull();
        // Twice, once each: taking the chat that was closed already (its erase may finish with the room not yet marked), and
        // the closing step's sweep. Taking the chat this erase closed schedules nothing.
        ScheduledCount<DeleteRoom>(answer.Tracked).ShouldBe(2);
        var records = await ThreadDeletionsAsync(org.Room);
        records.Select(r => r.Id).ShouldBe([org.Thread, second], ignoreOrder: true);
        records.ShouldAllBe(r => r.CompletedAt != null);
        records.Single(r => r.Id == second).RequestedBy.ShouldBe(org.Member, "the chat's own delete keeps its record");
        records.Single(r => r.Id == org.Thread).RequestedBy.ShouldBe(org.Owner);
        await using var q = f.Query();
        (await q.Events.FetchStreamStateAsync(second)).ShouldBeNull();

        // The chat's own retry, played later, finds nothing to do.
        await PlayScheduledAsync(chat);
        (await ThreadDeletionsAsync(org.Room)).ShouldAllBe(r => r.CompletedAt != null);
    }

    /// <summary>
    /// The erase takes a chat's lock before it reads the chat's record. The chat's own delete holds that lock while it closes the
    /// chat and inserts its record; the erase waits, and once the delete commits it finds that record and keeps it. An erase that
    /// read the record before the lock would find none, and its store would write over the chat's own.
    /// </summary>
    [Fact]
    public async Task a_chat_deleted_on_its_own_while_the_erase_waits_for_its_lock_keeps_its_own_record()
    {
        var org = await OrgAsync();
        await using var holder = f.Host.DocumentStore().LightweightSession();
        var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(org.Thread);

        var tracked = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                (await PlainDeleteAsync(org.Owner, org.Room)).Status.ShouldBe(202);
                await WaitUntilWaitingOnAsync("mt_streams", "the erase never waited for the chat's lock");

                // The chat's own delete, as it commits under the lock: the chat closed and its record, unfinished.
                ThreadCloser.Close(stream, org.Member, f.Clock.GetUtcNow()).ShouldBeTrue();
                holder.Insert(new ThreadDeletion
                {
                    Id = org.Thread, OrgId = org.Id, RoomId = org.Room, RequestedBy = org.Member, RequestedAt = f.Clock.GetUtcNow(),
                });
                await holder.SaveChangesAsync();
            }));

        (await RoomAsync(org.Room)).ShouldBeNull();
        var record = (await ThreadDeletionAsync(org.Thread)).ShouldNotBeNull();
        record.RequestedBy.ShouldBe(org.Member, "the chat's own delete keeps its record");
        record.CompletedAt.ShouldNotBeNull();
        tracked.Sent.MessagesOf<DeleteThread>().ShouldAllBe(d => d.ThreadId == org.Thread);
    }

    /// <summary>
    /// Ends a tracked session when a <see cref="DeleteThread"/> has been handled and every <see cref="DeleteRoom"/> sent so far has
    /// been handled too: an erase that told the room would have sent one before it finished, so nothing it sent is still on its way.
    /// </summary>
    private sealed class EraseOver : ITrackedCondition
    {
        private readonly Lock _lock = new();
        private readonly HashSet<Guid> _sent = [], _handled = [];
        private bool _erased;
        public void Record(EnvelopeRecord record)
        {
            lock (_lock)
            {
                if (record.Envelope?.Message is DeleteThread && record.MessageEventType == MessageEventType.ExecutionFinished) _erased = true;
                if (record.Envelope is { Message: DeleteRoom } room)
                {
                    if (record.MessageEventType == MessageEventType.Sent && !record.WasScheduled) _sent.Add(room.Id);
                    if (record.MessageEventType == MessageEventType.ExecutionFinished) _handled.Add(room.Id);
                }
            }
        }
        public bool IsCompleted() { lock (_lock) return _erased && _sent.IsSubsetOf(_handled); }
    }

    /// <summary>Ends a tracked session when a <see cref="DeleteRoom"/> has been handled.</summary>
    private sealed class DeleteRoomHandled : ITrackedCondition
    {
        private volatile bool _seen;
        public void Record(EnvelopeRecord record)
        {
            if (record.MessageEventType == MessageEventType.ExecutionFinished && record.Envelope?.Message is DeleteRoom) _seen = true;
        }
        public bool IsCompleted() => _seen;
    }

    [Fact]
    public async Task a_chat_whose_own_erase_finishes_just_after_the_room_is_marked_does_not_stall_the_room()
    {
        var org = await OrgAsync();
        await FillAsync(org.Thread, org.Owner, [org.Owner, org.Member], "one");

        // The owner deletes the chat; its erase has read the room (not yet marked) and is held at its last commit, the one that
        // completes the record.
        var held = f.CommitFailure.HoldNextCommit(u => u.AllChangedFor<ThreadDeletion>().Any(d => d.CompletedAt != null));
        (await StatusAsync(org.Owner, s => s.Delete.Url($"/api/threads/{org.Thread}"))).ShouldBe(202);
        await held.Reached;

        // The room is marked and its erase finds the chat closed, its own erase unfinished. That erase will not tell the room.
        var tracked = (await DeleteAsync(org.Owner, org.Room, until: new DeleteRoomHandled())).Tracked;

        // The erase is let go inside a session that ends when the erase is over: it has run to the end, and any DeleteRoom it
        // sent has been handled. "Nothing but the sweep finishes the room" is read after that, not after a guess at how long it takes.
        // (A session of its own, started now: the erase was sent before it, so it sees the end of it but not its start.)
        await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().WaitForCondition(new EraseOver())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => { held.Release(); return Task.CompletedTask; }));
        (await ThreadDeletionAsync(org.Thread)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull("the chat's erase finished");
        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldBeNull("nothing but the sweep is left to finish the room");
        (await RoomAsync(org.Room)).ShouldNotBeNull();

        // Twelve minutes on: the sweep finishes it.
        await PlayScheduledAsync(tracked);

        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        (await RoomAsync(org.Room)).ShouldBeNull();
    }

    /// <summary>DELETE as <paramref name="person"/> with nothing tracked: for a test that runs another tracked call meanwhile.</summary>
    private async Task<(int Status, RoomDeletionView? View)> PlainDeleteAsync(Guid person, Guid room)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Delete.Url($"/api/rooms/{room}"); s.IgnoreStatusCode(); });
        var status = r.Context.Response.StatusCode;
        return (status, status == 202
            ? JsonSerializer.Deserialize<RoomDeletionView>(await r.ReadAsTextAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            : null);
    }

    [Fact]
    public async Task two_closing_steps_at_once_leave_the_record_as_the_first_to_commit_wrote_it()
    {
        var org = await OrgAsync();
        var emptied = await f.CreateSharedRoomAsync(org.Owner, "Empty", [org.Owner, org.Member], ["jules"]);
        await f.SeedListAsync(org.Id, $"room:{emptied}", "Groceries", org.Owner, "milk");
        var roomKey = CheckpointTestData.RoomKey(emptied);

        // One closing step has read the record and what it counts, and is held at its commit.
        var held = f.CommitFailure.HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any(d => d.CompletedAt != null));
        (await PlainDeleteAsync(org.Owner, emptied)).Status.ShouldBe(202);
        await held.Reached;

        // The other runs whole, and completes the room.
        await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(new DeleteRoom(emptied));
        var completed = (await DeletionAsync(emptied)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        f.Clock.Advance(TimeSpan.FromMinutes(5));

        // The first goes on from a record that is out of date: its commit is refused, whole, and it is tried again later.
        held.Release();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!f.Logs.Entries.Any(e => e.Contains($"Erasing deleted room {emptied} failed on attempt 1")))
        {
            DateTime.UtcNow.ShouldBeLessThan(until, "the held commit was not refused: it wrote over the record");
            await Task.Delay(50);
        }

        var record = (await DeletionAsync(emptied)).ShouldNotBeNull();
        record.CompletedAt.ShouldBe(completed);
        (record.Chats, record.Lists, record.StandingApprovals).ShouldBe((0, 1, 0));
        f.Sandbox.DeletedWorkspaces.ShouldBe([roomKey, WorkspaceKey.ForRoom(emptied, "jules")], ignoreOrder: true, "the refused commit sent nothing");
    }

    /// <summary>
    /// A delete asked for again commits its re-send (<see cref="RoomDeletion.ResentAt"/>) while the erase's closing step, which
    /// read the record before it, is held at its commit. The step stores the record in the session that read it, so the store
    /// is version-checked: its whole commit loses, writes nothing over the re-send and sends nothing, and the record is
    /// completed once, by a later delivery.
    /// </summary>
    [Fact]
    public async Task a_closing_step_held_while_a_repeated_delete_commits_loses_whole_and_the_record_completes_once()
    {
        var org = await OrgAsync();
        var emptied = await f.CreateSharedRoomAsync(org.Owner, "Empty", [org.Owner, org.Member], ["jules"]);
        await f.SeedListAsync(org.Id, $"room:{emptied}", "Groceries", org.Owner, "milk");
        var roomKey = CheckpointTestData.RoomKey(emptied);

        // The erase's closing step has read the record and what it counts, and is held at its commit.
        var held = f.CommitFailure.HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any(d => d.CompletedAt != null));
        (await PlainDeleteAsync(org.Owner, emptied)).Status.ShouldBe(202);
        await held.Reached;

        // Past the budget the delete is asked for again, and its re-send commits. The erase it sends fails at its own closing
        // step (a refused write, armed after the held commit had started, so not its), leaving the re-send as the only change.
        f.Clock.Advance(PastTheBudget);
        f.CommitFailure.ArmUpdate(o => o is RoomDeletion { CompletedAt: not null });
        var again = await DeleteAsync(org.Owner, emptied, until: new FirstRetry());
        again.Status.ShouldBe(202);
        again.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldHaveSingleItem();
        var resent = (await DeletionAsync(emptied)).ShouldNotBeNull().ResentAt.ShouldNotBeNull();

        // The held step goes on, from a record that is out of date.
        var lost = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().WaitForCondition(new DeleteRoomHandled())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
            {
                held.Release();
                return Task.CompletedTask;
            }));

        var record = (await DeletionAsync(emptied)).ShouldNotBeNull();
        record.ResentAt.ShouldBe(resent, "the lost commit wrote nothing over the re-send");
        record.CompletedAt.ShouldBeNull();
        (record.Lists, record.StandingApprovals).ShouldBe((0, 0));
        (await RoomAsync(emptied)).ShouldNotBeNull("the lost commit deleted nothing");
        f.Logs.Entries.ShouldContain(e => e.Contains($"Erasing deleted room {emptied} failed on attempt 1: ") && e.Contains("ConcurrencyException"));
        lost.Sent.MessagesOf<RemoveWorkspace>().ShouldBeEmpty("the lost commit's messages were in its outbox");
        ScheduledCount<RemoveWorkspace>(lost).ShouldBe(0);
        ScheduledCount<DeleteRoom>(lost).ShouldBe(0);
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();

        // Completed once: the next delivery finishes it, keeping the re-send's time; one more finds it complete.
        f.CommitFailure.Disarm();
        await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(new DeleteRoom(emptied));
        record = (await DeletionAsync(emptied)).ShouldNotBeNull();
        var completed = record.CompletedAt.ShouldNotBeNull();
        record.ResentAt.ShouldBe(resent);
        (record.Lists, record.StandingApprovals).ShouldBe((1, 0));
        (await RoomAsync(emptied)).ShouldBeNull();
        await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(new DeleteRoom(emptied));
        (await DeletionAsync(emptied)).ShouldNotBeNull().CompletedAt.ShouldBe(completed);
        f.Sandbox.DeletedWorkspaces.ShouldBe([roomKey, WorkspaceKey.ForRoom(emptied, "jules")], ignoreOrder: true);
    }

    [Fact]
    public async Task two_deletes_at_the_same_moment_answer_the_same()
    {
        var org = await OrgAsync();
        var held = f.CommitFailure.HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any());
        var first = PlainDeleteAsync(org.Owner, org.Room);
        await held.Reached;

        // A second delete gets in while the first is between its read and its commit.
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var second = await DeleteAsync(org.Owner, org.Room);
        held.Release();
        var lost = await first;

        second.Status.ShouldBe(202);
        lost.Status.ShouldBe(202, "the delete that lost the race answers as the one that won");
        lost.View.ShouldNotBeNull().RequestedAt.ShouldBe(second.View.RequestedAt);
        await using var q = f.Query();
        (await q.Query<RoomDeletion>().CountAsync()).ShouldBe(1);
        (await AuditAsync(org.Room)).Count(a => a.Kind == RoomEventKind.Deleted).ShouldBe(1);
        (await RoomAsync(org.Room)).ShouldBeNull();
    }

    /// <summary>
    /// The chat delete's sibling (<c>ThreadCloseTests</c>, "...answers as that delete did"): the owner, who is no admin, passes the gate and
    /// is held between its read and its commit; an admin's delete wins. The loser reads the winner's record, and is not someone who may
    /// hear it (neither the asker nor an admin), so it is answered 404 with the fixed problem body, the bytes a Load's 404 writes
    /// (<see cref="Refusals.NotFound"/>), and the same content type: not an empty body, and not the winner's 202.
    /// </summary>
    [Fact]
    public async Task a_delete_that_loses_the_race_to_an_admins_and_may_not_hear_the_winners_record_is_answered_the_fixed_404()
    {
        var org = await OrgAsync();
        var held = f.CommitFailure.HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any());
        var owners = f.Host.Scenario(s => { s.AsPerson(org.Owner); s.Delete.Url($"/api/rooms/{org.Room}"); s.IgnoreStatusCode(); });
        await held.Reached;

        // The admin's delete gets in while the owner's is between its read and its commit, and wins.
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var winner = await DeleteAsync(org.OtherAdmin, org.Room);
        winner.Status.ShouldBe(202);
        held.Release();
        var lost = await owners;

        lost.Context.Response.StatusCode.ShouldBe(404);
        (await lost.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound, "the shared refusal bytes, as a Load's 404 writes them");
        lost.Context.Response.ContentType.ShouldStartWith(ProblemBodies.ContentType);
        await using var q = f.Query();
        (await q.Query<RoomDeletion>().CountAsync()).ShouldBe(1, "only the winner's record");
        (await q.LoadAsync<RoomDeletion>(org.Room))!.RequestedBy.ShouldBe(org.OtherAdmin);
        (await AuditAsync(org.Room)).Count(a => a.Kind == RoomEventKind.Deleted).ShouldBe(1);
    }

    [Fact]
    public async Task the_delete_that_loses_the_race_sends_no_message_of_its_own()
    {
        var org = await OrgAsync();
        var held = f.CommitFailure.HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any());
        var first = PlainDeleteAsync(org.Owner, org.Room);
        await held.Reached;

        // A second delete wins: its commit stores the messages, and its drain runs them.
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var second = await DeleteAsync(org.Owner, org.Room);
        second.Status.ShouldBe(202);
        second.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldNotBeEmpty("the winner's commit sent the erase");
        second.Tracked.Sent.MessagesOf<LifecycleNotice>().ShouldNotBeEmpty("the winner's commit told the room's pages");
        second.Tracked.Sent.MessagesOf<RoomPeopleChanged>().ShouldNotBeEmpty("the winner's commit told the room's connections");

        // The first goes on and loses: what it published before its commit was never stored, so none of it may go out.
        (int Status, RoomDeletionView? View) lost = default;
        var tracked = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async _ =>
            {
                held.Release();
                lost = await first;
            }));

        lost.Status.ShouldBe(202, "the delete that lost the race answers as the one that won");
        tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty("the loser's erase was never stored");
        tracked.Sent.MessagesOf<LifecycleNotice>().ShouldBeEmpty("the loser's notice was never stored");
        tracked.Sent.MessagesOf<RoomPeopleChanged>().ShouldBeEmpty("the loser's people change was never stored");
    }

    [Fact]
    public async Task two_chats_that_slip_in_after_the_room_is_gone_are_both_erased_by_the_sweep()
    {
        var org = await OrgAsync();
        var answer = await DeleteAsync(org.Owner, org.Room);
        answer.Status.ShouldBe(202);

        Guid[] stragglers = [Guid.NewGuid(), Guid.NewGuid()];
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            foreach (var id in stragglers)
                session.Events.StartStream<ConversationThread>(id, new ThreadStarted(id, org.Room, org.Id, "Late", org.Owner));
            await session.SaveChangesAsync();
        }

        async Task<int> SweepsScheduledAsync() =>
            (await f.Host.GetRuntime().Storage.Admin.AllIncomingAsync())
                .Count(e => e.Status == EnvelopeStatus.Scheduled && e.MessageType == "meshstead.room.delete.v1");
        var sweepsBefore = await SweepsScheduledAsync();
        sweepsBefore.ShouldBeGreaterThan(0, "the erase's last commit scheduled the sweep");

        // The sweep takes one chat, and looks again later.
        await PlayScheduledAsync(answer.Tracked);

        async Task<int> LeftAsync()
        {
            await using var left = f.Query();
            var n = 0;
            foreach (var id in stragglers) if (await left.Events.FetchStreamStateAsync(id) is not null) n++;
            return n;
        }
        (await LeftAsync()).ShouldBe(1, "one sweep takes one chat");
        (await SweepsScheduledAsync()).ShouldBeGreaterThan(sweepsBefore, "the sweep that found a late chat looks again later");

        // Twelve minutes more: the next takes the other.
        await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(new DeleteRoom(org.Room));
        (await LeftAsync()).ShouldBe(0);
        await using var q = f.Query();
        foreach (var id in stragglers) (await q.LoadAsync<ConversationThread>(id)).ShouldBeNull();
    }

    [Fact]
    public async Task a_room_is_erased_while_the_sandbox_is_down()
    {
        var org = await OrgAsync();
        await FillAsync(org.Thread, org.Owner, [org.Owner, org.Member], "gone");
        var roomKey = CheckpointTestData.RoomKey(org.Room);
        f.Sandbox.Down = true;

        var answer = await DeleteAsync(org.Owner, org.Room, until: new WorkspaceRemovalFailed());

        answer.Status.ShouldBe(202);
        (await RoomAsync(org.Room)).ShouldBeNull();
        (await DeletionAsync(org.Room)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        await using (var q = f.Query())
        {
            (await q.Events.FetchStreamStateAsync(org.Thread)).ShouldBeNull();
        }
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();

        // Wolverine times a retry by the wall clock: a minute later is played, not waited for.
        f.Sandbox.Down = false;
        await PlayScheduledAsync(answer.Tracked);
        f.Sandbox.DeletedWorkspaces.ShouldContain(roomKey);
    }

    [Fact]
    public async Task the_membership_cache_reads_a_room_being_deleted_as_missing()
    {
        var org = await OrgAsync();
        var cache = RoomMembershipCache.For(f.Host.DocumentStore(), TimeProvider.System);
        (await cache.GetAsync(org.Room, CancellationToken.None)).ShouldNotBeNull().ShouldContain(org.Owner);

        // The room is marked and its erase is held at the first commit, so the room is still there to be loaded.
        f.CommitFailure.ArmDocuments<ThreadDeletion>();
        var answer = await DeleteAsync(org.Owner, org.Room, until: new FirstRetry());
        answer.Status.ShouldBe(202);
        (await RoomAsync(org.Room)).ShouldNotBeNull();

        cache.Evict(org.Room);
        (await cache.GetAsync(org.Room, CancellationToken.None)).ShouldBeNull();
        await PlayScheduledAsync(answer.Tracked);
    }

    [Fact]
    public async Task members_are_told_the_room_is_gone()
    {
        var org = await OrgAsync();
        await using var owner = await HubClient.ConnectAsync(f, org.Owner);
        await using var member = await HubClient.ConnectAsync(f, org.Member);
        await using var outsider = await HubClient.ConnectAsync(f, org.Outsider);

        var answer = await DeleteAsync(org.OtherAdmin, org.Room);

        answer.Status.ShouldBe(202);
        // Their connections are asked to leave the room's chats (every former member), and the membership cache is evicted.
        answer.Tracked.Executed.SingleMessage<RoomPeopleChanged>().ShouldSatisfyAllConditions(
            m => m.RoomId.ShouldBe(org.Room), m => m.Removed.ShouldBe([org.Owner, org.Member, org.Admin], ignoreOrder: true));
        foreach (var heard in new[] { owner, member })
        {
            var payload = await heard.WaitForAsync((n, _) => n == HubRoomNotifier.RoomDeleted);
            payload.EnumerateObject().Select(p => p.Name).ShouldBe(["roomId", "threadId"], ignoreOrder: true);
            payload.GetProperty("roomId").GetGuid().ShouldBe(org.Room);
        }

        // Control: someone who was never in the room hears nothing (a sentinel sent to them after proves delivery had its chance).
        await f.Host.Services.GetRequiredService<IHubContext<ChatHub>>()
            .Clients.Clients(f.Host.Services.GetRequiredService<ConnectionRegistry>().ConnectionsOf(new PersonId(org.Outsider)))
            .SendAsync("sentinel", new { });
        await outsider.WaitForAsync((n, _) => n == "sentinel");
        outsider.Received.Select(r => r.Name).ShouldNotContain(HubRoomNotifier.RoomDeleted);
    }

    [Fact]
    public async Task a_room_delete_that_loses_to_a_rename_answers_409()
    {
        var org = await OrgAsync();
        // The rename is held as the first save of the room, after it has read the room; the delete reads the same version and saves second.
        f.RoomGate.Arm();
        int renamed = 0, deleted = 0;
        var tracked = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async _ =>
            {
                var renaming = StatusAsync(org.Owner, s => s.Put.Json(new { name = "Renamed room" }).ToUrl($"/api/rooms/{org.Room}/name"));
                await f.RoomGate.FirstHeld.WaitAsync(Wait);
                var deleting = StatusAsync(org.Owner, s => s.Delete.Url($"/api/rooms/{org.Room}"));
                renamed = await renaming;
                deleted = await deleting;
            }));

        renamed.ShouldBe(204);
        deleted.ShouldBe(409, "the delete saved a room that the rename had changed since it was read");
        f.RoomGate.Held.ShouldBe(2);
        (await DeletionAsync(org.Room)).ShouldBeNull();
        var room = (await RoomAsync(org.Room)).ShouldNotBeNull();
        room.Name.ShouldBe("Renamed room");
        room.DeletingAt.ShouldBeNull();
        tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty("the delete's messages were published before its commit, which failed");
        (await AuditAsync(org.Room)).ShouldNotContain(a => a.Kind == RoomEventKind.Deleted);
    }

    [Fact]
    public async Task a_room_delete_that_fails_for_another_reason_is_not_answered_as_a_win()
    {
        var org = await OrgAsync();
        f.CommitFailure.ArmInsert(o => o is RoomDeletion);

        var answer = await DeleteAsync(org.Owner, org.Room);

        answer.Status.ShouldBe(500, "a refused store write is an unhandled failure, not an answer");
        // The test host answers an unhandled failure with the developer exception page, so the body is not pinned: only that it is no deletion view.
        answer.Body.ShouldNotContain("requestedAt", Case.Insensitive);
        (await DeletionAsync(org.Room)).ShouldBeNull();
        (await RoomAsync(org.Room)).ShouldNotBeNull().DeletingAt.ShouldBeNull();
        answer.Tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty();
        (await AuditAsync(org.Room)).ShouldNotContain(a => a.Kind == RoomEventKind.Deleted);
    }

    [Fact]
    public async Task a_failure_that_is_not_a_lost_race_is_not_answered_as_the_winner()
    {
        var org = await OrgAsync();
        // The admin's delete is held between its read and its commit, and when it goes on its commit is refused for a reason that
        // is not a lost race (the predicate is copied when the commit starts, before the hold, so the owner's commit is not touched).
        f.CommitFailure.ArmInsert(o => o is RoomDeletion d && d.RequestedBy == org.Admin);
        var held = f.CommitFailure.HoldNextCommit(u => u.AllChangedFor<RoomDeletion>().Any());
        var first = PlainDeleteAsync(org.Admin, org.Room);
        await held.Reached;

        // The owner's delete gets in and wins.
        f.Clock.Advance(TimeSpan.FromSeconds(30));
        var winner = await DeleteAsync(org.Owner, org.Room);
        winner.Status.ShouldBe(202);
        (await DeletionAsync(org.Room)).ShouldNotBeNull().RequestedBy.ShouldBe(org.Owner);

        (int Status, RoomDeletionView? View) failed = default;
        var tracked = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async _ =>
            {
                held.Release();
                failed = await first;
            }));

        // Another delete's record exists, but the admin's commit did not lose to it: it failed, and answers as the failure.
        failed.Status.ShouldBe(500, "a refused store write is not a lost race, so it is not answered as the winner's 202");
        failed.View.ShouldBeNull();
        tracked.Sent.MessagesOf<DeleteRoom>().ShouldBeEmpty("the failed delete's erase was never stored");
        (await DeletionAsync(org.Room)).ShouldNotBeNull().RequestedBy.ShouldBe(org.Owner, "the record is still the winner's");
        await using var q = f.Query();
        (await q.Query<RoomDeletion>().CountAsync()).ShouldBe(1);
    }

    [Theory]
    [InlineData("the audit", 500)]
    [InlineData("the room", 409)]
    public async Task a_delete_that_fails_to_commit_changes_nothing_and_tells_no_one(string failing, int expected)
    {
        var org = await OrgAsync();
        var audits = (await AuditAsync(org.Room)).Count;
        if (failing == "the audit") f.CommitFailure.ArmInsert(o => o is RoomAudit { Kind: RoomEventKind.Deleted });
        else f.CommitFailure.ArmDocuments<Room>();

        var answer = await DeleteAsync(org.Owner, org.Room);

        answer.Status.ShouldBe(expected);
        (await DeletionAsync(org.Room)).ShouldBeNull();
        (await RoomAsync(org.Room)).ShouldNotBeNull().DeletingAt.ShouldBeNull();
        (await AuditAsync(org.Room)).Count.ShouldBe(audits);
        (await AuditAsync(org.Room)).ShouldNotContain(a => a.Kind == RoomEventKind.Deleted);
        answer.Tracked.Sent.AllMessages().ShouldBeEmpty("the erase, the people change and the notice are sent only for a commit that happened");
    }

    [Fact]
    public async Task the_room_and_its_owner_are_told_the_room_is_gone_even_when_the_owner_is_not_in_it()
    {
        var org = await OrgAsync();
        // The owner left the room's people (a fallback admin who owns a room they are not in).
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(org.Room))!;
            room.People.Remove(org.Owner);
            session.Store(room);
            await session.SaveChangesAsync();
        }

        var answer = await DeleteAsync(org.Admin, org.Room);

        answer.Status.ShouldBe(202);
        // (The erase sends its own threadDeleted notices; this is the one the endpoint sent.)
        var notice = answer.Tracked.Sent.MessagesOf<LifecycleNotice>().Where(n => n.Event == HubRoomNotifier.RoomDeleted).ShouldHaveSingleItem();
        notice.People.ShouldBe([org.Member, org.Admin, org.Owner], ignoreOrder: true);
        answer.Tracked.Sent.MessagesOf<RoomPeopleChanged>().ShouldHaveSingleItem().Removed.ShouldBe([org.Member, org.Admin], ignoreOrder: true);
    }

    [Fact]
    public async Task a_failed_room_erase_commit_logs_no_store_text_and_finishes_when_tried_again()
    {
        var org = await OrgAsync();
        // The commit that completes the room's erase: it throws a ConcurrencyException whose text must not reach a log.
        f.CommitFailure.ArmCommit(u => u.AllChangedFor<RoomDeletion>().Any(d => d.CompletedAt != null));

        var answer = await DeleteAsync(org.Owner, org.Room, until: new FirstRetry());

        answer.Status.ShouldBe(202);
        f.CommitFailure.Fired.ShouldBe(1, "the commit that completes the erase was the one that failed");
        f.Logs.Entries.ShouldContain(e => e.Contains(" exception: ") && e.Contains(nameof(RoomEraseFailedException)));
        f.Logs.Entries.ShouldContain(e => e.Contains($"Erasing deleted room {org.Room} failed on attempt 1"));
        f.Logs.Entries.ShouldNotContain(e => e.Contains("lost a race"));
        (await DeletionAsync(org.Room))!.CompletedAt.ShouldBeNull();
        // The closing step's messages were in that commit's outbox: the workspace was not asked to go, now or later, and no
        // sweep was scheduled. (Taking the chat, before, committed: its DeleteThread went out, and scheduled nothing.)
        answer.Tracked.Sent.MessagesOf<RemoveWorkspace>().ShouldBeEmpty();
        ScheduledCount<RemoveWorkspace>(answer.Tracked).ShouldBe(0);
        ScheduledCount<DeleteRoom>(answer.Tracked).ShouldBe(0);

        // Control: tried again, it finishes.
        await PlayScheduledAsync(answer.Tracked);
        (await DeletionAsync(org.Room))!.CompletedAt.ShouldNotBeNull();
        (await RoomAsync(org.Room)).ShouldBeNull();
    }
}
