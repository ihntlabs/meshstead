using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Turns;

public class DoomLoopDetectorTests
{
    private static TurnStepRecord Step(int step, string tool, string args, ToolOutcome outcome = ToolOutcome.Succeeded) => new()
    {
        Id = $"turn:{step}",
        TurnId = Guid.NewGuid(),
        Step = step,
        Agent = "jules",
        Calls =
        [
            new StepCall
            {
                CallId = $"c{step}",
                Tool = tool,
                ArgumentsJson = args,
                State = StepCallState.Done,
                Outcome = outcome,
                Content = "out",
            },
        ],
    };

    [Fact]
    public void normal_varied_steps_do_not_trigger_doom_loop()
    {
        var steps = new List<TurnStepRecord>
        {
            Step(1, "read_file", """{"path":"a.cs"}"""),
            Step(2, "read_file", """{"path":"b.cs"}"""),
            Step(3, "terminal", """{"command":"dotnet test"}"""),
        };

        DoomLoopDetector.Detect(steps).Action.ShouldBe(DoomLoopAction.None);
    }

    [Fact]
    public void detects_identical_calls_across_equivalent_json_keys_with_nudge_and_break()
    {
        var steps = new List<TurnStepRecord>
        {
            Step(1, "read_file", """{"a":1,"b":2}"""),
            Step(2, "read_file", """{"b": 2, "a": 1}"""),
            Step(3, "read_file", """{"a":1,"b":2}"""),
        };

        var nudge = DoomLoopDetector.Detect(steps, nudgeThreshold: 3, breakThreshold: 5);
        nudge.Action.ShouldBe(DoomLoopAction.Nudge);
        nudge.Kind.ShouldBe(DoomLoopKind.IdenticalCalls);
        nudge.Streak.ShouldBe(3);
        nudge.Message.ShouldContain("read_file");

        steps.Add(Step(4, "read_file", """{"a":1,"b":2}"""));
        steps.Add(Step(5, "read_file", """{"b":2,"a":1}"""));

        var trip = DoomLoopDetector.Detect(steps, nudgeThreshold: 3, breakThreshold: 5);
        trip.Action.ShouldBe(DoomLoopAction.CircuitBreak);
        trip.Streak.ShouldBe(5);
        trip.FailureReason.ShouldStartWith("doom loop:");
    }

    [Fact]
    public void detects_alternating_ping_pong_loops()
    {
        var steps = new List<TurnStepRecord>
        {
            Step(1, "read_file", """{"path":"a.cs"}"""),
            Step(2, "list_files", """{"path":"."}"""),
            Step(3, "read_file", """{"path":"a.cs"}"""),
            Step(4, "list_files", """{"path":"."}"""),
        };

        var verdict = DoomLoopDetector.Detect(steps, nudgeThreshold: 3, breakThreshold: 6);
        verdict.Action.ShouldBe(DoomLoopAction.Nudge);
        verdict.Kind.ShouldBe(DoomLoopKind.AlternatingCalls);
        verdict.Streak.ShouldBe(4);
    }

    [Fact]
    public void detects_consecutive_failures_even_when_arguments_vary()
    {
        var steps = new List<TurnStepRecord>
        {
            Step(1, "edit_file", """{"path":"a.cs","old":"x1"}""", ToolOutcome.Failed),
            Step(2, "edit_file", """{"path":"a.cs","old":"x2"}""", ToolOutcome.Failed),
            Step(3, "edit_file", """{"path":"a.cs","old":"x3"}""", ToolOutcome.Refused),
        };

        var verdict = DoomLoopDetector.Detect(steps, nudgeThreshold: 3, breakThreshold: 5);
        verdict.Action.ShouldBe(DoomLoopAction.Nudge);
        verdict.Kind.ShouldBe(DoomLoopKind.RepeatedFailures);
        verdict.Streak.ShouldBe(3);
    }

    [Fact]
    public void disables_detection_when_thresholds_are_zero()
    {
        var steps = Enumerable.Range(1, 6).Select(i => Step(i, "read_file", """{"path":"a.cs"}""", ToolOutcome.Failed)).ToList();
        DoomLoopDetector.Detect(steps, nudgeThreshold: 0, breakThreshold: 0).Action.ShouldBe(DoomLoopAction.None);
    }
}
