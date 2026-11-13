using JasperFx.Events;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

/// <summary>Closing a thread ends what is running in it, in a fixed order, and only once (lifecycle design: deleting a chat).</summary>
public class ThreadCloserTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid Person = Guid.Parse("00000000-0000-0000-0000-00000000000a");

    private static ApprovalRequested Asked(Guid turn, string callId) =>
        new(turn, 1, callId, "jules", "write_tool", "{}", Person, $"room:{Guid.Empty}", [Person], [], "needs a person", T0.AddHours(1), T0);

    /// <summary>A thread built the way the projection builds it: from the events a stream of it would hold.</summary>
    private static ConversationThread Thread(params object[] events)
    {
        var thread = new ConversationThread { Id = Guid.NewGuid() };
        foreach (var e in events)
        {
            switch (e)
            {
                case TurnStarted x: thread.Apply(x); break;
                case TurnParked x: thread.Apply(x); break;
                case TurnWaiting x: thread.Apply(x); break;
                case ApprovalRequested x: thread.Apply(x); break;
                case TurnFailed x: thread.Apply(x); break;
                case ThreadClosed x: thread.Apply(x); break;
                default: throw new ArgumentException($"{e.GetType().Name} is not built here.");
            }
        }
        return thread;
    }

    private static TurnStarted Started(Guid turn) => new(turn, Person, "jules", Guid.NewGuid(), At: T0);

    private static TurnWaiting Waiting(Guid turn, Guid trigger, string agent, bool resume = false) =>
        new(turn, trigger, agent, TurnMode.Required, false, T0, resume);

    [Fact]
    public void closing_fails_the_active_turn_and_parked_turns_and_skips_the_waiting_ones()
    {
        var (active, parked, parkedTwice, waitingA, waitingB) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (triggerA, triggerB) = (Guid.NewGuid(), Guid.NewGuid());
        var thread = Thread(
            // Two turns parked on cards (one with two cards: it is failed once), then a third takes the thread.
            Started(parked), Asked(parked, "c1"), new TurnParked(parked, T0),
            Started(parkedTwice), Asked(parkedTwice, "c1"), Asked(parkedTwice, "c2"), new TurnParked(parkedTwice, T0),
            Started(active), Asked(active, "c9"),
            Waiting(waitingA, triggerA, "jules"), Waiting(waitingB, triggerB, "ada"));
        thread.ActiveTurn.ShouldBe(active);
        var stream = new StubEventStream<ConversationThread>(thread) { Id = thread.Id };
        var by = Guid.NewGuid();

        ThreadCloser.Close(stream, by, T0.AddDays(1)).ShouldBeTrue();

        stream.Events.Select(e => e.Data).ToList().ShouldBe(
        [
            new TurnFailed(active, "chat-deleted"),
            new TurnFailed(parked, "chat-deleted"),
            new TurnFailed(parkedTwice, "chat-deleted"),
            new TurnSkipped(waitingA, "jules", triggerA, "chat-deleted"),
            new TurnSkipped(waitingB, "ada", triggerB, "chat-deleted"),
            new ThreadClosed(by, T0.AddDays(1)),
        ]);
    }

    [Fact]
    public void a_parked_turn_waiting_to_carry_on_is_failed_not_skipped_because_it_ran()
    {
        var parked = Guid.NewGuid();
        var thread = Thread(Started(parked), new TurnParked(parked, T0), Waiting(parked, Guid.NewGuid(), "jules", resume: true));
        var stream = new StubEventStream<ConversationThread>(thread) { Id = thread.Id };

        ThreadCloser.Close(stream, Person, T0).ShouldBeTrue();

        stream.Events.Select(e => e.Data).ToList().ShouldBe([new TurnFailed(parked, "chat-deleted"), new ThreadClosed(Person, T0)]);
    }

    [Fact]
    public void an_idle_thread_is_only_closed()
    {
        var thread = Thread();
        var stream = new StubEventStream<ConversationThread>(thread) { Id = thread.Id };

        ThreadCloser.Close(stream, Person, T0).ShouldBeTrue();

        stream.Events.Select(e => e.Data).ToList().ShouldBe([new ThreadClosed(Person, T0)]);
    }

    [Fact]
    public void closing_twice_appends_nothing()
    {
        var active = Guid.NewGuid();
        var thread = Thread(Started(active));
        // The thread as the projection leaves it after a first close.
        thread.Apply(new TurnFailed(active, "chat-deleted"));
        thread.Apply(new ThreadClosed(Person, T0));
        var stream = new StubEventStream<ConversationThread>(thread) { Id = thread.Id };

        ThreadCloser.Close(stream, Person, T0.AddDays(1)).ShouldBeFalse();

        stream.Events.ShouldBeEmpty();
        thread.Closed.ShouldBeTrue();
        thread.ClosedAt.ShouldBe(T0);
        thread.ClosedBy.ShouldBe(Person);
    }

    [Fact]
    public void a_missing_thread_appends_nothing()
    {
        var stream = new StubEventStream<ConversationThread>((ConversationThread?)null) { Id = Guid.NewGuid() };

        ThreadCloser.Close(stream, Person, T0).ShouldBeFalse();

        stream.Events.ShouldBeEmpty();
    }
}
