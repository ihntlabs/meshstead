using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Turns;

public class ToolOutputPrunerTests
{
    private static TurnStepRecord Step(int stepNum, string tool, string content, string args = """{"q":"1"}""",
        StepCallState state = StepCallState.Done, bool withheld = false, Guid? approvedBy = null, string? approvedMode = null) =>
        new()
        {
            Id = $"t:{stepNum}",
            TurnId = Guid.NewGuid(),
            Step = stepNum,
            Agent = "jules",
            Reasoning = $"thinking-{stepNum}",
            Calls =
            [
                new StepCall
                {
                    CallId = $"c{stepNum}",
                    Tool = tool,
                    ArgumentsJson = args,
                    State = state,
                    Outcome = state == StepCallState.Done ? ToolOutcome.Succeeded : null,
                    Content = content,
                    Truncated = content.Length > 1000,
                    Withheld = withheld,
                    ApprovedBy = approvedBy,
                    ApprovedMode = approvedMode,
                },
            ],
        };

    [Fact]
    public void prunes_old_large_outputs_and_keeps_recent_steps_intact()
    {
        var big = new string('x', 800);
        var steps = Enumerable.Range(1, 6).Select(i => Step(i, "read_file", big)).ToList();

        var result = ToolOutputPruner.Prune(steps, keepRecentSteps: 2, minOutputChars: 400);

        result.PrunedCalls.ShouldBe(4);
        result.SavedChars.ShouldBe(4 * (800 - ToolOutputPruner.ClearedOutput.Length));
        // Steps 1-4 pruned, steps 5-6 intact
        for (var i = 0; i < 4; i++)
        {
            result.Steps[i].Calls[0].Content.ShouldBe(ToolOutputPruner.ClearedOutput);
            result.Steps[i].Calls[0].ArgumentsJson.ShouldBe("""{"q":"1"}""");
            result.Steps[i].Reasoning.ShouldBe($"thinking-{i + 1}");
            result.Steps[i].Calls[0].Truncated.ShouldBeFalse();
        }
        result.Steps[4].Calls[0].Content.ShouldBe(big);
        result.Steps[5].Calls[0].Content.ShouldBe(big);

        // Original steps remain unmutated.
        steps[0].Calls[0].Content.ShouldBe(big);
    }

    [Fact]
    public void skips_short_outputs_withheld_unfinished_and_preserves_approval_metadata()
    {
        var approver = Guid.NewGuid();
        var big = new string('a', 600);
        var steps = new List<TurnStepRecord>
        {
            Step(1, "terminal", "exit code 0"), // short: keep
            Step(2, "terminal", big, withheld: true), // withheld: keep untouched
            Step(3, "terminal", big, state: StepCallState.AwaitingApproval), // unfinished: keep
            Step(4, "terminal", big, approvedBy: approver, approvedMode: ApprovalModes.Once), // prunable + approved
            Step(5, "read_file", big), // recent: keep
        };

        var result = ToolOutputPruner.Prune(steps, keepRecentSteps: 1, minOutputChars: 400);

        result.PrunedCalls.ShouldBe(1);
        result.Steps[0].Calls[0].Content.ShouldBe("exit code 0");
        result.Steps[1].Calls[0].Withheld.ShouldBeTrue();
        result.Steps[2].Calls[0].State.ShouldBe(StepCallState.AwaitingApproval);
        result.Steps[3].Calls[0].Content.ShouldBe(ToolOutputPruner.ClearedOutput);
        result.Steps[3].Calls[0].ApprovedBy.ShouldBe(approver);
        result.Steps[3].Calls[0].ApprovedMode.ShouldBe(ApprovalModes.Once);
        result.Steps[4].Calls[0].Content.ShouldBe(big);
    }

    [Fact]
    public void returns_input_unchanged_when_within_keep_window()
    {
        var steps = new List<TurnStepRecord> { Step(1, "read_file", new string('z', 1000)) };
        var result = ToolOutputPruner.Prune(steps, keepRecentSteps: 4, minOutputChars: 400);
        result.PrunedCalls.ShouldBe(0);
        result.Steps.ShouldBeSameAs(steps);
    }

    [Fact]
    public void compaction_policy_should_prune_triggers_before_full_compaction()
    {
        var settings = new CompactionSettings { PruneThreshold = 0.50, Threshold = 0.75 };

        CompactionPolicy.ShouldPrune(null, 0, 15_999, 32_000, settings).ShouldBeFalse();
        CompactionPolicy.ShouldPrune(null, 0, 16_000, 32_000, settings).ShouldBeTrue();
        CompactionPolicy.ShouldPrune(14_000, 2_000, 10_000, 32_000, settings).ShouldBeTrue();

        settings.PruneOldToolOutputs = false;
        CompactionPolicy.ShouldPrune(null, 0, 30_000, 32_000, settings).ShouldBeFalse();
    }
}
