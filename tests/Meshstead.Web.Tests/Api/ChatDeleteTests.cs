using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.SignalR;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// "Delete this chat": who may, the erase in one unit of work, the audit record, and the sweep of what a late tool wrote.
/// A delete is sent inside a tracked session, which waits until the erase and everything it sent have run (the drain); what
/// it scheduled (the sweep) is played when a test says the clock has moved on.
/// </summary>
[Collection("meshstead")]
public class ChatDeleteTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    /// <summary>An org: two admins (one in the room), the room's owner, a member who starts the chat, another member, an outsider.</summary>
    private sealed record Org(Guid Admin, Guid OtherAdmin, Guid Owner, Guid Starter, Guid Member, Guid Outsider, Guid Room, Guid Thread);

    private async Task<Org> OrgAsync()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var otherAdmin = (await f.AddPersonAsync(admin, "Other admin", OrgRole.Admin)).PersonId;
        var owner = (await f.AddPersonAsync(admin, "Owner")).PersonId;
        var starter = (await f.AddPersonAsync(admin, "Starter")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Member")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;
        await f.CreateAgentAsync(admin, provider: "fake", tools: CheckpointTestData.Tools);
        var room = await f.CreateSharedRoomAsync(owner, "Room", [owner, admin, starter, member], ["jules"]);
        var thread = await f.StartThreadAsync(starter, room);
        return new Org(admin, otherAdmin, owner, starter, member, outsider, room, thread);
    }

    private sealed record Answer(int Status, string Body, ITrackedSession Tracked)
    {
        public ThreadDeletionView View => JsonSerializer.Deserialize<ThreadDeletionView>(Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    /// <summary>DELETE as <paramref name="person"/>, then the drain: everything the delete set going has run.</summary>
    private async Task<Answer> DeleteAsync(Guid person, Guid thread, bool? clearWorkspace = null, ITrackedCondition? until = null)
    {
        var url = $"/api/threads/{thread}" + (clearWorkspace is { } c ? $"?clearWorkspace={(c ? "true" : "false")}" : "");
        IScenarioResult? result = null;
        var tracking = f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected();
        if (until is not null) tracking = tracking.WaitForCondition(until);
        var tracked = await tracking.ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            result = await f.Host.Scenario(s => { s.AsPerson(person); s.Delete.Url(url); s.IgnoreStatusCode(); })));
        return new Answer(result!.Context.Response.StatusCode, await result.ReadAsTextAsync(), tracked);
    }

    private async Task<ThreadDeletion?> DeletionAsync(Guid thread)
    {
        await using var q = f.Query();
        return await q.LoadAsync<ThreadDeletion>(thread);
    }

    private async Task<List<JsonElement>> ThreadsListedAsync(Guid person, Guid room)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/rooms/{room}/threads"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return [.. json.RootElement.EnumerateArray().Select(e => e.Clone())];
    }

    [Fact]
    public async Task tombstoning_leaves_projected_documents_in_place()
    {
        // The probe for Marten's hard delete: the stream goes, its snapshot and projections stay. That is why the erase
        // deletes every projected document itself.
        var fam = await f.FamilyAsync();
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello");
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.TombstoneStream(fam.GThread);
            await session.SaveChangesAsync();
        }

        await using var q = f.Query();
        (await q.Events.FetchStreamStateAsync(fam.GThread)).ShouldBeNull();
        (await q.LoadAsync<ConversationThread>(fam.GThread)).ShouldNotBeNull();
        (await q.Query<MessageRecord>().CountAsync(m => m.ThreadId == fam.GThread)).ShouldBe(1);
    }

    public enum Who { Starter, Owner, MemberAdmin, OtherAdmin, Member, Outsider }

    [Theory]
    [InlineData(Who.Starter, 202)]
    [InlineData(Who.Owner, 202)]
    [InlineData(Who.MemberAdmin, 202)]
    [InlineData(Who.OtherAdmin, 202)]
    [InlineData(Who.Member, 403)]
    [InlineData(Who.Outsider, 404)]
    public async Task a_chat_can_be_deleted_by_its_starter_the_room_owner_or_an_admin_and_nobody_else(Who who, int expect)
    {
        var org = await OrgAsync();
        await f.SeedMessageAsync(org.Thread, org.Starter, "hello");
        var caller = who switch
        {
            Who.Starter => org.Starter,
            Who.Owner => org.Owner,
            Who.MemberAdmin => org.Admin,
            Who.OtherAdmin => org.OtherAdmin,
            Who.Member => org.Member,
            _ => org.Outsider,
        };
        // The room's list says so too, to those in it.
        if (who is not (Who.OtherAdmin or Who.Outsider))
            (await ThreadsListedAsync(caller, org.Room)).ShouldHaveSingleItem().GetProperty("canDelete").GetBoolean().ShouldBe(expect == 202);

        var answer = await DeleteAsync(caller, org.Thread);

        answer.Status.ShouldBe(expect);
        if (expect == 202)
        {
            answer.View.ThreadId.ShouldBe(org.Thread);
            (await DeletionAsync(org.Thread)).ShouldNotBeNull().RequestedBy.ShouldBe(caller);
            await f.MessagesAsync(org.Starter, org.Thread, expect: 404);
            (await ThreadsListedAsync(org.Starter, org.Room)).ShouldBeEmpty();
        }
        else
        {
            // Refused: nothing recorded, nothing closed, and the chat still reads.
            (await DeletionAsync(org.Thread)).ShouldBeNull();
            (await f.MessagesAsync(org.Starter, org.Thread)).Texts().ShouldBe(["hello"]);
        }
    }

    [Fact]
    public async Task only_the_rooms_person_can_delete_a_private_chat()
    {
        var org = await OrgAsync();
        var mine = await f.PrivateRoomAsync(org.Owner);
        var thread = await f.StartThreadAsync(org.Owner, mine);

        (await DeleteAsync(org.Admin, thread)).Status.ShouldBe(404);
        (await DeletionAsync(thread)).ShouldBeNull();
        await using (var q = f.Query())
        {
            // The endpoint's gate turns an outsider away first; the rule says the same of an admin, on its own.
            var room = (await q.LoadAsync<Room>(mine))!;
            var admin = (await q.LoadAsync<Person>(org.Admin))!;
            ThreadDeleteAuthority.CanDelete(admin, room, startedBy: org.Owner).ShouldBeFalse();
            ThreadDeleteAuthority.CanDelete(admin, room, startedBy: org.Admin).ShouldBeFalse();
        }

        // Control: the room's person can.
        (await DeleteAsync(org.Owner, thread)).Status.ShouldBe(202);
        (await DeletionAsync(thread)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task a_starter_who_has_left_the_room_cannot_delete()
    {
        var org = await OrgAsync();
        await f.Host.Scenario(s => { s.AsPerson(org.Starter); s.Post.Url($"/api/rooms/{org.Room}/leave"); s.StatusCodeShouldBe(204); });

        (await DeleteAsync(org.Starter, org.Thread)).Status.ShouldBe(404);
        (await DeletionAsync(org.Thread)).ShouldBeNull();

        // Control: the owner can.
        (await DeleteAsync(org.Owner, org.Thread)).Status.ShouldBe(202);
    }

    /// <summary>What <see cref="FillAsync"/> made in one chat.</summary>
    private sealed record Filled(Guid Thread, Guid Turn, string FileId);

    /// <summary>
    /// A chat with one of everything: messages, a turn with a tool step and usage, a pending approval, a summary, a run with
    /// its reply, a spilled result, a shared file with its bytes, a hidden mark and a checkpoint (a real write through the
    /// tools module, in the workspace the audience's turn uses).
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
                    [new RequestedCall("c1", "write_file", "{}"), new RequestedCall("c2", "terminal", "{}")], usage, [], now),
                new ApprovalRequested(turn, 1, "c2", "jules", "terminal", "{}", speaker, scope, [.. audience], [], $"why {marker}",
                    now.AddHours(1), now),
                new ThreadCompacted(Guid.NewGuid(), thread, room, org, turn, "jules", [.. audience], false, 1, $"summary {marker}", [], usage, now));
            session.Store(new ToolRun
            {
                Id = ToolRun.IdFor(turn, "c1"), Tool = "write_file", StartedAt = now, FinishedAt = now,
                Reply = new ToolExecuted(thread, turn, 1, "c1", ToolOutcome.Succeeded, $"reply {marker}", scope, [], [], false, false),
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
        };
    }

    private async Task<int> ProviderCallsAsync(Guid thread)
    {
        await using var q = f.Query();
        return await q.Query<ProviderCallRecord>().CountAsync(p => p.ThreadId == thread);
    }

    private string FolderOf(Guid thread) => Path.Combine(f.ArtifactsRoot, thread.ToString("N"));

    [Fact]
    public async Task a_deleted_chat_leaves_no_event_document_or_file()
    {
        var fam = await f.CheckpointFamilyAsync();
        var beside = await f.StartThreadAsync(fam.Jeff, fam.G, "Beside it");
        var gone = await FillAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "gone");
        var kept = await FillAsync(beside, fam.Jeff, [fam.Jeff, fam.Amanda], "kept");
        (await RowsAsync(gone)).ShouldAllBe(r => r.Value > 0, "the chat to delete has every kind of row to begin with");
        Directory.Exists(FolderOf(gone.Thread)).ShouldBeTrue();

        (await DeleteAsync(fam.Jeff, gone.Thread)).Status.ShouldBe(202);

        await using (var q = f.Query())
            (await q.Events.FetchStreamStateAsync(gone.Thread)).ShouldBeNull();
        (await RowsAsync(gone)).Where(r => r.Value != 0).ShouldBeEmpty();
        Directory.Exists(FolderOf(gone.Thread)).ShouldBeFalse();
        (await ProviderCallsAsync(gone.Thread)).ShouldBe(2, "usage must still add up");
        (await DeletionAsync(gone.Thread)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();

        // Control: the chat beside it, in the same room and workspace, has every one of them, and its file still downloads.
        await using (var q = f.Query())
            (await q.Events.FetchStreamStateAsync(kept.Thread)).ShouldNotBeNull();
        (await RowsAsync(kept)).Where(r => r.Value == 0).ShouldBeEmpty();
        (await f.FetchAsync(fam.Jeff, kept.Thread, kept.FileId)).Status().ShouldBe(200);
        (await f.MessagesAsync(fam.Jeff, kept.Thread)).Texts().ShouldContain("asked kept");
    }

    [Fact]
    public async Task deleting_a_chat_keeps_the_workspace_unless_asked()
    {
        var fam = await f.CheckpointFamilyAsync();
        var key = CheckpointTestData.PersonKey(fam.Jeff);
        await FillAsync(fam.PJThread, fam.Jeff, [fam.Jeff], "first");

        var kept = await DeleteAsync(fam.Jeff, fam.PJThread);
        kept.Status.ShouldBe(202);
        await kept.Tracked.PlayScheduledMessagesAsync(Wait);

        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        await using (var q = f.Query())
            (await q.LoadAsync<WorkspaceTaint>(key)).ShouldNotBeNull();

        // Control: asked to, in a private room, the person's workspace with this agent goes, and is asked to go again later.
        var second = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Second");
        var other = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Another");
        await FillAsync(second, fam.Jeff, [fam.Jeff], "second");
        await FillAsync(other, fam.Jeff, [fam.Jeff], "other");
        var cleared = await DeleteAsync(fam.Jeff, second, clearWorkspace: true);
        cleared.Status.ShouldBe(202);
        f.Sandbox.DeletedWorkspaces.ShouldBe([key]);
        (await DeletionAsync(second)).ShouldNotBeNull().ClearedWorkspace.ShouldBeTrue();
        await using (var q = f.Query())
        {
            (await q.LoadAsync<WorkspaceTaint>(key)).ShouldBeNull();
            // Every checkpoint record of the workspace went with it, the other chat's too: their files are gone.
            (await q.Query<WorkspaceCheckpoint>().CountAsync(c => c.Workspace == key)).ShouldBe(0);
        }

        await cleared.Tracked.PlayScheduledMessagesAsync(Wait);
        f.Sandbox.DeletedWorkspaces.ShouldBe([key, key]);
    }

    [Fact]
    public async Task deleting_a_chat_in_a_shared_room_leaves_the_rooms_workspace()
    {
        var fam = await f.CheckpointFamilyAsync();
        var beside = await f.StartThreadAsync(fam.Jeff, fam.G, "Beside it");
        var gone = await FillAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "gone");
        await FillAsync(beside, fam.Jeff, [fam.Jeff, fam.Amanda], "kept");

        var refused = await DeleteAsync(fam.Jeff, fam.GThread, clearWorkspace: true);
        refused.Status.ShouldBe(400);
        refused.Body.ShouldContain(DeleteThreadEndpoint.WorkspaceGoesWithRoomTitle);
        (await DeletionAsync(fam.GThread)).ShouldBeNull();
        (await f.MessagesAsync(fam.Jeff, fam.GThread)).ShouldNotBeEmpty();

        var answer = await DeleteAsync(fam.Jeff, fam.GThread);
        answer.Status.ShouldBe(202);

        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        var room = CheckpointTestData.RoomKey(fam.G);
        var id = CheckpointId.ForTurn(gone.Turn);
        f.Sandbox.DeletedCheckpoints.ShouldBe([(room, id), (room, CheckpointId.BeforeUndoOf(id))], ignoreOrder: true);
        await using (var q = f.Query())
            (await q.LoadAsync<WorkspaceTaint>(room)).ShouldNotBeNull();

        // The sweep asks again, for a checkpoint a call still running at the erase made after the first ask reached the sandbox.
        await answer.Tracked.PlayScheduledMessagesAsync(Wait);
        f.Sandbox.DeletedCheckpoints.ShouldBe([(room, id), (room, CheckpointId.BeforeUndoOf(id)), (room, id), (room, CheckpointId.BeforeUndoOf(id))],
            ignoreOrder: true);
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
    }

    [Fact]
    public async Task asking_to_clear_the_workspace_is_judged_after_who_may_ask_and_after_a_delete_asked_for_again()
    {
        var org = await OrgAsync();

        // The room is shared, so the workspace flag is a 400: but only for someone who may delete the chat at all.
        (await DeleteAsync(org.Outsider, org.Thread, clearWorkspace: true)).Status.ShouldBe(404);
        (await DeleteAsync(org.Member, org.Thread, clearWorkspace: true)).Status.ShouldBe(403);
        var refused = await DeleteAsync(org.Owner, org.Thread, clearWorkspace: true);
        refused.Status.ShouldBe(400);
        refused.Body.ShouldContain(DeleteThreadEndpoint.WorkspaceGoesWithRoomTitle);
        (await DeletionAsync(org.Thread)).ShouldBeNull();

        // A delete already asked for answers 202 whatever the flag says this time.
        (await DeleteAsync(org.Owner, org.Thread)).Status.ShouldBe(202);
        (await DeleteAsync(org.Owner, org.Thread, clearWorkspace: true)).Status.ShouldBe(202);
    }

    /// <summary>The chat as a failed delete must leave it: open, with no record, no close event, and reading as before.</summary>
    private async Task AssertUntouchedAsync(Org org)
    {
        (await DeletionAsync(org.Thread)).ShouldBeNull();
        (await f.ThreadEventsAsync(org.Thread)).OfType<ThreadClosed>().ShouldBeEmpty();
        await using (var q = f.Query()) (await q.LoadAsync<ConversationThread>(org.Thread))!.Closed.ShouldBeFalse();
        (await f.MessagesAsync(org.Starter, org.Thread)).Texts().ShouldBe(["hello"]);
    }

    /// <summary>
    /// Either write of the delete fails: the record's insert (the store is unusable: 500) or the thread's close (a lost race: 409). Both
    /// ways the chat is not closed, no record is stored and no erase is sent: the close and the record are one commit, in either order.
    /// One row cannot see a split in a given order; the pair sees it in either.
    /// </summary>
    [Theory]
    [InlineData("the record", 500)]
    [InlineData("the close", 409)]
    public async Task a_delete_that_fails_to_commit_closes_nothing_records_nothing_and_sends_nothing(string failing, int expected)
    {
        var org = await OrgAsync();
        await f.SeedMessageAsync(org.Thread, org.Starter, "hello");
        if (failing == "the record") f.CommitFailure.ArmInsert(o => o is ThreadDeletion);
        else f.CommitFailure.Arm(e => e is ThreadClosed);

        var answer = await DeleteAsync(org.Owner, org.Thread);

        answer.Status.ShouldBe(expected);
        await AssertUntouchedAsync(org);
        answer.Tracked.Sent.AllMessages().ShouldBeEmpty("the erase is sent only for a commit that happened");
    }

    [Fact]
    public async Task the_owner_of_a_room_that_is_being_deleted_cannot_delete_a_chat_in_it()
    {
        var org = await OrgAsync();
        // Straight into the store, as the room delete's own commit marks it: the room answers 404 everywhere from then on.
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await s.LoadAsync<Room>(org.Room)).ShouldNotBeNull();
            room.DeletingAt = f.Clock.GetUtcNow();
            s.Store(room);
            await s.SaveChangesAsync();
        }

        var answer = await DeleteAsync(org.Owner, org.Thread);

        answer.Status.ShouldBe(404);
        answer.Body.ShouldBe("");
        (await DeletionAsync(org.Thread)).ShouldBeNull();
        (await f.ThreadEventsAsync(org.Thread)).OfType<ThreadClosed>().ShouldBeEmpty();
        answer.Tracked.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_delete_interrupted_half_way_finishes_when_run_again()
    {
        var fam = await f.CheckpointFamilyAsync();
        var gone = await FillAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "gone");
        f.CommitFailure.ArmDeletions<MessageRecord>();

        var answer = await DeleteAsync(fam.Jeff, gone.Thread, until: new FirstRetry());
        answer.Status.ShouldBe(202);

        f.CommitFailure.Fired.ShouldBe(1, "the erase's commit was the one that failed");
        // Its messages were in that commit's outbox: none went out.
        f.Sandbox.DeletedCheckpoints.ShouldBeEmpty();
        (await DeletionAsync(gone.Thread)).ShouldNotBeNull().CompletedAt.ShouldBeNull();
        (await RowsAsync(gone))[nameof(MessageRecord)].ShouldBeGreaterThan(0, "nothing of the failed commit was written");
        // The chat is closed from the first commit: gone to everyone meanwhile.
        await f.MessagesAsync(fam.Jeff, gone.Thread, expect: 404);
        (await ThreadsListedAsync(fam.Jeff, fam.G)).ShouldBeEmpty();

        // The retry, a minute later by the wall clock, is played: it starts again from the files and finishes.
        await answer.Tracked.PlayScheduledMessagesAsync(Wait);

        (await RowsAsync(gone)).Where(r => r.Value != 0).ShouldBeEmpty();
        await using (var q = f.Query())
            (await q.Events.FetchStreamStateAsync(gone.Thread)).ShouldBeNull();
        var completed = (await DeletionAsync(gone.Thread)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();

        // Delivered once more, it finds the record complete and does nothing.
        await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(new DeleteThread(gone.Thread));
        (await DeletionAsync(gone.Thread))!.CompletedAt.ShouldBe(completed);
    }

    [Fact]
    public async Task deleting_twice_answers_the_same_and_records_once()
    {
        var org = await OrgAsync();

        var first = await DeleteAsync(org.Starter, org.Thread);
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        var second = await DeleteAsync(org.Starter, org.Thread);

        first.Status.ShouldBe(202);
        second.Status.ShouldBe(202);
        second.View.RequestedAt.ShouldBe(first.View.RequestedAt);
        second.View.CompletedAt.ShouldNotBeNull();
        // An admin of the org is answered the same; someone else in the room learns nothing.
        (await DeleteAsync(org.OtherAdmin, org.Thread)).View.RequestedAt.ShouldBe(first.View.RequestedAt);
        (await DeleteAsync(org.Member, org.Thread)).Status.ShouldBe(404);
        await using var q = f.Query();
        (await q.Query<ThreadDeletion>().CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task a_delete_asked_for_again_while_its_erase_is_unfinished_sends_the_erase_again()
    {
        var fam = await f.CheckpointFamilyAsync();
        var gone = await FillAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "gone");
        f.CommitFailure.ArmDeletions<MessageRecord>();
        var first = await DeleteAsync(fam.Jeff, gone.Thread, until: new FirstRetry());
        first.Status.ShouldBe(202);
        // The erase failed and its retries are not played: the record is left incomplete, as if they had run out.
        (await DeletionAsync(gone.Thread)).ShouldNotBeNull().CompletedAt.ShouldBeNull();
        // Asked again once the erase's retries have had their time: inside it, nothing is sent again.
        f.Clock.Advance(PastTheBudget);

        var again = await DeleteAsync(fam.Jeff, gone.Thread);

        again.Status.ShouldBe(202);
        again.View.CompletedAt.ShouldBeNull("the answer is the record as it stood");
        again.View.RequestedAt.ShouldBe(first.View.RequestedAt);
        again.Tracked.Sent.MessagesOf<DeleteThread>().ShouldHaveSingleItem().ThreadId.ShouldBe(gone.Thread);
        (await DeletionAsync(gone.Thread)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull("the erase it sent has run");
        await using var q = f.Query();
        (await q.Events.FetchStreamStateAsync(gone.Thread)).ShouldBeNull();
        (await RowsAsync(gone)).Where(r => r.Value != 0).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_delete_asked_for_again_after_its_erase_finished_sends_nothing()
    {
        var org = await OrgAsync();
        var first = await DeleteAsync(org.Starter, org.Thread);
        (await DeletionAsync(org.Thread)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        // Past the budget, where an unfinished erase would be sent again: inside it nothing would be, finished or not.
        f.Clock.Advance(PastTheBudget);

        var again = await DeleteAsync(org.Starter, org.Thread);
        var byAdmin = await DeleteAsync(org.OtherAdmin, org.Thread);

        first.Status.ShouldBe(202);
        again.Status.ShouldBe(202);
        again.Tracked.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty();
        byAdmin.Status.ShouldBe(202);
        byAdmin.Tracked.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty();
    }

    [Fact]
    public async Task someone_who_may_not_hear_the_answer_does_not_start_an_unfinished_erase_again()
    {
        var fam = await f.CheckpointFamilyAsync();
        var gone = await FillAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "gone");
        f.CommitFailure.ArmDeletions<MessageRecord>();
        await DeleteAsync(fam.Jeff, gone.Thread, until: new FirstRetry());
        // Past the budget, where the asker would send it again: inside it nobody would.
        f.Clock.Advance(PastTheBudget);

        var other = await DeleteAsync(fam.Amanda, gone.Thread);

        other.Status.ShouldBe(404);
        other.Tracked.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty();
        (await DeletionAsync(gone.Thread)).ShouldNotBeNull().CompletedAt.ShouldBeNull();
    }

    /// <summary>Just past the erase's retry budget: a delete asked for again this much later may send the erase again.</summary>
    private static readonly TimeSpan PastTheBudget = DeletionAnswer.ResendAfter + TimeSpan.FromSeconds(1);

    /// <summary>DELETE as <paramref name="person"/>, with no drain: for a request that a test holds at its commit.</summary>
    private async Task<(int Status, ThreadDeletionView? View)> PlainDeleteAsync(Guid person, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Delete.Url($"/api/threads/{thread}"); s.IgnoreStatusCode(); });
        var status = r.Context.Response.StatusCode;
        return (status, status == 202
            ? JsonSerializer.Deserialize<ThreadDeletionView>(await r.ReadAsTextAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            : null);
    }

    /// <summary>
    /// A chat whose erase never finishes: every commit that would complete its record is refused (a store write that fails, not
    /// a lost race), so each delivery fails at its commit and is set aside for a retry that is not played. The record stays
    /// unfinished, and every <see cref="DeleteThread"/> sent is one a delete sent.
    /// </summary>
    private async Task<(Org Org, Answer First)> StuckChatAsync()
    {
        var org = await OrgAsync();
        f.CommitFailure.ArmUpdate(o => o is ThreadDeletion { CompletedAt: not null });
        var first = await DeleteAsync(org.Starter, org.Thread, until: new FirstRetry());
        first.Status.ShouldBe(202);
        first.Tracked.Sent.MessagesOf<DeleteThread>().ShouldHaveSingleItem("the delete's own: its erase failed before it sent anything");
        var record = (await DeletionAsync(org.Thread)).ShouldNotBeNull();
        record.CompletedAt.ShouldBeNull();
        record.ResentAt.ShouldBeNull();
        return (org, first);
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
        var (org, first) = await StuckChatAsync();
        f.Clock.Advance(TimeSpan.FromMinutes(minutesLater));

        var again = await DeleteAsync(org.Starter, org.Thread);
        var byAdmin = await DeleteAsync(org.OtherAdmin, org.Thread);

        foreach (var answer in new[] { again, byAdmin })
        {
            answer.Status.ShouldBe(202);
            answer.View.ShouldBe(first.View, "the record as it stands");
            answer.Tracked.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty();
        }
        (await DeletionAsync(org.Thread)).ShouldNotBeNull().ResentAt.ShouldBeNull("nothing was sent again");
    }

    [Fact]
    public async Task a_repeated_delete_after_the_window_sends_once_and_records_when()
    {
        var (org, first) = await StuckChatAsync();
        f.Clock.Advance(PastTheBudget);

        var before = f.Clock.GetUtcNow();
        var again = await DeleteAsync(org.Starter, org.Thread, until: new FirstRetry());
        var after = f.Clock.GetUtcNow();

        again.Status.ShouldBe(202);
        again.View.ShouldBe(first.View, "the record as it stood");
        again.Tracked.Sent.MessagesOf<DeleteThread>().ShouldHaveSingleItem().ThreadId.ShouldBe(org.Thread);
        var resent = (await DeletionAsync(org.Thread)).ShouldNotBeNull().ResentAt.ShouldNotBeNull("stored with the erase it sent");
        resent.ShouldBeInRange(before, after);

        // Asked again at once, by an admin who may hear it: the budget now runs from that re-send, so nothing more goes out.
        var soon = await DeleteAsync(org.OtherAdmin, org.Thread, until: new FirstRetryIfSent());
        soon.Status.ShouldBe(202);
        soon.Tracked.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty();
        (await DeletionAsync(org.Thread)).ShouldNotBeNull().ResentAt.ShouldBe(resent);

        // Once that budget has passed too, it is sent again: a rate limit, not a cap.
        f.Clock.Advance(PastTheBudget);
        var later = await DeleteAsync(org.Starter, org.Thread, until: new FirstRetry());
        later.Tracked.Sent.MessagesOf<DeleteThread>().ShouldHaveSingleItem();
        (await DeletionAsync(org.Thread)).ShouldNotBeNull().ResentAt.ShouldNotBeNull().ShouldBeGreaterThan(resent + DeletionAnswer.ResendAfter);
    }

    /// <summary>
    /// The chat's record has no concurrency check, and the erase writes it whole, so a re-send writes only when it sent: held at its
    /// commit while the erase completes the record, it must not write the record back as it read it (unfinished). If it did, the
    /// erase it sent would find the chat unfinished and run again: the room told twice, the sweep scheduled twice, and a second
    /// completion time.
    /// </summary>
    [Fact]
    public async Task a_repeated_delete_held_while_the_erase_completes_leaves_the_completion_as_the_erase_wrote_it()
    {
        var org = await OrgAsync();
        // The erase's commit fails once, and its retry is not played: the record is left unfinished.
        f.CommitFailure.ArmCommit(u => u.AllChangedFor<ThreadDeletion>().Any(d => d.CompletedAt != null));
        var first = await DeleteAsync(org.Starter, org.Thread, until: new FirstRetry());
        (await DeletionAsync(org.Thread)).ShouldNotBeNull().CompletedAt.ShouldBeNull();
        f.Clock.Advance(PastTheBudget);

        // The re-send has read the record unfinished and is held at its commit, the one that writes when it sent.
        var held = f.CommitFailure.HoldNextCommit(u => u.OperationsFor<ThreadDeletion>().Any());
        var again = PlainDeleteAsync(org.Starter, org.Thread);
        await held.Reached;

        // The erase is delivered meanwhile (its last retry, say) and completes the record.
        await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(new DeleteThread(org.Thread));
        var completed = (await DeletionAsync(org.Thread)).ShouldNotBeNull().CompletedAt.ShouldNotBeNull();
        f.Clock.Advance(TimeSpan.FromMinutes(5));

        (int Status, ThreadDeletionView? View) resent = default;
        var tracked = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async _ =>
            {
                held.Release();
                resent = await again;
            }));

        resent.Status.ShouldBe(202);
        resent.View.ShouldBe(first.View, "the record as it read it");
        tracked.Sent.MessagesOf<DeleteThread>().ShouldHaveSingleItem("it read the record unfinished, so it sent the erase");
        tracked.Sent.MessagesOf<LifecycleNotice>().ShouldBeEmpty("the erase it sent found the chat finished and told no one again");
        var record = (await DeletionAsync(org.Thread)).ShouldNotBeNull();
        record.CompletedAt.ShouldBe(completed, "the erase's completion stands");
        record.ResentAt.ShouldNotBeNull();
    }

    /// <summary>
    /// A record stored before <see cref="ThreadDeletion.ResentAt"/> existed has no such field at all. It loads, reads null, and its
    /// budget runs from the first ask: past it, the erase is sent again and the time written into that same record.
    /// </summary>
    [Fact]
    public async Task a_record_stored_before_it_had_a_resent_time_reads_and_is_sent_again_after_the_budget()
    {
        var (org, _) = await StuckChatAsync();
        var table = $"{f.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_threaddeletion";
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.QueueSqlCommand($"update {table} set data = data - 'resentAt' - 'ResentAt' where id = ?", org.Thread);
            await s.SaveChangesAsync();
        }
        await using (var q = f.Query())
            (await q.QueryAsync<string>($"select data::text from {table} where id = ?", org.Thread)).Single().ShouldNotContain("resent", Case.Insensitive);
        (await DeletionAsync(org.Thread)).ShouldNotBeNull().ResentAt.ShouldBeNull();
        f.Clock.Advance(PastTheBudget);

        var again = await DeleteAsync(org.Starter, org.Thread, until: new FirstRetry());

        again.Status.ShouldBe(202);
        again.Tracked.Sent.MessagesOf<DeleteThread>().ShouldHaveSingleItem();
        (await DeletionAsync(org.Thread)).ShouldNotBeNull().ResentAt.ShouldNotBeNull();
    }

    /// <summary>
    /// The 202 a chat delete answers is exactly these properties, in this order, and no other: a client reads them, and reading
    /// the body back into <see cref="ThreadDeletionView"/> would not see one more.
    /// </summary>
    [Fact]
    public async Task a_chat_delete_answers_its_json()
    {
        var org = await OrgAsync();

        var answer = await DeleteAsync(org.Starter, org.Thread);

        answer.Status.ShouldBe(202);
        using var json = JsonDocument.Parse(answer.Body);
        json.RootElement.EnumerateObject().Select(p => p.Name).ShouldBe(["threadId", "requestedAt", "completedAt"]);
        json.RootElement.GetProperty("threadId").GetGuid().ShouldBe(org.Thread);
        json.RootElement.GetProperty("completedAt").GetRawText().ShouldBe("null", "answered at the commit, before the erase has run");
    }

    [Fact]
    public async Task the_audit_record_holds_no_title_text_or_file_name()
    {
        var fam = await f.CheckpointFamilyAsync();
        var thread = await f.StartThreadAsync(fam.Jeff, fam.G, "Title marker-title");
        await FillAsync(thread, fam.Jeff, [fam.Jeff, fam.Amanda], "marker-text");

        (await DeleteAsync(fam.Jeff, thread)).Status.ShouldBe(202);

        string json;
        await using (var q = f.Query())
            json = (await q.Json.FindByIdAsync<ThreadDeletion>(thread)).ShouldNotBeNull();
        json.ShouldNotContain("marker-title");
        json.ShouldNotContain("marker-text");
        var deletion = (await DeletionAsync(thread))!;
        deletion.Messages.ShouldBe(2);
        // The turn, and the one the seeded file's part names.
        deletion.Turns.ShouldBe(2);
        deletion.RoomId.ShouldBe(fam.G);

        // The admin's list of deletions is the record as stored.
        var r = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Get.Url("/api/admin/thread-deletions"); s.StatusCodeShouldBe(200); });
        var listed = await r.ReadAsTextAsync();
        listed.ShouldContain(thread.ToString());
        listed.ShouldNotContain("marker-");
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/thread-deletions"); s.StatusCodeShouldBe(403); });
    }

    /// <summary>Ends a tracked session at the first failed attempt that is set aside for a retry.</summary>
    private sealed class FirstRetry : ITrackedCondition
    {
        private volatile bool _seen;
        public void Record(EnvelopeRecord record) { if (record.MessageEventType == MessageEventType.Requeued) _seen = true; }
        public bool IsCompleted() => _seen;
    }

    /// <summary>
    /// For a request that should send no <see cref="DeleteThread"/> to an erase that cannot finish: ends the tracked session as soon as the
    /// request is done if it sent none, and otherwise at the first failed attempt of what it sent. A request that wrongly sends one
    /// then fails on what it sent, not on a timeout waiting for a retry that is not played (<see cref="FirstRetry"/> alone would never
    /// end a session that sends nothing; a session with no condition waits for that retry).
    /// </summary>
    private sealed class FirstRetryIfSent : ITrackedCondition
    {
        private volatile bool _sent, _retried;
        public void Record(EnvelopeRecord record)
        {
            if (record.MessageEventType == MessageEventType.Sent && record.Envelope?.Message is DeleteThread) _sent = true;
            if (record.MessageEventType == MessageEventType.Requeued) _retried = true;
        }
        public bool IsCompleted() => !_sent || _retried;
    }

    [Fact]
    public async Task a_chat_is_erased_while_the_sandbox_is_down()
    {
        var fam = await f.CheckpointFamilyAsync();
        var gone = await FillAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "gone");
        f.Sandbox.Down = true;

        var answer = await DeleteAsync(fam.Jeff, gone.Thread, until: new FirstRetry());

        answer.Status.ShouldBe(202);
        await using (var q = f.Query())
            (await q.Events.FetchStreamStateAsync(gone.Thread)).ShouldBeNull();
        (await RowsAsync(gone)).Where(r => r.Value != 0).ShouldBeEmpty();
        f.Sandbox.DeletedCheckpoints.ShouldBeEmpty();

        // Wolverine times a retry by the wall clock: a minute later is played, not waited for.
        f.Sandbox.Down = false;
        await answer.Tracked.PlayScheduledMessagesAsync(Wait);
        var room = CheckpointTestData.RoomKey(fam.G);
        f.Sandbox.DeletedCheckpoints.ShouldContain((room, CheckpointId.ForTurn(gone.Turn)));
    }

    [Fact]
    public async Task what_a_late_tool_wrote_after_the_erase_is_swept()
    {
        var fam = await f.CheckpointFamilyAsync();
        var beside = await f.StartThreadAsync(fam.Jeff, fam.G, "Beside it");
        var gone = await FillAsync(fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "gone");
        var kept = await FillAsync(beside, fam.Jeff, [fam.Jeff, fam.Amanda], "kept");

        var answer = await DeleteAsync(fam.Jeff, gone.Thread);
        answer.Status.ShouldBe(202);

        // A command that was running at the erase finishes: its run and reply, a spilled result, and a shared file's bytes.
        var late = ToolRun.IdFor(gone.Turn, "late");
        var reply = new ToolExecuted(gone.Thread, gone.Turn, 1, "late", ToolOutcome.Succeeded, "late reply", $"room:{fam.G}", [], [], false, false);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new ToolRun { Id = late, Tool = "terminal", StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow, Reply = reply });
            await session.SaveChangesAsync();
        }
        await f.SeedArtifactAsync(Guid.NewGuid(), $"room:{fam.G}", "late spill", id: late);
        await f.Host.Services.GetRequiredService<IArtifactFileStore>()
            .WriteAsync(gone.Thread, ArtifactIds.New(), new MemoryStream([1, 2, 3]), 1_000, CancellationToken.None);
        (await RowsAsync(gone))[nameof(ToolRun)].ShouldBe(1);
        Directory.Exists(FolderOf(gone.Thread)).ShouldBeTrue();

        // Twelve minutes on.
        await answer.Tracked.PlayScheduledMessagesAsync(Wait);

        var rows = await RowsAsync(gone);
        rows[nameof(ToolRun)].ShouldBe(0);
        rows[nameof(Artifact)].ShouldBe(0);
        Directory.Exists(FolderOf(gone.Thread)).ShouldBeFalse();
        // Control: the other chat's run stays.
        (await RowsAsync(kept))[nameof(ToolRun)].ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task connected_members_are_told_the_chat_is_gone()
    {
        var org = await OrgAsync();
        await f.SetRoomPeopleAsync(org.Owner, org.Room, org.Owner, org.Admin, org.Starter);
        await using var member = await HubClient.ConnectAsync(f, org.Starter);
        await using var removed = await HubClient.ConnectAsync(f, org.Member);

        (await DeleteAsync(org.Owner, org.Thread)).Status.ShouldBe(202);

        var payload = await member.WaitForAsync((n, _) => n == HubRoomNotifier.ThreadDeleted);
        payload.EnumerateObject().Select(p => p.Name).ShouldBe(["roomId", "threadId"], ignoreOrder: true);
        payload.GetProperty("roomId").GetGuid().ShouldBe(org.Room);
        payload.GetProperty("threadId").GetGuid().ShouldBe(org.Thread);

        // Control: someone no longer in the room hears nothing (a sentinel sent to them after proves delivery had its chance).
        await f.Host.Services.GetRequiredService<IHubContext<ChatHub>>()
            .Clients.Clients(f.Host.Services.GetRequiredService<ConnectionRegistry>().ConnectionsOf(new PersonId(org.Member)))
            .SendAsync("sentinel", new { });
        await removed.WaitForAsync((n, _) => n == "sentinel");
        removed.Received.Select(r => r.Name).ShouldNotContain(HubRoomNotifier.ThreadDeleted);
    }

    /// <summary>
    /// The erase tells the room's people that the chat is gone, and only them (today's rule): an owner who is not one of them
    /// (an admin who owns the room as its fallback, say) is not told, unlike a room's own notices, which add its owner.
    /// </summary>
    [Fact]
    public async Task the_erase_tells_the_rooms_people_and_not_an_owner_outside_them()
    {
        var org = await OrgAsync();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var seeded = (await s.LoadAsync<Room>(org.Room)).ShouldNotBeNull();
            seeded.People.Remove(org.Owner);
            s.Store(seeded);
            await s.SaveChangesAsync();
        }

        var answer = await DeleteAsync(org.Starter, org.Thread);

        answer.Status.ShouldBe(202);
        var told = answer.Tracked.Sent.MessagesOf<LifecycleNotice>().ShouldHaveSingleItem();
        told.Event.ShouldBe(HubRoomNotifier.ThreadDeleted);
        told.RoomId.ShouldBe(org.Room);
        told.ThreadId.ShouldBe(org.Thread);
        told.People.ShouldBe([org.Admin, org.Starter, org.Member], ignoreOrder: true);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task a_failed_erase_logs_no_path_and_finishes_when_tried_again()
    {
        var org = await OrgAsync();
        await f.SeedFileAsync(org.Thread, $"room:{org.Room}");
        var folder = FolderOf(org.Thread);
        var mode = File.GetUnixFileMode(folder);
        Answer answer;
        try
        {
            // A folder whose files can't be removed: Directory.Delete throws, naming the full path.
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            answer = await DeleteAsync(org.Starter, org.Thread, until: new FirstRetry());
            answer.Status.ShouldBe(202);
            Directory.Exists(folder).ShouldBeTrue("the file store must have failed, or this test proves nothing");
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }

        // What the logs and the error queue keep is ids and a type: never the path. Wolverine logs the exception it stores
        // with the envelope, whole (inner exceptions included), so what it logged is what it keeps.
        f.Logs.Entries.ShouldContain(e => e.Contains(" exception: ") && e.Contains(nameof(ThreadEraseFailedException)));
        f.Logs.Entries.ShouldNotContain(e => e.Contains(f.ArtifactsRoot));
        f.Logs.Entries.ShouldContain(e => e.Contains($"Erasing deleted thread {org.Thread} failed on attempt 1"));
        (await DeletionAsync(org.Thread))!.CompletedAt.ShouldBeNull();

        // Control: tried again with the folder removable, it finishes.
        await answer.Tracked.PlayScheduledMessagesAsync(Wait);
        Directory.Exists(folder).ShouldBeFalse();
        (await DeletionAsync(org.Thread))!.CompletedAt.ShouldNotBeNull();
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task a_failed_sweep_logs_no_path_and_finishes_when_tried_again()
    {
        var org = await OrgAsync();
        await f.SeedFileAsync(org.Thread, $"room:{org.Room}");
        var folder = FolderOf(org.Thread);
        var mode = File.GetUnixFileMode(folder);
        var sweep = new SweepDeletedThread(org.Thread, []);
        Exception? thrown = null;
        try
        {
            // A folder whose files can't be removed: Directory.Delete throws, naming the full path.
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().InvokeMessageAndWaitAsync(sweep);
            }
            catch (Exception e)
            {
                thrown = e;
            }
            Directory.Exists(folder).ShouldBeTrue("the file store must have failed, or this test proves nothing");
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }

        // Invoked inline, the failure comes back to the caller: the fixed-text exception, never the path.
        var failed = thrown.ShouldNotBeNull().ShouldBeOfType<ThreadEraseFailedException>();
        failed.InnerException.ShouldBeNull();
        failed.ToString().ShouldNotContain(f.ArtifactsRoot);
        f.Logs.Entries.ShouldNotContain(e => e.Contains(f.ArtifactsRoot));
        f.Logs.Entries.ShouldContain(e => e.Contains($"Sweeping deleted thread {org.Thread} failed on attempt"));

        // Control: with the folder removable, the same sweep finishes.
        await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(sweep);
        Directory.Exists(folder).ShouldBeFalse();
    }

    /// <summary>
    /// The sweep's twin of <see cref="a_failed_erase_commit_logs_no_store_text_and_finishes_when_tried_again"/>: its commit fails
    /// with the store's text (a <see cref="JasperFx.ConcurrencyException"/>, as a lost race would), and what comes back and is
    /// logged is ids and a type.
    /// </summary>
    [Fact]
    public async Task a_failed_sweep_commit_logs_no_store_text()
    {
        var org = await OrgAsync();
        // One checkpoint the erase asked about, so the sweep returns a RemoveCheckpointFiles for its commit's outbox.
        var checkpoint = new CheckpointFile(CheckpointTestData.RoomKey(org.Room), CheckpointId.ForTurn(Guid.NewGuid()));
        var sweep = new SweepDeletedThread(org.Thread, [], [checkpoint]);
        // The sweep's commit: it deletes the chat's checkpoint records by a where clause, and nothing else here does.
        f.CommitFailure.ArmDeletions<WorkspaceCheckpoint>();

        Exception? thrown = null;
        var failedTry = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async c =>
            {
                try
                {
                    await c.InvokeAsync(sweep);
                }
                catch (Exception e)
                {
                    thrown = e;
                }
            }));

        f.CommitFailure.Fired.ShouldBe(1, "the sweep's commit was the one that failed");
        // Invoked inline, the failure comes back to the caller: the fixed-text exception, never the store's.
        var failed = thrown.ShouldNotBeNull().ShouldBeOfType<ThreadEraseFailedException>();
        failed.InnerException.ShouldBeNull();
        failed.ToString().ShouldNotContain("lost a race");
        f.Logs.Entries.ShouldContain(e => e.Contains($"Sweeping deleted thread {org.Thread} failed on attempt"));
        f.Logs.Entries.ShouldNotContain(e => e.Contains("lost a race"));
        // Its message was in that commit's outbox: the sandbox was not asked.
        failedTry.Sent.MessagesOf<RemoveCheckpointFiles>().ShouldBeEmpty("the failed attempt sent nothing");
        f.Sandbox.DeletedCheckpoints.ShouldBeEmpty();

        // Control: tried again, the same sweep commits (an exception here would fail the test) and asks the sandbox.
        var retried = await f.Host.TrackActivity().Timeout(Wait).InvokeMessageAndWaitAsync(sweep);
        f.CommitFailure.Fired.ShouldBe(1, "only the first commit failed");
        retried.Sent.MessagesOf<RemoveCheckpointFiles>().ShouldHaveSingleItem();
        f.Sandbox.DeletedCheckpoints.ShouldBe(
            [(checkpoint.Workspace, checkpoint.CheckpointId), (checkpoint.Workspace, CheckpointId.BeforeUndoOf(checkpoint.CheckpointId))], ignoreOrder: true);
    }

    [Fact]
    public async Task a_private_room_that_names_no_workspace_still_erases_the_chat()
    {
        var fam = await f.CheckpointFamilyAsync();
        await FillAsync(fam.PJThread, fam.Jeff, [fam.Jeff], "gone");
        // Malformed: a private room with two people. Its workspace can't be named, so it is left; the chat must still go.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(fam.PJ))!;
            room.People.Add(fam.Amanda);
            session.Store(room);
            await session.SaveChangesAsync();
        }

        (await DeleteAsync(fam.Jeff, fam.PJThread, clearWorkspace: true)).Status.ShouldBe(202);

        (await DeletionAsync(fam.PJThread))!.CompletedAt.ShouldNotBeNull();
        await using (var q = f.Query())
            (await q.Events.FetchStreamStateAsync(fam.PJThread)).ShouldBeNull();
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        f.Logs.Entries.ShouldContain(e => e.Contains($"Deleted thread {fam.PJThread} asked for its workspace to be cleared, but room {fam.PJ} does not name one"));
    }

    [Fact]
    public async Task a_workspace_clear_whose_room_is_gone_is_logged_and_the_chat_still_erased()
    {
        var fam = await f.FamilyAsync();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(fam.PJThread);
            ThreadCloser.Close(stream, fam.Jeff, DateTimeOffset.UtcNow).ShouldBeTrue();
            session.Insert(new ThreadDeletion
            {
                Id = fam.PJThread, OrgId = stream.Aggregate!.OrgId, RoomId = fam.PJ, RequestedBy = fam.Jeff,
                RequestedAt = DateTimeOffset.UtcNow, ClearedWorkspace = true,
            });
            session.Delete<Room>(fam.PJ);
            await session.SaveChangesAsync();
        }

        // Sent, as the endpoint's commit sends it, not invoked inline.
        await f.Host.TrackActivity().Timeout(Wait).SendMessageAndWaitAsync(new DeleteThread(fam.PJThread));

        (await DeletionAsync(fam.PJThread))!.CompletedAt.ShouldNotBeNull();
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();
        f.Logs.Entries.ShouldContain(e => e.Contains($"Deleted thread {fam.PJThread} asked for its workspace to be cleared, but room {fam.PJ} is gone"));
    }

    [Fact]
    public async Task an_admin_lists_a_rooms_chats_without_titles()
    {
        var org = await OrgAsync();
        var second = await f.StartThreadAsync(org.Owner, org.Room, "Second secret-title");
        await f.SeedMessageAsync(org.Thread, org.Starter, "one");
        await f.SeedMessageAsync(org.Thread, org.Starter, "two");
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var t = (await session.LoadAsync<ConversationThread>(org.Thread))!;
            t.Title = "First secret-title";
            session.Store(t);
            await session.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.OtherAdmin); s.Get.Url($"/api/admin/rooms/{org.Room}/threads"); s.StatusCodeShouldBe(200); });
        var text = await r.ReadAsTextAsync();

        text.ShouldNotContain("secret-title");
        var rows = JsonSerializer.Deserialize<List<AdminThreadRow>>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        rows.Select(x => x.Id).ShouldBe([org.Thread, second], ignoreOrder: true);
        rows.Single(x => x.Id == org.Thread).ShouldSatisfyAllConditions(
            x => x.Messages.ShouldBe(2), x => x.StartedBy.ShouldBe(org.Starter));

        // Not for a member, and never for a private room.
        await f.Host.Scenario(s => { s.AsPerson(org.Member); s.Get.Url($"/api/admin/rooms/{org.Room}/threads"); s.StatusCodeShouldBe(403); });
        var mine = await f.PrivateRoomAsync(org.Owner);
        await f.Host.Scenario(s => { s.AsPerson(org.OtherAdmin); s.Get.Url($"/api/admin/rooms/{mine}/threads"); s.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task the_admin_chat_list_holds_only_this_rooms_open_chats_newest_first()
    {
        var org = await OrgAsync();
        var second = await f.StartThreadAsync(org.Owner, org.Room, "Second");
        var third = await f.StartThreadAsync(org.Starter, org.Room, "Third");
        // Chats the list must leave out: another shared room's, a private room's (both of this org), and a chat of this room that is closed.
        var other = await f.CreateSharedRoomAsync(org.Owner, "Other room", [org.Owner, org.Member], ["jules"]);
        await f.StartThreadAsync(org.Owner, other, "Another room's chat");
        var mine = await f.PrivateRoomAsync(org.Owner);
        await f.StartThreadAsync(org.Owner, mine, "Private chat");
        var closed = await f.StartThreadAsync(org.Owner, org.Room, "Closed chat");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var stream = await s.Events.FetchForExclusiveWriting<ConversationThread>(closed);
            ThreadCloser.Close(stream, org.Owner, DateTimeOffset.UtcNow).ShouldBeTrue();
            await s.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.OtherAdmin); s.Get.Url($"/api/admin/rooms/{org.Room}/threads"); s.StatusCodeShouldBe(200); });
        var rows = JsonSerializer.Deserialize<List<AdminThreadRow>>(await r.ReadAsTextAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        // Exactly this room's three open chats, started in the order first, second, third: newest first, with no ignoreOrder.
        rows.Select(x => x.Id).ShouldBe([third, second, org.Thread]);
    }

    public enum NotAnAdmin { OwnerInPeople, OwnerNotInPeople, Member, Outsider }

    [Theory]
    [InlineData(NotAnAdmin.OwnerInPeople)]
    [InlineData(NotAnAdmin.OwnerNotInPeople)]
    [InlineData(NotAnAdmin.Member)]
    [InlineData(NotAnAdmin.Outsider)]
    public async Task the_admin_chat_list_is_an_empty_403_for_anyone_who_is_not_an_admin(NotAnAdmin who)
    {
        var org = await OrgAsync();
        if (who is NotAnAdmin.OwnerNotInPeople)
        {
            // Straight into the store: the owner of a room who is no longer listed in it.
            await using var s = f.Host.DocumentStore().LightweightSession();
            var room = (await s.LoadAsync<Room>(org.Room))!;
            room.People.Remove(org.Owner);
            s.Store(room);
            await s.SaveChangesAsync();
        }
        // The owner, with or without a place in People, is allowed by the managed gate and the outsider is not: only the policy refuses
        // them all alike, so the policy is what these rows pin (the member is refused by the gate too).
        var caller = who switch { NotAnAdmin.Member => org.Member, NotAnAdmin.Outsider => org.Outsider, _ => org.Owner };

        var r = await f.Host.Scenario(s => { s.AsPerson(caller); s.Get.Url($"/api/admin/rooms/{org.Room}/threads"); s.IgnoreStatusCode(); });

        r.Context.Response.StatusCode.ShouldBe(403);
        (await r.ReadAsTextAsync()).ShouldBe("");
    }

    public enum Unlistable { NoSuchRoom, PrivateRoom, RoomOfAnotherOrg, RoomBeingDeleted }

    [Theory]
    [InlineData(Unlistable.NoSuchRoom)]
    [InlineData(Unlistable.PrivateRoom)]
    [InlineData(Unlistable.RoomOfAnotherOrg)]
    [InlineData(Unlistable.RoomBeingDeleted)]
    public async Task an_admin_is_answered_an_empty_404_for_a_room_that_has_no_chat_list_for_them(Unlistable which)
    {
        var org = await OrgAsync();
        var room = which switch
        {
            Unlistable.NoSuchRoom => Guid.NewGuid(),
            Unlistable.PrivateRoom => await f.PrivateRoomAsync(org.Owner),
            _ => org.Room,
        };
        if (which is Unlistable.RoomOfAnotherOrg or Unlistable.RoomBeingDeleted)
        {
            // Straight into the store: the shared room, as another org's or as one whose delete has begun.
            await using var s = f.Host.DocumentStore().LightweightSession();
            var doc = (await s.LoadAsync<Room>(room))!;
            if (which is Unlistable.RoomOfAnotherOrg) doc.OrgId = Guid.NewGuid(); else doc.DeletingAt = DateTimeOffset.UtcNow;
            s.Store(doc);
            await s.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.OtherAdmin); s.Get.Url($"/api/admin/rooms/{room}/threads"); s.IgnoreStatusCode(); });

        r.Context.Response.StatusCode.ShouldBe(404);
        (await r.ReadAsTextAsync()).ShouldBe("");
    }

    [Fact]
    public async Task the_deletion_list_keeps_its_json()
    {
        var org = await OrgAsync();
        var orgId = await f.OrgOfAsync(org.Admin);
        var (done, unfinished, room) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // An offset that is not UTC, with sub-second digits: how the list writes a time is part of what a client reads.
        var requested = new DateTimeOffset(2026, 11, 13, 10, 30, 15, 123, TimeSpan.FromHours(2));
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new ThreadDeletion
            {
                Id = done, OrgId = orgId, RoomId = room, RequestedBy = org.Starter, RequestedAt = requested,
                CompletedAt = requested.AddMinutes(5), ClearedWorkspace = true, ForgotLearned = false, Messages = 7, Turns = 3,
            });
            // Older, and not finished: its completion is written as null, not left out. Its flags are the other way round from the
            // first row's, and its counts differ, so a view that crossed two of them is seen in one row or the other.
            s.Insert(new ThreadDeletion
            {
                Id = unfinished, OrgId = orgId, RoomId = room, RequestedBy = org.Owner, RequestedAt = requested.AddHours(-1),
                ClearedWorkspace = false, ForgotLearned = true, Messages = 2, Turns = 11,
                // Sent again by a delete asked for again: when is the record's own, and not part of the list.
                ResentAt = requested.AddMinutes(30),
            });
            await s.SaveChangesAsync();
        }

        var r = await f.Host.Scenario(s => { s.AsPerson(org.Admin); s.Get.Url("/api/admin/thread-deletions"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        var rows = json.RootElement.EnumerateArray().Where(e => e.GetProperty("roomId").GetGuid() == room).ToList();

        // Newest first; each row has exactly these properties, in this order, and no other.
        rows.Count.ShouldBe(2);
        foreach (var row in rows)
            row.EnumerateObject().Select(p => p.Name).ShouldBe(
                ["id", "orgId", "roomId", "requestedBy", "requestedAt", "completedAt", "clearedWorkspace", "forgotLearned", "messages", "turns"]);
        var (first, second) = (rows[0], rows[1]);
        first.GetProperty("id").GetGuid().ShouldBe(done);
        first.GetProperty("orgId").GetGuid().ShouldBe(orgId);
        first.GetProperty("requestedBy").GetGuid().ShouldBe(org.Starter);
        first.GetProperty("clearedWorkspace").GetRawText().ShouldBe("true");
        first.GetProperty("forgotLearned").GetRawText().ShouldBe("false");
        first.GetProperty("messages").GetRawText().ShouldBe("7");
        first.GetProperty("turns").GetRawText().ShouldBe("3");
        // The raw tokens: a time is ISO 8601 with its offset.
        first.GetProperty("requestedAt").GetRawText().ShouldBe("\"2026-11-13T10:30:15.123+02:00\"");
        first.GetProperty("completedAt").GetRawText().ShouldBe("\"2026-11-13T10:35:15.123+02:00\"");
        second.GetProperty("id").GetGuid().ShouldBe(unfinished);
        second.GetProperty("completedAt").GetRawText().ShouldBe("null");
        second.GetProperty("requestedBy").GetGuid().ShouldBe(org.Owner);
        second.GetProperty("clearedWorkspace").GetRawText().ShouldBe("false");
        second.GetProperty("forgotLearned").GetRawText().ShouldBe("true");
        second.GetProperty("messages").GetRawText().ShouldBe("2");
        second.GetProperty("turns").GetRawText().ShouldBe("11");
    }

    [Fact]
    public async Task a_failed_erase_commit_logs_no_store_text_and_finishes_when_tried_again()
    {
        var org = await OrgAsync();
        // The commit that completes the erase: it throws a ConcurrencyException whose text must not reach a log.
        f.CommitFailure.ArmCommit(u => u.AllChangedFor<ThreadDeletion>().Any(d => d.CompletedAt != null));

        var answer = await DeleteAsync(org.Starter, org.Thread, until: new FirstRetry());

        answer.Status.ShouldBe(202);
        f.CommitFailure.Fired.ShouldBe(1, "the commit that completes the erase was the one that failed");
        f.Logs.Entries.ShouldContain(e => e.Contains(" exception: ") && e.Contains(nameof(ThreadEraseFailedException)));
        f.Logs.Entries.ShouldContain(e => e.Contains($"Erasing deleted thread {org.Thread} failed on attempt 1"));
        f.Logs.Entries.ShouldNotContain(e => e.Contains("lost a race"));
        (await DeletionAsync(org.Thread))!.CompletedAt.ShouldBeNull();
        // Its messages were in that commit's outbox: the room was not told, and no sweep was scheduled. (In this room, which
        // is shared, not being deleted and has no checkpoints, those two are all the erase returns; the retry below sends them.)
        answer.Tracked.Sent.MessagesOf<LifecycleNotice>().ShouldBeEmpty("the failed attempt told no one");
        answer.Tracked.Scheduled.MessagesOf<SweepDeletedThread>().ShouldBeEmpty("the failed attempt scheduled no sweep");

        // Control: tried again, it finishes.
        await answer.Tracked.PlayScheduledMessagesAsync(Wait);
        (await DeletionAsync(org.Thread))!.CompletedAt.ShouldNotBeNull();
    }
}
