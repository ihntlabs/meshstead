using JasperFx.Events;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

/// <summary>Aggregate tracking of pending turns, branches, and superseded/retired turns on <see cref="ConversationThread"/>.</summary>
public class ConversationThreadTests
{
    private static readonly DateTimeOffset T0 = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void turn_queued_tracks_only_required_turns_in_pending_required_turns_and_all_in_pending_turns()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid(), RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var requiredTurn = Guid.NewGuid();
        var requiredMsg = Guid.NewGuid();
        var optionalTurn = Guid.NewGuid();
        var optionalMsg = Guid.NewGuid();

        thread.Apply(new TurnQueued(requiredTurn, "sage", requiredMsg, TurnMode.Required));
        thread.Apply(new TurnQueued(optionalTurn, "jules", optionalMsg, TurnMode.Optional));

        thread.LastQueued["sage"].ShouldBe(requiredMsg);
        thread.LastQueued["jules"].ShouldBe(optionalMsg);
        thread.PendingRequiredTurns.ShouldHaveSingleItem();
        thread.PendingRequiredTurns[requiredTurn].ShouldBe("sage");
        thread.PendingRequiredTurns.ContainsKey(optionalTurn).ShouldBeFalse();
        thread.PendingTurns.Count.ShouldBe(2);
        thread.PendingTurns[requiredTurn].ShouldBe("sage");
        thread.PendingTurns[optionalTurn].ShouldBe("jules");
    }

    [Fact]
    public void pending_required_and_pending_turns_are_removed_on_start_skip_and_end()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid(), RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var startedTurn = Guid.NewGuid();
        var skippedTurn = Guid.NewGuid();
        var completedTurn = Guid.NewGuid();
        var failedTurn = Guid.NewGuid();
        var passedTurn = Guid.NewGuid();
        var optionalTurn = Guid.NewGuid();

        foreach (var id in new[] { startedTurn, skippedTurn, completedTurn, failedTurn, passedTurn })
            thread.Apply(new TurnQueued(id, "sage", Guid.NewGuid(), TurnMode.Required));
        thread.Apply(new TurnQueued(optionalTurn, "jules", Guid.NewGuid(), TurnMode.Optional));

        thread.PendingRequiredTurns.Count.ShouldBe(5);
        thread.PendingTurns.Count.ShouldBe(6);

        thread.Apply(new TurnStarted(startedTurn, Guid.NewGuid(), "sage", Guid.NewGuid(), At: T0));
        thread.PendingRequiredTurns.ContainsKey(startedTurn).ShouldBeFalse();
        thread.PendingTurns.ContainsKey(startedTurn).ShouldBeFalse();

        thread.Apply(new TurnSkipped(skippedTurn, "sage", Guid.NewGuid(), "superseded"));
        thread.PendingRequiredTurns.ContainsKey(skippedTurn).ShouldBeFalse();
        thread.PendingTurns.ContainsKey(skippedTurn).ShouldBeFalse();

        thread.Apply(new TurnSkipped(optionalTurn, "jules", Guid.NewGuid(), "superseded"));
        thread.PendingTurns.ContainsKey(optionalTurn).ShouldBeFalse();

        thread.Apply(new TurnCompleted(completedTurn));
        thread.PendingRequiredTurns.ContainsKey(completedTurn).ShouldBeFalse();
        thread.PendingTurns.ContainsKey(completedTurn).ShouldBeFalse();

        thread.Apply(new TurnFailed(failedTurn, "error"));
        thread.PendingRequiredTurns.ContainsKey(failedTurn).ShouldBeFalse();
        thread.PendingTurns.ContainsKey(failedTurn).ShouldBeFalse();

        thread.Apply(new TurnPassed(passedTurn, null));
        thread.PendingRequiredTurns.ShouldBeEmpty();
        thread.PendingTurns.ShouldBeEmpty();
    }

    [Fact]
    public void has_in_flight_turn_detects_optional_pending_turn_and_respects_active_expiry()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid(), RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        thread.HasInFlightTurn().ShouldBeFalse();

        var activeId = Guid.NewGuid();
        thread.ActiveTurn = activeId;
        thread.HasInFlightTurn(activeTurnExpired: false).ShouldBeTrue();
        thread.HasInFlightTurn(activeTurnExpired: true).ShouldBeFalse();
        thread.ActiveTurn = null;

        var optId = Guid.NewGuid();
        thread.Apply(new TurnQueued(optId, "jules", Guid.NewGuid(), TurnMode.Optional));
        thread.PendingRequiredTurns.ShouldBeEmpty();
        thread.HasInFlightTurn().ShouldBeTrue();
        thread.Apply(new TurnSkipped(optId, "jules", Guid.NewGuid(), "superseded"));
        thread.HasInFlightTurn().ShouldBeFalse();

        thread.ParkedTurns[Guid.NewGuid()] = "sage";
        thread.HasInFlightTurn().ShouldBeTrue();
        thread.ParkedTurns.Clear();

        thread.PendingApprovals["k"] = new PendingApproval();
        thread.HasInFlightTurn().ShouldBeTrue();
        thread.PendingApprovals.Clear();

        thread.Waiting.Add(new QueuedTurn { TurnId = Guid.NewGuid(), Agent = "sage" });
        thread.HasInFlightTurn().ShouldBeTrue();
        thread.Waiting.Clear();

        thread.PendingRequiredTurns[Guid.NewGuid()] = "sage";
        thread.HasInFlightTurn().ShouldBeTrue();
    }

    [Fact]
    public void create_and_apply_branch_and_supersede_events()
    {
        var threadId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var orgId = Guid.NewGuid();
        var starter = Guid.NewGuid();
        var parentId = Guid.NewGuid();
        var parentMsgId = Guid.NewGuid();
        var started = new Event<ThreadStarted>(new ThreadStarted(
            threadId, roomId, orgId, "Branch title", starter,
            BranchedFromThreadId: parentId, BranchedFromTitle: "Parent", BranchedFromMessageId: parentMsgId))
        {
            Timestamp = T0,
        };

        var thread = ConversationThread.Create(started);
        thread.BranchedFromThreadId.ShouldBe(parentId);
        thread.BranchedFromTitle.ShouldBe("Parent");
        thread.BranchedFromMessageId.ShouldBe(parentMsgId);

        var childId = Guid.NewGuid();
        var branchEv = new ThreadBranched(childId, "Child (branch)", parentMsgId, starter, T0.AddMinutes(1));
        thread.Apply(branchEv);
        thread.Apply(branchEv); // idempotent
        var entry = thread.Branches.ShouldHaveSingleItem();
        entry.BranchThreadId.ShouldBe(childId);
        entry.Title.ShouldBe("Child (branch)");
        entry.SourceMessageId.ShouldBe(parentMsgId);
        entry.At.ShouldBe(T0.AddMinutes(1));

        // Guard: ThreadBranchEntry must not declare an Id property (IdiomGuardTests).
        typeof(ThreadBranchEntry).GetProperty("Id").ShouldBeNull();

        var regenTurn = Guid.NewGuid();
        var editResendTurn = Guid.NewGuid();
        thread.Apply(new TurnSuperseded(regenTurn, threadId, roomId, orgId, starter, T0.AddMinutes(2), SupersedeKind.Regenerate));
        thread.Apply(new TurnSuperseded(editResendTurn, threadId, roomId, orgId, starter, T0.AddMinutes(3), SupersedeKind.EditResend));

        thread.SupersededTurns.ShouldBe([regenTurn, editResendTurn], ignoreOrder: true);
        thread.RetiredTurns.ShouldBe([editResendTurn]);
    }

    [Fact]
    public void turn_skipped_clears_pending_turn_never_in_waiting_and_frees_in_flight_check()
    {
        var thread = new ConversationThread { Id = Guid.NewGuid(), RoomId = Guid.NewGuid(), OrgId = Guid.NewGuid() };
        var turnId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();

        thread.Apply(new TurnQueued(turnId, "sage", triggerId, TurnMode.Required));
        thread.Waiting.ShouldBeEmpty();
        thread.PendingTurns.ContainsKey(turnId).ShouldBeTrue();
        thread.HasInFlightTurn().ShouldBeTrue();

        thread.Apply(new TurnSkipped(turnId, "sage", triggerId, "cannot-run"));
        thread.PendingTurns.ContainsKey(turnId).ShouldBeFalse();
        thread.PendingRequiredTurns.ContainsKey(turnId).ShouldBeFalse();
        thread.HasInFlightTurn().ShouldBeFalse();
    }
}
