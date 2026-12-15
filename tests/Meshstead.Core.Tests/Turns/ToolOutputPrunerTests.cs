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

    [Fact]
    public void consecutive_pruned_steps_do_not_double_subtract_already_pruned_outputs()
    {
        var big = new string('x', 4_000 + ToolOutputPruner.ClearedOutput.Length); // saves exactly 4,000 chars (1,000 tokens) each
        var settings = new CompactionSettings
        {
            PruneOldToolOutputs = true,
            PruneThreshold = 0.50,
            Threshold = 0.75,
            PruneKeepRecentSteps = 2,
            PruneMinOutputChars = 400,
        };
        const int window = 10_000; // prune at 5,000 tokens

        // Three prior steps (before anchor) + one current step (after anchor).
        var old1 = Step(1, "read_file", big);
        var old2 = Step(2, "read_file", big);
        var old3 = Step(3, "read_file", big);
        var cur = Step(4, "read_file", big);

        var steps = new List<TurnStepRecord> { old1, old2, old3, cur };
        var beforeAnchor = new HashSet<TurnStepRecord>(ReferenceEqualityComparer.Instance) { old1, old2, old3 };
        var previousCallSteps = new List<TurnStepRecord> { old1, old2, old3 };

        var pruned = ToolOutputPruner.Prune(steps, settings.PruneKeepRecentSteps, settings.PruneMinOutputChars);
        pruned.PrunedCalls.ShouldBe(2); // old1 and old2 pruned; old3 and cur kept

        // At the previous call (previousCallSteps = [old1, old2, old3]), unpruned tokens were 6,000 >= 5,000, so old1 was
        // ALREADY pruned in lastInput! Only old2 newly aged out on this step (1,000 tokens saved, NOT 2,000).
        var effective = ToolOutputPruner.EstimateEffectiveLastInput(
            lastInput: 4_500,
            currentSteps: steps,
            prunedSteps: pruned.Steps,
            previousCallSteps: previousCallSteps,
            stepsBeforeAnchor: beforeAnchor,
            unprunedPromptTokens: 7_000,
            lastStepAddedTokens: 1_000,
            window: window,
            settings: settings);

        effective.ShouldBe(3_500);

        // And when the previous call had NOT pruned (unprunedPromptTokens - lastStepAddedTokens < 5,000 and lastInput unpruned),
        // all newly pruned before-anchor steps (old1 + old2 = 2,000 tokens) are subtracted once.
        var firstTimeEffective = ToolOutputPruner.EstimateEffectiveLastInput(
            lastInput: 4_500,
            currentSteps: steps,
            prunedSteps: pruned.Steps,
            previousCallSteps: previousCallSteps,
            stepsBeforeAnchor: beforeAnchor,
            unprunedPromptTokens: 5_200,
            lastStepAddedTokens: 1_000,
            window: window,
            settings: settings);

        firstTimeEffective.ShouldBe(2_500);
    }

    [Fact]
    public void prunes_with_archival_pointer_and_never_reprunes_archived_or_cleared_pointers()
    {
        var big = new string('x', 800);
        var steps = Enumerable.Range(1, 4).Select(i => Step(i, "read_file", big)).ToList();

        var collected = ToolOutputPruner.CollectPrunableCalls(steps, keepRecentSteps: 2, minOutputChars: 400);
        collected.Count.ShouldBe(2);
        collected[0].Step.ShouldBeSameAs(steps[0]);
        collected[1].Step.ShouldBeSameAs(steps[1]);

        var archived = ToolOutputPruner.Prune(
            steps,
            keepRecentSteps: 2,
            minOutputChars: 400,
            resolveArtifactId: (s, c) => $"{s.TurnId:N}:{c.CallId}");

        archived.PrunedCalls.ShouldBe(2);
        var expected0 = ToolOutputPruner.ArchivedOutputNotice("read_file", 800, $"{steps[0].TurnId:N}:c1");
        archived.Steps[0].Calls[0].Content.ShouldBe(expected0);
        archived.Steps[0].Calls[0].Content!.ShouldStartWith(ToolOutputPruner.ArchivedOutputPrefix);
        archived.Steps[0].Calls[0].Content!.ShouldContain("artifact_read(id:");

        // Re-pruning with minOutputChars: 1 must NOT re-prune already-archived pointers or ClearedOutput.
        ToolOutputPruner.CollectPrunableCalls(archived.Steps, keepRecentSteps: 2, minOutputChars: 1).ShouldBeEmpty();
        var repruned = ToolOutputPruner.Prune(archived.Steps, keepRecentSteps: 2, minOutputChars: 1);
        repruned.PrunedCalls.ShouldBe(0);
    }

    [Fact]
    public void effective_window_caps_huge_windows_and_respects_zero_disable()
    {
        var settings = new CompactionSettings { MaxCompactionWindow = 256_000 };
        CompactionPolicy.EffectiveWindow(1_048_576, settings).ShouldBe(256_000);
        CompactionPolicy.EffectiveWindow(200_000, settings).ShouldBe(200_000);
        CompactionPolicy.EffectiveWindow(32_000, settings).ShouldBe(32_000);

        settings.MaxCompactionWindow = 0;
        CompactionPolicy.EffectiveWindow(1_048_576, settings).ShouldBe(1_048_576);
    }

    [Fact]
    public void prune_with_exclude_turn_id_keeps_pruned_prefix_constant_during_active_turn()
    {
        var priorTurn = Guid.NewGuid();
        var activeTurn = Guid.NewGuid();
        var big = new string('x', 800);

        static TurnStepRecord StepForTurn(Guid turnId, int stepNum, string content) => new()
        {
            Id = $"{turnId:N}:{stepNum}",
            ThreadId = Guid.NewGuid(),
            TurnId = turnId,
            Step = stepNum,
            Agent = "morgan",
            InReplyTo = Guid.NewGuid(),
            Calls =
            [
                new StepCall
                {
                    CallId = $"c{stepNum}",
                    Tool = "web_fetch",
                    ArgumentsJson = "{}",
                    State = StepCallState.Done,
                    Outcome = ToolOutcome.Succeeded,
                    Content = content,
                    Scope = "org",
                },
            ],
        };

        var p1 = StepForTurn(priorTurn, 1, big);
        var p2 = StepForTurn(priorTurn, 2, big);
        var p3 = StepForTurn(priorTurn, 3, big);
        var a1 = StepForTurn(activeTurn, 1, big);
        var a2 = StepForTurn(activeTurn, 2, big);

        var step1List = new List<TurnStepRecord> { p1, p2, p3, a1 };
        var step2List = new List<TurnStepRecord> { p1, p2, p3, a1, a2 };

        ToolOutputPruner.CollectPrunableCalls(step1List, keepRecentSteps: 2, minOutputChars: 400, excludeTurnId: activeTurn)
            .Select(x => x.Step.Id).ShouldBe([p1.Id]);
        ToolOutputPruner.CollectPrunableCalls(step2List, keepRecentSteps: 2, minOutputChars: 400, excludeTurnId: activeTurn)
            .Select(x => x.Step.Id).ShouldBe([p1.Id]);

        var pruned1 = ToolOutputPruner.Prune(step1List, keepRecentSteps: 2, minOutputChars: 400, excludeTurnId: activeTurn);
        var pruned2 = ToolOutputPruner.Prune(step2List, keepRecentSteps: 2, minOutputChars: 400, excludeTurnId: activeTurn);

        pruned1.PrunedCalls.ShouldBe(1);
        pruned2.PrunedCalls.ShouldBe(1);
        // Prior-turn prefix is identical across steps of activeTurn, and activeTurn steps stay unpruned.
        for (var i = 0; i < 3; i++)
            pruned2.Steps[i].Calls[0].Content.ShouldBe(pruned1.Steps[i].Calls[0].Content);
        pruned2.Steps[3].Calls[0].Content.ShouldBe(big);
        pruned2.Steps[4].Calls[0].Content.ShouldBe(big);
    }
}
