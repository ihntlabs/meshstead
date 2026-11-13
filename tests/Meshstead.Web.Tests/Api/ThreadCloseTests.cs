using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Meshstead.Turns;
using Npgsql;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Nothing writes to a closed thread: not a post, not a queued turn, not a late tool result, not a queued tool call; and a
/// write to a thread that does not exist starts no stream there. A thread is closed here by calling
/// <see cref="ThreadCloser.Close"/> in a session and saving, as deleting a chat does.
/// </summary>
[Collection("meshstead")]
public class ThreadCloseTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();

    public ValueTask DisposeAsync()
    {
        // Nothing a test held is left running into the next one.
        f.Tools.Held.Gate.Release();
        return ValueTask.CompletedTask;
    }

    private Task<Family> FamilyAsync(params string[] tools) => f.FamilyAsync(provider: "fake", tools: tools);

    private static readonly DateTimeOffset Now = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);

    private async Task CloseAsync(Guid thread, Guid by)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var stream = await session.Events.FetchForExclusiveWriting<ConversationThread>(thread);
        ThreadCloser.Close(stream, by, Now).ShouldBeTrue();
        await session.SaveChangesAsync();
    }

    private async Task PostAsync(Guid person, Guid thread, string text, int expect) =>
        await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(expect); });

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
    }

    private static async Task EventuallyAsync(Func<Task<bool>> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!await done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(25);
        }
    }

    /// <summary>
    /// The number of statements in this database that are waiting on a lock while touching the event streams table: the request
    /// held at the thread's stream row (<c>FetchForExclusiveWriting</c> locks that row), not any waiter there happens to be.
    /// </summary>
    private async Task<long> WaitingOnALockAsync()
    {
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock' and pid <> pg_backend_pid() and query ilike '%mt_streams%'", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private ExecuteTool CallFor(Guid thread, Guid room, Guid person, Guid turn, string tool, string callId) =>
        new(thread, turn, 1, new ToolCall(callId, tool, "{}"),
            new TurnContextWire(Guid.NewGuid(), room, thread, person, [person], "jules", turn), DateTimeOffset.UtcNow.AddMinutes(1));

    [Fact]
    public async Task the_close_event_is_stored_as_thread_closed()
    {
        // The stored name is what every chat deleted so far carries in its stream: it must not follow the type if it is renamed.
        var fam = await FamilyAsync();
        await CloseAsync(fam.GThread, fam.Jeff);

        var schema = f.Host.DocumentStore().Options.Events.DatabaseSchemaName;
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await using var read = new NpgsqlCommand(
            $"select type from {schema}.mt_events where stream_id = @s order by version desc limit 1", connection);
        read.Parameters.AddWithValue("s", fam.GThread);
        (await read.ExecuteScalarAsync()).ShouldBe("thread_closed");
    }

    [Fact]
    public async Task a_closed_thread_accepts_no_post()
    {
        var fam = await FamilyAsync();
        var other = await f.StartThreadAsync(fam.Jeff, fam.G, "Beside it");
        await CloseAsync(fam.GThread, fam.Jeff);

        await PostAsync(fam.Jeff, fam.GThread, "hello", expect: 404);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<MessagePosted>().ShouldBeEmpty();

        // Control: the thread beside it, in the same room, takes the post.
        await PostAsync(fam.Jeff, other, "hello", expect: 202);
        (await f.ThreadEventsAsync(other)).OfType<MessagePosted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_post_that_was_waiting_for_the_lock_when_the_thread_closed_is_refused()
    {
        var fam = await FamilyAsync();
        await using var holder = f.Host.DocumentStore().LightweightSession();
        var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);

        // The post passes its gate (the thread is still open) and then waits on the lock.
        var post = PostAsync(fam.Jeff, fam.GThread, "too late", expect: 404);
        await EventuallyAsync(async () => await WaitingOnALockAsync() > 0, "the post to wait for the thread's lock");

        ThreadCloser.Close(stream, fam.Jeff, Now).ShouldBeTrue();
        await holder.SaveChangesAsync();
        await post;

        (await f.ThreadEventsAsync(fam.GThread)).OfType<MessagePosted>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_closed_thread_cannot_be_read()
    {
        var fam = await FamilyAsync();
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "hello");
        await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "hello");
        await CloseAsync(fam.GThread, fam.Jeff);

        await f.MessagesAsync(fam.Jeff, fam.GThread, expect: 404);
        // Control: the thread that stays open is read.
        (await f.MessagesAsync(fam.Jeff, fam.PJThread)).Texts().ShouldBe(["hello"]);
    }

    [Fact]
    public async Task a_send_away_that_was_waiting_for_the_lock_when_the_thread_closed_appends_nothing()
    {
        var fam = await FamilyAsync();
        await using (var seed = f.Host.DocumentStore().LightweightSession())
        {
            seed.Events.Append(fam.GThread, new AgentEngaged("jules", fam.Jeff, Guid.NewGuid(), Now));
            await seed.SaveChangesAsync();
        }
        await using var holder = f.Host.DocumentStore().LightweightSession();
        var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);

        var sendAway = f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/threads/{fam.GThread}/agents/jules/send-away");
            s.StatusCodeShouldBe(404);
        });
        await EventuallyAsync(async () => await WaitingOnALockAsync() > 0, "the send-away to wait for the thread's lock");

        ThreadCloser.Close(stream, fam.Jeff, Now).ShouldBeTrue();
        await holder.SaveChangesAsync();
        await sendAway;

        (await f.ThreadEventsAsync(fam.GThread)).OfType<AgentDisengaged>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_send_away_that_was_waiting_for_the_lock_when_another_dismissed_the_agent_appends_nothing_and_tells_no_one()
    {
        var fam = await FamilyAsync();
        await using (var seed = f.Host.DocumentStore().LightweightSession())
        {
            seed.Events.Append(fam.GThread, new AgentEngaged("jules", fam.Jeff, Guid.NewGuid(), Now));
            await seed.SaveChangesAsync();
        }
        await using var holder = f.Host.DocumentStore().LightweightSession();
        var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);

        // Whether the agent is still listening is read under the lock: the send-away passes its gate (it is listening now), waits on
        // the lock, and by the time it has it the agent has gone.
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
        {
            var sendAway = f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Amanda);
                s.Post.Url($"/api/threads/{fam.GThread}/agents/jules/send-away");
                s.StatusCodeShouldBe(204);
            });
            await EventuallyAsync(async () => await WaitingOnALockAsync() > 0, "the send-away to wait for the thread's lock");

            stream.AppendOne(new AgentDisengaged("jules", DisengageReason.Dismissed, fam.Jeff, Now));
            await holder.SaveChangesAsync();
            await sendAway;
        }));

        var ended = (await f.ThreadEventsAsync(fam.GThread)).OfType<AgentDisengaged>().ShouldHaveSingleItem();
        ended.By.ShouldBe(fam.Jeff, "the dismissal that won the lock is the only one");
        tracked.Sent.MessagesOf<EngagementChanged>().ShouldBeEmpty("the send-away that changed nothing says nothing");
    }

    [Fact]
    public async Task an_outsider_is_refused_a_send_away_without_waiting_for_the_chats_lock()
    {
        // The gate decides before the lock is asked for: a caller who may not act never waits behind a turn holding the chat, so
        // the 404 comes back as fast as an absent chat's (no timing tells them the chat is there and busy). Gus is not in G.
        var fam = await FamilyAsync();
        await using var holder = f.Host.DocumentStore().LightweightSession();
        _ = await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);

        var refused = f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Url($"/api/threads/{fam.GThread}/agents/jules/send-away");
            s.StatusCodeShouldBe(404);
        });
        await EventuallyAsync(async () => refused.IsCompleted || await WaitingOnALockAsync() > 0, "the refusal, or a wait on the lock");

        refused.IsCompleted.ShouldBeTrue("the gate refuses before the lock is asked for");
        await holder.DisposeAsync();
        await refused;
    }

    /// <summary>
    /// A request that is refused at the gate while another session holds the chat's stream lock answers at once: it never asked for
    /// the lock. (The wait is for the refusal, or for a statement stuck on a lock, whichever comes first; the assertion is the refusal.)
    /// </summary>
    private async Task AssertRefusedWithoutTheLockAsync(Guid thread, Action<Alba.Scenario> request)
    {
        await using var holder = f.Host.DocumentStore().LightweightSession();
        _ = await holder.Events.FetchForExclusiveWriting<ConversationThread>(thread);

        var refused = f.Host.Scenario(request);
        await EventuallyAsync(async () => refused.IsCompleted || await WaitingOnALockAsync() > 0, "the refusal, or a wait on the lock");

        refused.IsCompleted.ShouldBeTrue("the gate refuses before the lock is asked for");
        await holder.DisposeAsync();
        await refused;
    }

    [Fact]
    public async Task an_outsider_is_refused_a_post_without_waiting_for_the_chats_lock()
    {
        // Gus is a guest of the org and not in G: the 404 comes back as fast as an absent chat's.
        var fam = await FamilyAsync();

        await AssertRefusedWithoutTheLockAsync(fam.GThread, s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new { text = "hello" }).ToUrl($"/api/threads/{fam.GThread}/messages");
            s.StatusCodeShouldBe(404);
        });

        (await f.ThreadEventsAsync(fam.GThread)).OfType<MessagePosted>().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("an outsider", 404)]
    [InlineData("a member who may not delete it", 403)]
    public async Task a_caller_who_may_not_delete_a_chat_is_refused_without_waiting_for_the_chats_lock(string who, int expected)
    {
        // Gus is not in G. Amanda is: but she did not start this chat, does not own G and is not an admin. The member's refusal comes
        // after the starter is read and before the lock: a caller who may not delete never queues behind a turn holding the chat.
        var fam = await FamilyAsync();
        var person = who == "an outsider" ? fam.Gus : fam.Amanda;

        await AssertRefusedWithoutTheLockAsync(fam.GThread, s =>
        {
            s.AsPerson(person);
            s.Delete.Url($"/api/threads/{fam.GThread}");
            s.StatusCodeShouldBe(expected);
        });

        await using var q = f.Query();
        (await q.LoadAsync<ThreadDeletion>(fam.GThread)).ShouldBeNull();
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadClosed>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_post_that_was_waiting_for_the_lock_when_an_agent_started_listening_is_planned_with_that_agent_listening()
    {
        var fam = await FamilyAsync();
        await using var holder = f.Host.DocumentStore().LightweightSession();
        var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);

        // Who answers is decided from the thread as it is under the lock (the gate checks only that the chat is open and the caller in it).
        // The post passes its gate while nobody is listening, waits on the lock, and by the time it has it jules is: a plain message
        // that names nobody then gets jules's optional turn. A plan from the thread as the gate saw it would queue none.
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
        {
            var post = f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Amanda);
                s.Post.Json(new { text = "that makes sense, thanks" }).ToUrl($"/api/threads/{fam.GThread}/messages");
                s.StatusCodeShouldBe(202);
            });
            await EventuallyAsync(async () => await WaitingOnALockAsync() > 0, "the post to wait for the thread's lock");

            stream.AppendOne(new AgentEngaged("jules", fam.Jeff, Guid.NewGuid(), f.Clock.GetUtcNow()));
            await holder.SaveChangesAsync();
            await post;
        }));

        var events = await f.ThreadEventsAsync(fam.GThread);
        var posted = events.OfType<MessagePosted>().ShouldHaveSingleItem();
        var queued = events.OfType<TurnQueued>().ShouldHaveSingleItem();
        (queued.Agent, queued.Mode, queued.TriggerMessageId).ShouldBe(("jules", TurnMode.Optional, posted.MessageId));
        tracked.Sent.MessagesOf<BroadcastMessage>().ShouldHaveSingleItem().MessageId.ShouldBe(posted.MessageId);
    }

    [Theory]
    [InlineData("the one who asked", 202)]
    [InlineData("another admin of the org", 202)]
    [InlineData("the chat's starter, who did not ask", 404)]
    public async Task a_delete_that_waited_for_the_lock_while_another_deleted_the_chat_answers_as_that_delete_did(string who, int expected)
    {
        var fam = await FamilyAsync();
        var otherAdmin = (await f.AddPersonAsync(fam.Jeff, "Other admin", Meshstead.Orgs.OrgRole.Admin)).PersonId;
        // Amanda started this chat, so she passes the gate; Jeff (an admin) is the one whose delete wins.
        var thread = await f.StartThreadAsync(fam.Amanda, fam.G, "Amanda's chat");
        var caller = who switch { "the one who asked" => fam.Jeff, "another admin of the org" => otherAdmin, _ => fam.Amanda };
        await using var holder = f.Host.DocumentStore().LightweightSession();
        var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(thread);

        // The delete passes its gate (the chat is open and has no record) and waits on the lock. By the time it has the lock the
        // other delete's close and record are committed, and the record is as the race leaves it: unfinished, its erase not yet run. The
        // loser answers from that record, as it did, and sends nothing (the winner's erase is the one that runs).
        (int Status, string Body) answer = (0, "");
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
        {
            var deleting = f.Host.Scenario(s => { s.AsPerson(caller); s.Delete.Url($"/api/threads/{thread}"); s.IgnoreStatusCode(); });
            await EventuallyAsync(async () => await WaitingOnALockAsync() > 0, "the delete to wait for the thread's lock");

            ThreadCloser.Close(stream, fam.Jeff, Now).ShouldBeTrue();
            var org = (await holder.LoadAsync<ConversationThread>(thread))!;
            holder.Insert(new ThreadDeletion
            {
                Id = thread, OrgId = org.OrgId, RoomId = org.RoomId, RequestedBy = fam.Jeff, RequestedAt = Now.AddMinutes(-1), CompletedAt = null,
            });
            await holder.SaveChangesAsync();
            var result = await deleting;
            answer = (result.Context.Response.StatusCode, await result.ReadAsTextAsync());
        }));

        answer.Status.ShouldBe(expected);
        if (expected == 202)
        {
            var view = JsonSerializer.Deserialize<ThreadDeletionView>(answer.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web)).ShouldNotBeNull();
            view.ShouldBe(new ThreadDeletionView(thread, Now.AddMinutes(-1), null), "the answer is the winner's record, as it stood: unfinished");
        }
        else answer.Body.ShouldBe("");
        tracked.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty("the record is unfinished, and still the delete that waited stored and sent nothing: the winner's erase is the one that runs");
        await using var q = f.Query();
        (await q.Query<ThreadDeletion>().CountAsync()).ShouldBe(1);
        (await q.LoadAsync<ThreadDeletion>(thread))!.RequestedBy.ShouldBe(fam.Jeff);
    }

    [Fact]
    public async Task a_delete_that_waited_for_the_lock_when_the_chat_was_closed_another_way_is_refused_and_stores_nothing()
    {
        var fam = await FamilyAsync();
        await using var holder = f.Host.DocumentStore().LightweightSession();
        var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);

        // Closed with no deletion record (the gate checks only that it is open): there is nothing for the waiting delete to close or to record.
        (int Status, string Body) answer = (0, "");
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
        {
            var deleting = f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/threads/{fam.GThread}"); s.IgnoreStatusCode(); });
            await EventuallyAsync(async () => await WaitingOnALockAsync() > 0, "the delete to wait for the thread's lock");

            ThreadCloser.Close(stream, fam.Jeff, Now).ShouldBeTrue();
            await holder.SaveChangesAsync();
            var result = await deleting;
            answer = (result.Context.Response.StatusCode, await result.ReadAsTextAsync());
        }));

        answer.Status.ShouldBe(404);
        answer.Body.ShouldBe("");
        tracked.Sent.MessagesOf<DeleteThread>().ShouldBeEmpty();
        await using var q = f.Query();
        (await q.Query<ThreadDeletion>().CountAsync()).ShouldBe(0);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadClosed>().ShouldHaveSingleItem("only the one that closed it");
    }

    [Fact]
    public async Task deleting_a_chat_stops_its_running_turn_and_drops_the_late_result()
    {
        var fam = await FamilyAsync("held_tool");
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "held_tool", "{}")]));
        f.Model.Reply = _ => "all done";
        await PostAsync(fam.Jeff, fam.GThread, "@jules run it", expect: 202);
        await f.Tools.Held.Gate.WaitForStartsAsync(1);
        var turn = (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStepDecided>().ShouldHaveSingleItem().TurnId;

        await CloseAsync(fam.GThread, fam.Jeff);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnFailed>().ShouldHaveSingleItem().ShouldBe(new TurnFailed(turn, "chat-deleted"));

        // The tool finishes after the thread is gone: its result is dropped.
        f.Tools.Held.Gate.Release();
        await EventuallyAsync(() => Task.FromResult(f.Logs.Entries.Any(e =>
            e.Contains($"Result for call c1 of turn {turn} came when the call was not open; dropping it."))), "the late result to be dropped");
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ToolCallCompleted>().ShouldBeEmpty();
        events.OfType<MessagePosted>().Where(m => m.AuthorKind == AuthorKind.Agent).ShouldBeEmpty();
        (await RecordAsync(turn)).Status.ShouldBe(TurnStatus.Failed);

        // Control: the same call, in a thread that stays open, has its reply appended.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "held_tool", "{}")]));
        f.Model.Reply = _ => "all done";
        await PostAsync(fam.Jeff, fam.PJThread, "run it", expect: 202);
        await EventuallyAsync(async () => (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().Any(), "the control's result");
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldContain("held");
    }

    [Fact]
    public async Task a_write_to_a_closed_thread_writes_nothing_whatever_its_guard_says()
    {
        var fam = await FamilyAsync();
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();
        var turn = Guid.NewGuid();
        var before = (await f.ThreadEventsAsync(fam.GThread)).Count;

        // Control: an open thread takes the write.
        (await writer.WriteAsync(fam.PJThread, turn, _ => true, w => { w.Stream.AppendOne(new TurnPassed(turn)); return ValueTask.CompletedTask; }, CancellationToken.None))
            .ShouldBeTrue();
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnPassed>().ShouldHaveSingleItem();

        await CloseAsync(fam.GThread, fam.Jeff);
        var closed = (await f.ThreadEventsAsync(fam.GThread)).Count;
        var guardAsked = false;
        (await writer.WriteAsync(fam.GThread, turn, _ => { guardAsked = true; return true; },
            w => { w.Stream.AppendOne(new TurnPassed(turn)); return ValueTask.CompletedTask; }, CancellationToken.None)).ShouldBeFalse();

        guardAsked.ShouldBeFalse();
        (await f.ThreadEventsAsync(fam.GThread)).Count.ShouldBe(closed);
        closed.ShouldBe(before + 1, "only the close itself was added");
    }

    [Fact]
    public async Task a_thread_write_that_waited_for_the_lock_when_the_thread_closed_writes_nothing()
    {
        // Whether the thread is closed is read under its lock: the write asks for the lock while the thread is open, waits, and
        // by the time it has it the thread is closed.
        var fam = await FamilyAsync();
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();
        var turn = Guid.NewGuid();
        await using var holder = f.Host.DocumentStore().LightweightSession();
        var stream = await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);

        var written = false;
        var write = writer.WriteThreadAsync(fam.GThread,
            w => { written = true; w.Stream.AppendOne(new TurnPassed(turn)); return ValueTask.CompletedTask; }, CancellationToken.None);
        await EventuallyAsync(async () => write.IsCompleted || await WaitingOnALockAsync() > 0, "the thread write to wait for the thread's lock");
        write.IsCompleted.ShouldBeFalse("the write waits for the thread's lock");

        ThreadCloser.Close(stream, fam.Jeff, Now).ShouldBeTrue();
        await holder.SaveChangesAsync();

        (await write).ShouldBeFalse();
        written.ShouldBeFalse();
        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnPassed>().ShouldBeEmpty();
        events.OfType<ThreadClosed>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_queued_turn_for_a_closed_thread_never_starts()
    {
        var fam = await FamilyAsync();
        var open = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "@jules hi");
        var closed = await f.SeedMessageAsync(fam.GThread, fam.Jeff, "@jules hi");
        await CloseAsync(fam.GThread, fam.Jeff);

        // The turn that was queued behind the close finds its thread closed and ends there.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .InvokeMessageAndWaitAsync(new RunTurn(fam.GThread, closed, "jules", TurnMode.Required));
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().ShouldBeEmpty();

        // Control: the same start, in a thread that is open, begins its turn.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .InvokeMessageAndWaitAsync(new RunTurn(fam.PJThread, open, "jules", TurnMode.Required));
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStarted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_write_to_a_missing_thread_starts_no_stream()
    {
        var writer = f.Host.Services.GetRequiredService<TurnWriter>();
        var thread = Guid.NewGuid();
        var turn = Guid.NewGuid();

        // A guard that passes: only the missing thread stops the write.
        (await writer.WriteAsync(thread, turn, _ => true, w => { w.Stream.AppendOne(new TurnPassed(turn)); return ValueTask.CompletedTask; }, CancellationToken.None))
            .ShouldBeFalse();

        await using var q = f.Query();
        (await q.Events.FetchStreamStateAsync(thread)).ShouldBeNull();
    }

    [Fact]
    public async Task a_tool_call_queued_before_the_close_never_runs()
    {
        var fam = await FamilyAsync("write_tool");
        var (closedTurn, openTurn) = (Guid.NewGuid(), Guid.NewGuid());
        await CloseAsync(fam.GThread, fam.Jeff);

        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .InvokeMessageAndWaitAsync(CallFor(fam.GThread, fam.G, fam.Jeff, closedTurn, "write_tool", "c1"));

        f.Tools.Write.Runs.ShouldBe(0);
        tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldBeEmpty();
        await using (var q = f.Query()) (await q.LoadAsync<ToolRun>($"{closedTurn:N}:c1")).ShouldBeNull();

        // Control: the same call for an open thread runs, and is claimed.
        var control = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .InvokeMessageAndWaitAsync(CallFor(fam.PJThread, fam.PJ, fam.Jeff, openTurn, "write_tool", "c1"));
        f.Tools.Write.Runs.ShouldBe(1);
        control.Sent.AllMessages().Concat(control.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldHaveSingleItem();
        await using (var q = f.Query()) (await q.LoadAsync<ToolRun>($"{openTurn:N}:c1")).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_tool_call_for_a_thread_that_never_existed_never_runs()
    {
        var fam = await FamilyAsync("write_tool");
        var (missingThread, turn) = (Guid.NewGuid(), Guid.NewGuid());

        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .InvokeMessageAndWaitAsync(CallFor(missingThread, fam.G, fam.Jeff, turn, "write_tool", "c1"));

        f.Tools.Write.Runs.ShouldBe(0);
        tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().ShouldBeEmpty();
        await using var q = f.Query();
        (await q.LoadAsync<ToolRun>($"{turn:N}:c1")).ShouldBeNull();
        (await q.Events.FetchStreamStateAsync(missingThread)).ShouldBeNull();
    }

    [Fact]
    public async Task the_starter_is_read_from_the_first_event_when_the_snapshot_predates_it()
    {
        var fam = await FamilyAsync();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            // The snapshot as an older version stored it: no StartedBy.
            var old = (await session.LoadAsync<ConversationThread>(fam.GThread))!;
            old.StartedBy = null;
            session.Store(old);
            await session.SaveChangesAsync();
        }

        await using var q = f.Query();
        var thread = (await q.LoadAsync<ConversationThread>(fam.GThread))!;
        thread.StartedBy.ShouldBeNull();
        (await ThreadStarter.OfAsync(q, thread, CancellationToken.None)).ShouldBe(fam.Jeff);

        // A snapshot that has it is believed, with no read of the stream.
        var amanda = new ConversationThread { Id = Guid.NewGuid(), StartedBy = fam.Amanda };
        (await ThreadStarter.OfAsync(q, amanda, CancellationToken.None)).ShouldBe(fam.Amanda);
    }
}
