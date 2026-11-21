using Marten.Exceptions;
using JasperFx;
using Meshstead.Rooms;
using Meshstead.Turns;
using Npgsql;
using Wolverine;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A database blip (a dropped connection, a timeout) never kills a turn. Before the model call the whole step runs again
/// (Wolverine's rule, Program.cs), so the model is still called once; after it, the turn's own commit is retried
/// (<see cref="CommitRetry"/>), so the reply is not bought twice. A failure that is not transient is never retried: the
/// step goes to the error queue on its first attempt, as before.
/// </summary>
[Collection("meshstead")]
public class DatabaseBlipTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Posts and waits for the turn, retries and failures included (a tracked session would otherwise throw on them).</summary>
    private Task<ITrackedSession> PostAsync(Guid person, Guid thread, string text) =>
        f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync(
            (Func<Wolverine.IMessageContext, Task>)(async _ =>
                await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); })));

    private async Task ShouldHaveAnsweredAsync(Guid thread, string reply)
    {
        var events = await f.ThreadEventsAsync(thread);
        events.OfType<TurnFailed>().ShouldBeEmpty();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        (await f.AgentMessagesAsync(thread)).Select(m => m.Text).ShouldBe([reply]);
    }

    /// <summary>Wolverine's lines for a failed attempt of a message, at <paramref name="level"/>.</summary>
    private IEnumerable<string> FailedAttempts(string level) =>
        f.Logs.Entries.Where(e => e.StartsWith(level + " ", StringComparison.Ordinal) && e.Contains("Failed to process message", StringComparison.Ordinal));

    /// <summary>Waits for <paramref name="what"/> to become true, up to a deadline, instead of racing it.</summary>
    private static async Task EventuallyAsync(Func<Task<bool>> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!await done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(25);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // as Marten throws it: its own exception, with Npgsql's inside
    public async Task a_blip_before_the_model_call_runs_the_step_again_and_the_turn_answers(bool wrappedByMarten)
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "made it";
        Exception blip = wrappedByMarten ? new MartenCommandException(null, DatabaseBlips.Transient()) : DatabaseBlips.Transient();
        // The step's first look-up of its provider (in production, a read of its stored key) meets the blip.
        f.Blips.FailLookup(1, blip);

        var tracked = await PostAsync(fam.Jeff, fam.GThread, "@jules hello?");

        f.Blips.Lookups.ShouldBe(2, "the step ran again");
        f.Model.Calls.Count.ShouldBe(1, "the model was called once");
        await ShouldHaveAnsweredAsync(fam.GThread, "made it");
        tracked.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
        // The attempt that met the blip was logged, and not as an error: it was retried a moment later.
        FailedAttempts("Warning").ShouldHaveSingleItem().ShouldContain(nameof(DecideNext));
        FailedAttempts("Error").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("unique")]
    [InlineData("bug")]
    public async Task a_failure_that_is_not_a_blip_is_not_retried(string kind)
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Blips.FailLookup(1, kind == "unique" ? DatabaseBlips.UniqueViolation() : new InvalidOperationException("Test: a bug"));

        var tracked = await PostAsync(fam.Jeff, fam.GThread, "@jules hello?");

        f.Blips.Lookups.ShouldBe(1, "the step was not run again");
        f.Model.Calls.ShouldBeEmpty();
        tracked.MovedToErrorQueue.MessagesOf<DecideNext>().ShouldHaveSingleItem();
        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnCompleted>().ShouldBeEmpty();
        // Going to the error queue is still an error in the log. Wolverine records the error-queue move on the
        // tracked session a moment before it writes this line, so the session being done is not proof the line
        // exists yet: wait for the line itself.
        await EventuallyAsync(() => Task.FromResult(f.Logs.Entries.Any(e =>
            e.StartsWith("Error ", StringComparison.Ordinal) && e.Contains("was moved to the error queue", StringComparison.Ordinal))),
            "the error-queue move to be logged as an error");
    }

    [Fact]
    public async Task a_blip_while_the_prompt_is_read_runs_the_step_again_rather_than_failing_the_turn()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "made it";
        // Inside the step's catch for the model call, which would fail the turn for anything it did not let go.
        f.Blips.FailRead(1, DatabaseBlips.Transient());

        await PostAsync(fam.Jeff, fam.GThread, "@jules hello?");

        f.Blips.Reads.ShouldBe(2, "the step ran again");
        f.Model.Calls.Count.ShouldBe(1);
        await ShouldHaveAnsweredAsync(fam.GThread, "made it");
    }

    [Fact]
    public async Task a_blip_before_the_summary_call_runs_the_summary_again_rather_than_going_on_without_it()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.SetContextWindowAsync(1_000);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep("SUMMARY-ONE"), new FakeStep("answer"));
        // Look-ups: the step's own (1), then the summarizer's (2), inside the summary's catch, which would otherwise go on
        // without a summary; then the summary again (3) and the step after it (4).
        f.Blips.FailLookup(2, DatabaseBlips.Transient());

        await PostAsync(fam.Jeff, fam.GThread, "@jules what now?");

        f.Blips.Lookups.ShouldBe(4);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem().Text.ShouldBe("SUMMARY-ONE");
        f.Model.Calls.Count.ShouldBe(2, "one summary call and one answer");
        await ShouldHaveAnsweredAsync(fam.GThread, "answer");
    }

    [Fact]
    public async Task a_blip_on_the_reply_commit_retries_the_commit_and_the_model_is_called_once()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Reply = _ => "worth keeping";
        f.CommitFailure.Arm(e => e is TurnCompleted, DatabaseBlips.Transient);

        await PostAsync(fam.Jeff, fam.GThread, "@jules hello?");

        f.CommitFailure.Fired.ShouldBe(1);
        f.Model.Calls.Count.ShouldBe(1, "the reply was not bought again");
        f.Blips.Lookups.ShouldBe(1, "the step itself did not run again");
        await ShouldHaveAnsweredAsync(fam.GThread, "worth keeping");
    }

    [Fact]
    public void a_blip_that_does_not_clear_is_tried_five_times_in_all_and_then_goes_to_the_error_queue()
    {
        // The rule itself, attempt by attempt: what Wolverine does after the n-th failed attempt. No wall time is spent.
        var rule = f.Host.Services.GetRequiredService<HandlerGraph>().Failures.Single(r => r.Match.Description == "a transient database fault");
        string After(int attempts)
        {
            rule.TryCreateContinuation(DatabaseBlips.Transient(), new Envelope { Attempts = attempts }, out var next).ShouldBeTrue();
            return next.ToString()!;
        }

        Enumerable.Range(1, 5).Select(After).ShouldBe(
            ["Retry Now", "Retry Now", "Schedule Retry in 5 seconds", "Schedule Retry in 30 seconds", "Move to Error Queue"]);
    }

    public static TheoryData<string, Exception, bool> Faults => new()
    {
        { "a command timeout", DatabaseBlips.Transient(), true },
        { "a dropped connection", new NpgsqlException("Test: lost", new IOException("Test: reset")), true },
        { "a deadlock", new PostgresException("Test", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected), true },
        { "a blip as Marten wraps it", new MartenCommandException(null, DatabaseBlips.Transient()), true },
        { "a blip two levels down", new InvalidOperationException("Test", new MartenCommandException(null, DatabaseBlips.Transient())), true },
        { "a blip in an aggregate", new AggregateException(new InvalidOperationException("Test"), DatabaseBlips.Transient()), true },
        { "a unique constraint", DatabaseBlips.UniqueViolation(), false },
        { "a unique constraint as Marten wraps it", new MartenCommandException(null, DatabaseBlips.UniqueViolation()), false },
        { "a syntax error", new PostgresException("Test", "ERROR", "ERROR", PostgresErrorCodes.SyntaxError), false },
        { "a lost optimistic race", new ConcurrencyException("Test", null), false },
        { "a cancellation", new OperationCanceledException("Test"), false },
        { "a cancellation that surfaced inside Npgsql's error", new NpgsqlException("Test", new OperationCanceledException("Test")), false },
        // A cancellation is never a blip, even with one inside it: the step's own timeout, or Wolverine's, firing during a read.
        { "a cancellation with a blip inside it", new OperationCanceledException("Test", DatabaseBlips.Transient()), false },
        { "a cancellation with a blip inside it, as Marten wraps it",
            new MartenCommandException(null, new OperationCanceledException("Test", DatabaseBlips.Transient())), false },
        { "a bug", new InvalidOperationException("Test"), false },
    };

    [Theory]
    [MemberData(nameof(Faults))]
    public void only_a_transient_database_fault_counts_as_a_blip(string what, Exception e, bool transient) =>
        DatabaseFaults.IsTransient(e).ShouldBe(transient, what);
}
