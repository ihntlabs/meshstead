using JasperFx.Events;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Rooms;

/// <summary>
/// The chat's mark (<see cref="ConversationThread.ReadOutsideAt"/>, <see cref="ConversationThread.ReadOutside"/>): set by the thread's
/// own projection the first time a result from outside or a job's post that is not a trigger is recorded in it, never cleared; a chat
/// started before the mark was kept reads as marked. The projection's methods only; the stored shapes are Web rows.
/// </summary>
public class OutsideMarkTests
{
    // Domain times that cannot be mistaken for "now" (the skill's caution on event timestamps).
    private static readonly DateTimeOffset T0 = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
    private static readonly Guid Owner = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid Room = Guid.Parse("00000000-0000-0000-0000-0000000000b0");

    /// <summary>A chat as its start makes it: <paramref name="tracked"/> is the start's <see cref="ThreadStarted.OutsideTracked"/>.</summary>
    private static ConversationThread Started(bool tracked = true) =>
        ConversationThread.Create(new Event<ThreadStarted>(new ThreadStarted(Guid.NewGuid(), Room, Guid.NewGuid(), "Chat", Owner, tracked))
        {
            Timestamp = T0,
        });

    private static ToolCallCompleted Completed(bool outside, DateTimeOffset at, string callId = "c1") =>
        new(Guid.NewGuid(), 1, callId, ToolOutcome.Succeeded, "result", $"room:{Room}", [], [], false, false, at, outside);

    /// <summary>A job's message carrying <paramref name="job"/> (null: a job's message whose part is missing).</summary>
    private static MessagePosted JobMessage(JobPost? job, DateTimeOffset at) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Room, Guid.NewGuid(), AuthorKind.Job, Guid.NewGuid().ToString(), "text", $"room:{Room}", [], [], false, at,
            null, Job: job);

    [Fact]
    public void a_result_from_outside_marks_the_chat_once()
    {
        var thread = Started();
        (thread.ReadOutsideAt, thread.ReadOutside).ShouldBe(((DateTimeOffset?)null, false));

        thread.Apply(Completed(outside: true, T0.AddMinutes(1)));
        thread.Apply(Completed(outside: true, T0.AddMinutes(2), "c2"));
        (thread.ReadOutsideAt, thread.ReadOutside).ShouldBe(((DateTimeOffset?)T0.AddMinutes(1), true));

        // A later clean result does not clear it: a mark only ever appears.
        thread.Apply(Completed(outside: false, T0.AddMinutes(3), "c3"));
        (thread.ReadOutsideAt, thread.ReadOutside).ShouldBe(((DateTimeOffset?)T0.AddMinutes(1), true));
    }

    /// <summary>
    /// A step the reader silences (<see cref="StepWithholding"/>: its source tags are withheld from the audience, which has no exemption
    /// for the turn being decided) keeps whether its results came from outside, so this reply's own reading still counts them.
    /// </summary>
    [Fact]
    public void a_silenced_step_keeps_whether_its_results_came_from_outside()
    {
        var step = new TurnStepRecord
        {
            Id = "t:1", TurnId = Guid.NewGuid(), Step = 1, Agent = "helper", Text = "said",
            Calls = [new StepCall { CallId = "c1", Tool = "t", ArgumentsJson = """{"a":1}""", State = StepCallState.Done, Content = "x", Outside = true }],
        };

        var silenced = StepWithholding.Apply([step], alsoWithheld: _ => true).ShouldHaveSingleItem();

        silenced.Text.ShouldBeNull("the step was silenced");
        silenced.Calls.ShouldHaveSingleItem().Outside.ShouldBeTrue();
    }

    [Fact]
    public void a_result_not_from_outside_leaves_the_chat_clean()
    {
        var thread = Started();

        thread.Apply(Completed(outside: false, T0.AddMinutes(1)));

        (thread.ReadOutsideAt, thread.ReadOutside).ShouldBe(((DateTimeOffset?)null, false));
    }

    [Theory]
    [InlineData(JobPart.Output)]
    [InlineData(JobPart.Notice)]
    [InlineData(null)]
    public void a_jobs_output_post_or_notice_marks_the_chat(JobPart? part)
    {
        var thread = Started();
        thread.ReadOutsideAt.ShouldBeNull();

        thread.Apply(JobMessage(part is { } p ? new JobPost(p, Owner, "Price check") : null, T0.AddMinutes(1)));

        (thread.ReadOutsideAt, thread.ReadOutside).ShouldBe(((DateTimeOffset?)T0.AddMinutes(1), true));
    }

    [Fact]
    public void a_jobs_trigger_leaves_the_chat_clean()
    {
        var thread = Started();

        thread.Apply(JobMessage(new JobPost(JobPart.Trigger, Owner, "Price check"), T0.AddMinutes(1)));
        thread.Apply(JobMessage(new JobPost(JobPart.Trigger, Owner, "Price check", Gated: true), T0.AddMinutes(2)));

        (thread.ReadOutsideAt, thread.ReadOutside).ShouldBe(((DateTimeOffset?)null, false));
    }

    [Fact]
    public void a_chat_whose_start_did_not_track_the_mark_reads_as_marked()
    {
        var thread = Started(tracked: false);

        (thread.OutsideTracked, thread.ReadOutsideAt, thread.ReadOutside).ShouldBe((false, (DateTimeOffset?)null, true));
    }

    [Fact]
    public void a_chat_started_now_reads_clean()
    {
        var thread = Started(tracked: true);

        (thread.OutsideTracked, thread.ReadOutsideAt, thread.ReadOutside).ShouldBe((true, (DateTimeOffset?)null, false));
    }
}
