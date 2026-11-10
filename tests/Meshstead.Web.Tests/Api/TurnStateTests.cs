using JasperFx.Events;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// What the turn step events project: the turn's record, the step record per step with calls, and the
/// thread's pending approvals. Events go straight onto the thread stream, as in <see cref="TurnClaimTests"/>.
/// </summary>
[Collection("meshstead")]
public class TurnStateTests(MeshsteadFixture f) : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);

    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task AppendAsync(Guid thread, params object[] events)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, events);
        await session.SaveChangesAsync();
    }

    private static TurnStarted Start(Guid turn, Guid person, bool plainly = false) =>
        new(turn, person, "jules", Guid.NewGuid(), TurnMode.Required, T0, plainly);

    private static RequestedCall Call(string id) => new(id, "read_file", "{\"path\":\"a\"}");

    private static TurnStepDecided Decide(Guid turn, int step, TokenUsage? usage = null, DateTimeOffset? at = null, params RequestedCall[] calls) =>
        new(turn, step, Guid.NewGuid(), "jules", null, [.. calls], usage, [], at ?? T0);

    private static ApprovalRequested Request(Guid turn, int step, string callId, Guid owner, DateTimeOffset expires) =>
        new(turn, step, callId, "jules", "write_file", "{}", owner, "room:x", [owner], ["private"], "writes", expires, T0);

    private static ApprovalDecided Decided(Guid turn, int step, string callId, bool granted, Guid by) =>
        new(turn, step, callId, granted, by, null, granted ? "granted" : "denied", T0.AddMinutes(1));

    private async Task<T?> LoadAsync<T>(object id) where T : class
    {
        await using var q = f.Query();
        return id switch
        {
            Guid g => await q.LoadAsync<T>(g),
            string s => await q.LoadAsync<T>(s),
            _ => throw new ArgumentException("id"),
        };
    }

    [Fact]
    public async Task a_step_with_calls_projects_a_step_record_and_open_calls()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        await AppendAsync(fam.GThread, Start(turn, fam.Jeff, plainly: true), Decide(turn, 1, null, T0.AddSeconds(5), Call("c1"), Call("c2")));

        await using var q = f.Query();
        var stream = await q.Events.FetchStreamAsync(fam.GThread);
        var version = stream.Single(e => e.Data is TurnStepDecided).Version;

        var step = (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(turn, 1))).ShouldNotBeNull();
        step.Id.ShouldBe($"{turn:N}:1");
        step.ThreadId.ShouldBe(fam.GThread);
        step.TurnId.ShouldBe(turn);
        step.Step.ShouldBe(1);
        step.Agent.ShouldBe("jules");
        step.Calls.Select(c => (c.CallId, c.Tool, c.State)).ShouldBe([("c1", "read_file", StepCallState.Running), ("c2", "read_file", StepCallState.Running)]);
        step.Version.ShouldBe(version);

        var record = (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
        record.Speaker.ShouldBe(fam.Jeff);
        record.NamedPlainly.ShouldBeTrue();
        record.Step.ShouldBe(1);
        record.OpenCalls.Select(c => c.CallId).ShouldBe(["c1", "c2"]);
        record.OpenCalls.ShouldAllBe(c => c.Step == 1 && c.Tool == "read_file" && c.ArgumentsJson == "{\"path\":\"a\"}" && !c.AwaitingApproval);
        record.CallIds.ShouldBe(["c1", "c2"]);
        record.LastActivityAt.ShouldBe(T0.AddSeconds(5));
    }

    [Fact]
    public async Task completing_a_call_fills_it_in_and_closes_it()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        var sharedWith = Guid.NewGuid();
        await AppendAsync(fam.GThread, Start(turn, fam.Jeff), Decide(turn, 1, null, null, Call("c1"), Call("c2")),
            new ToolCallCompleted(turn, 1, "c1", ToolOutcome.Succeeded, "out", "room:x", ["private"], [sharedWith], true, true, T0.AddSeconds(9)));

        await using var q = f.Query();
        var step = (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(turn, 1))).ShouldNotBeNull();
        // Later events must not move the version: it is where the step was decided.
        step.Version.ShouldBe((await q.Events.FetchStreamAsync(fam.GThread)).Single(e => e.Data is TurnStepDecided).Version);
        var c1 = step.Calls.Single(c => c.CallId == "c1");
        c1.State.ShouldBe(StepCallState.Done);
        c1.Outcome.ShouldBe(ToolOutcome.Succeeded);
        c1.Content.ShouldBe("out");
        c1.Scope.ShouldBe("room:x");
        c1.Tags.ShouldBe(["private"]);
        c1.SharedWith.ShouldBe([sharedWith]);
        c1.GuestVisible.ShouldBeTrue();
        c1.Truncated.ShouldBeTrue();
        var c2 = step.Calls.Single(c => c.CallId == "c2");
        c2.State.ShouldBe(StepCallState.Running);
        c2.Outcome.ShouldBeNull();

        var record = (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
        record.OpenCalls.Select(c => c.CallId).ShouldBe(["c2"]);
        record.CallIds.ShouldBe(["c1", "c2"]);
        record.LastActivityAt.ShouldBe(T0.AddSeconds(9));
    }

    [Fact]
    public async Task a_final_step_projects_no_step_record()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        await AppendAsync(fam.GThread, Start(turn, fam.Jeff), Decide(turn, 1));

        (await LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(turn, 1))).ShouldBeNull();
        var record = (await LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
        record.ProviderCalls.ShouldBe(1);
        record.Step.ShouldBe(1);
        record.OpenCalls.ShouldBeEmpty();
        // A retry of a later step is no document either.
        await AppendAsync(fam.GThread, new TurnStepRetried(turn, 2, 1, "rate-limited", T0.AddSeconds(3)));
        (await LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(turn, 2))).ShouldBeNull();
    }

    [Fact]
    public async Task usage_adds_up_on_the_turn_record()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        await AppendAsync(fam.GThread, Start(turn, fam.Jeff),
            Decide(turn, 1, new TokenUsage("fake", "m", 120, 7, 100), null, Call("c1")),
            new ToolCallCompleted(turn, 1, "c1", ToolOutcome.Succeeded, "out", "room:x", [], [], false, false, T0),
            Decide(turn, 2, new TokenUsage("fake", "m", 300, 20, null)));

        await using var q = f.Query();
        var record = (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
        record.InputTokens.ShouldBe(420);
        record.OutputTokens.ShouldBe(27);
        record.CachedInputTokens.ShouldBe(100);
        record.ProviderCalls.ShouldBe(2);
        record.Step.ShouldBe(2);
        (await q.LoadAsync<ConversationThread>(fam.GThread)).ShouldNotBeNull().LastInputTokens["jules"].ShouldBe(300);
    }

    [Fact]
    public async Task a_retry_moves_the_last_activity_and_nothing_else()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        await AppendAsync(fam.GThread, Start(turn, fam.Jeff), Decide(turn, 1, new TokenUsage("fake", "m", 10, 1, null), null, Call("c1")));
        var before = (await LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();

        var later = T0.AddMinutes(3);
        await AppendAsync(fam.GThread, new TurnStepRetried(turn, 2, 1, "rate-limited", later));

        var after = (await LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
        after.LastActivityAt.ShouldBe(later);
        before.LastActivityAt.ShouldNotBe(later);
        after.Step.ShouldBe(1);
        after.ProviderCalls.ShouldBe(1);
        after.InputTokens.ShouldBe(10);
        after.Status.ShouldBe(TurnStatus.Started);
        after.OpenCalls.Select(c => c.CallId).ShouldBe(["c1"]);
        after.CallIds.ShouldBe(["c1"]);
    }

    [Fact]
    public async Task parking_frees_the_thread_and_resuming_takes_it_back()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        await AppendAsync(fam.GThread, Start(turn, fam.Jeff), Decide(turn, 1, null, null, Call("c1")));
        (await LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBe(turn);

        await AppendAsync(fam.GThread, new TurnParked(turn, T0.AddMinutes(1)));
        (await LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBeNull();
        (await LoadAsync<TurnRecord>(turn))!.Status.ShouldBe(TurnStatus.AwaitingApproval);

        var resumedAt = T0.AddMinutes(9);
        await AppendAsync(fam.GThread, new TurnResumed(turn, resumedAt));
        (await LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBe(turn);
        var record = (await LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
        record.Status.ShouldBe(TurnStatus.Started);
        record.LastActivityAt.ShouldBe(resumedAt);
    }

    [Fact]
    public async Task parking_one_turn_leaves_another_active_turn_alone()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var parked = Guid.NewGuid();
        var running = Guid.NewGuid();
        // The running turn holds the thread; a stray park of some other turn must not free it.
        await AppendAsync(fam.GThread, Start(running, fam.Jeff), new TurnParked(parked, T0));

        (await LoadAsync<ConversationThread>(fam.GThread))!.ActiveTurn.ShouldBe(running);
    }

    [Fact]
    public async Task an_approval_request_sits_on_the_thread_until_decided()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        var expires = T0.AddHours(1);
        await AppendAsync(fam.GThread, Start(turn, fam.Jeff), Decide(turn, 1, null, null, Call("c1"), Call("c2")), Request(turn, 1, "c1", fam.Jeff, expires));

        await using (var q = f.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(fam.GThread)).ShouldNotBeNull();
            var pending = thread.PendingApprovals.ShouldHaveSingleItem();
            pending.Key.ShouldBe(TurnStepRecord.CallKey(turn, "c1"));
            pending.Key.ShouldBe($"{turn:N}:c1");
            pending.Value.TurnId.ShouldBe(turn);
            pending.Value.Step.ShouldBe(1);
            pending.Value.CallId.ShouldBe("c1");
            pending.Value.Agent.ShouldBe("jules");
            pending.Value.Tool.ShouldBe("write_file");
            pending.Value.Owner.ShouldBe(fam.Jeff);
            pending.Value.Target.ShouldBe("room:x");
            pending.Value.Audience.ShouldBe([fam.Jeff]);
            pending.Value.SourceTags.ShouldBe(["private"]);
            pending.Value.Reason.ShouldBe("writes");
            pending.Value.RequestedAt.ShouldBe(T0);
            pending.Value.ExpiresAt.ShouldBe(expires);

            var record = (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
            var c1 = record.OpenCalls.Single(c => c.CallId == "c1");
            c1.AwaitingApproval.ShouldBeTrue();
            c1.Owner.ShouldBe(fam.Jeff);
            c1.ExpiresAt.ShouldBe(expires);
            record.OpenCalls.Single(c => c.CallId == "c2").AwaitingApproval.ShouldBeFalse();
            var step = (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(turn, 1))).ShouldNotBeNull();
            step.Calls.Single(c => c.CallId == "c1").State.ShouldBe(StepCallState.AwaitingApproval);
            step.Calls.Single(c => c.CallId == "c2").State.ShouldBe(StepCallState.Running);
        }

        await AppendAsync(fam.GThread, Decided(turn, 1, "c1", granted: true, fam.Jeff));

        await using (var q = f.Query())
        {
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.PendingApprovals.ShouldBeEmpty();
            var record = (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
            var c1 = record.OpenCalls.Single(c => c.CallId == "c1");
            c1.AwaitingApproval.ShouldBeFalse();
            c1.Owner.ShouldBeNull();
            c1.ExpiresAt.ShouldBeNull();
            (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(turn, 1)))!.Calls.Single(c => c.CallId == "c1").State.ShouldBe(StepCallState.Running);
        }
    }

    [Fact]
    public async Task a_denied_approval_leaves_the_call_open_until_its_completion()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        await AppendAsync(fam.GThread, Start(turn, fam.Jeff), Decide(turn, 1, null, null, Call("c1")),
            Request(turn, 1, "c1", fam.Jeff, T0.AddHours(1)), Decided(turn, 1, "c1", granted: false, fam.Jeff));

        await using (var q = f.Query())
        {
            (await q.LoadAsync<ConversationThread>(fam.GThread))!.PendingApprovals.ShouldBeEmpty();
            var open = (await q.LoadAsync<TurnRecord>(turn))!.OpenCalls.ShouldHaveSingleItem();
            open.CallId.ShouldBe("c1");
            open.AwaitingApproval.ShouldBeTrue();
        }

        await AppendAsync(fam.GThread, new ToolCallCompleted(turn, 1, "c1", ToolOutcome.Denied, "denied", "room:x", [], [], false, false, T0.AddMinutes(2)));

        await using var q2 = f.Query();
        (await q2.LoadAsync<TurnRecord>(turn))!.OpenCalls.ShouldBeEmpty();
        var call = (await q2.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(turn, 1)))!.Calls.ShouldHaveSingleItem();
        call.State.ShouldBe(StepCallState.Done);
        call.Outcome.ShouldBe(ToolOutcome.Denied);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("completed")]
    [InlineData("passed")]
    public async Task a_finished_turn_takes_its_pending_approvals_with_it(string ending)
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        var other = Guid.NewGuid();
        await AppendAsync(fam.GThread,
            Start(turn, fam.Jeff), Decide(turn, 1, null, null, Call("c1"), Call("c2")),
            Request(turn, 1, "c1", fam.Jeff, T0.AddHours(1)), Request(turn, 1, "c2", fam.Jeff, T0.AddHours(1)),
            Start(other, fam.Amanda), Decide(other, 1, null, null, Call("c1")), Request(other, 1, "c1", fam.Amanda, T0.AddHours(1)));
        (await LoadAsync<ConversationThread>(fam.GThread))!.PendingApprovals.Count.ShouldBe(3);

        object end = ending switch
        {
            "failed" => new TurnFailed(turn, "interrupted"),
            "completed" => new TurnCompleted(turn),
            _ => new TurnPassed(turn),
        };
        await AppendAsync(fam.GThread, end);

        var thread = (await LoadAsync<ConversationThread>(fam.GThread)).ShouldNotBeNull();
        // Only the other turn's approval is left: ending one turn never touches another's.
        thread.PendingApprovals.Keys.ShouldBe([TurnStepRecord.CallKey(other, "c1")]);
    }

    [Fact]
    public async Task compacting_forgets_the_last_input_sizes_and_counts_on_the_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var turn = Guid.NewGuid();
        await AppendAsync(fam.GThread, Start(turn, fam.Jeff), Decide(turn, 1, new TokenUsage("fake", "m", 900, 5, null)));
        (await LoadAsync<ConversationThread>(fam.GThread))!.LastInputTokens["jules"].ShouldBe(900);

        await AppendAsync(fam.GThread, new ThreadCompacted(Guid.NewGuid(), fam.GThread, fam.G, Guid.NewGuid(), turn, "jules", [fam.Jeff], false, 3,
            "summary", [], new TokenUsage("fake", "m", 50, 10, 4), T0.AddMinutes(2)));

        await using var q = f.Query();
        (await q.LoadAsync<ConversationThread>(fam.GThread))!.LastInputTokens.ShouldBeEmpty();
        var record = (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
        record.Compactions.ShouldBe(1);
        record.InputTokens.ShouldBe(950);
        record.OutputTokens.ShouldBe(15);
        record.CachedInputTokens.ShouldBe(4);
        record.ProviderCalls.ShouldBe(1);
        record.LastActivityAt.ShouldBe(T0.AddMinutes(2));
    }
}
