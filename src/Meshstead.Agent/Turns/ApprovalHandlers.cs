using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Agents;
using Meshstead.Circles;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Wolverine;

namespace Meshstead.Turns;

/// <summary>How an attempt to decide a pending approval came out. Callers turn it into an HTTP status.</summary>
public enum ApprovalAnswer
{
    /// <summary>The decision was written.</summary>
    Decided,
    /// <summary>No such pending approval, or one the caller may not see: the two are told apart by nobody.</summary>
    NotFound,
    /// <summary>The caller sees the card but may not do this with it.</summary>
    Forbidden,
    /// <summary>The approval has lapsed; nothing was written (its timer decides it).</summary>
    Expired,
    /// <summary>The owner is no longer in the room: the approval was declined "owner-left" instead.</summary>
    OwnerLeft,
    /// <summary>The turn can no longer act in its room as it was asked (its agent has left); nothing was written.</summary>
    CannotRun,
}

/// <summary>A decision to write: a grant, or a decline with the words the model is given as the call's result.</summary>
public sealed record ApprovalDecision(bool Granted, Guid? By, string Reason, string Content)
{
    public static ApprovalDecision Grant(Guid by) => new(true, by, "granted", "");
    public static ApprovalDecision Decline(Guid? by, string reason, string content) => new(false, by, reason, content);
}

/// <summary>What a decider concluded: how to answer, and the decision to write, if any.</summary>
public sealed record ApprovalVerdict(ApprovalAnswer Answer, ApprovalDecision? Decision = null);

/// <summary>
/// Everything a decision is made from, read under the thread lock: the approval, the turn's record, the thread, and
/// its room and circle as they are now.
/// </summary>
public sealed record ApprovalScene(PendingApproval Approval, TurnRecord Record, ConversationThread Thread, Room? Room,
    CircleSnapshot Circle, IQuerySession Session, DateTimeOffset Now)
{
    public bool OwnerInRoom => Room?.People.Contains(Approval.Owner) == true;

    /// <summary>A person's display name, for the words the model is given.</summary>
    public async Task<string> NameOfAsync(Guid person) => (await Session.LoadAsync<Person>(person))?.DisplayName ?? "Someone";
}

/// <summary>What deciding did. <see cref="Decision"/> is set only when a decision was committed.</summary>
public sealed record ApprovalOutcome(ApprovalAnswer Answer, PendingApproval? Approval, ApprovalDecision? Decision, TurnRecord? Record);

/// <summary>
/// The one way a pending approval is decided, by a person (grant, deny) or not (expired, owner left). Every
/// decision is made and written under the thread's lock, from the thread's own pending approvals, so two decisions
/// can never both find it pending. A grant sends the call to run as the owner, for exactly the target that was
/// approved; a decline closes the call as denied and the turn moves on.
/// </summary>
public static class Approvals
{
    public const string OptionalTurn = "This needs approval, and nobody asked for this turn.";
    public const string SomeoneElses = "This belongs to someone else.";
    public const string NobodyInTime = "Nobody approved this in time.";
    public const string Expired = "expired";
    public const string OwnerLeftReason = "owner-left";
    /// <summary>A grant of a call stored without its keys checked (<see cref="SecretForms.Unchecked"/>): refused, never run.</summary>
    public const string UncheckedReason = "unchecked";

    /// <summary>How a call that was declined ends: refused when its arguments were never checked for keys, else denied.</summary>
    public static ToolOutcome DeclinedOutcome(string reason) => reason == UncheckedReason ? ToolOutcome.Refused : ToolOutcome.Denied;

    public static string Declined(string name) => $"{name} declined this.";
    public static string OwnerLeft(string name) => $"{name} is no longer in this room.";

    private static readonly ApprovalOutcome Nothing = new(ApprovalAnswer.NotFound, null, null, null);

    /// <summary>
    /// Decides the approval of call <paramref name="callId"/> of a turn. <paramref name="decide"/> runs under the thread
    /// lock, once per attempt, with the scene read afresh; whatever it returns is written in the same transaction. A
    /// grant also sends the call to run (<see cref="ToolSends"/>): approved, for the approval's target, with a context rebuilt
    /// from the room as it is now, due to start within <see cref="TurnSettings.ToolStartWindow"/>, and with the budget stored on
    /// the call; the grant says when that call must have ended (<see cref="ApprovalDecided.CallsEndBy"/>). A decline appends the
    /// call's denied result and moves the turn on. "By X for Y": <c>OnBehalfOf</c> is the owner whenever someone else decided.
    /// </summary>
    public static async Task<ApprovalOutcome> DecideAsync(TurnWriter writer, TurnSettings settings, TimeProvider clock,
        Guid threadId, Guid turnId, string callId, Func<ApprovalScene, ValueTask<ApprovalVerdict>> decide, CancellationToken ct)
    {
        var outcome = Nothing;
        bool Waiting(TurnRecord? r)
        {
            // The guard runs first in every attempt: nothing an earlier attempt concluded survives into this one.
            outcome = Nothing;
            return r is { Status: TurnStatus.Started or TurnStatus.AwaitingApproval }
                && r.OpenCalls.Any(o => o.CallId == callId && o.AwaitingApproval);
        }

        var wrote = await writer.WriteAsync(threadId, turnId, Waiting, async w =>
        {
            var thread = w.Stream.Aggregate!;
            var record = w.Record!;
            if (!thread.PendingApprovals.TryGetValue(TurnStepRecord.CallKey(turnId, callId), out var pending)) return;

            var session = w.Outbox.Session!;
            var now = clock.GetUtcNow();
            var room = await session.LoadAsync<Room>(thread.RoomId, ct);
            var circle = await new MartenCircleSnapshotSource(session).GetAsync(new CircleId(thread.CircleId), ct);

            var verdict = await decide(new ApprovalScene(pending, record, thread, room, circle, session, now));
            outcome = new ApprovalOutcome(verdict.Answer, pending, null, record);
            if (verdict.Decision is not { } decision) return;
            // A call stored with placeholders where its arguments couldn't be checked for keys never runs, granted or not.
            if (decision.Granted && pending.ArgumentsJson.Contains(SecretForms.Unchecked, StringComparison.Ordinal))
                decision = ApprovalDecision.Decline(decision.By, UncheckedReason, SecretForms.NotChecked);
            // Built only for a grant, so a card someone may not see, or may not act on, costs no more than none at all.
            var context = decision.Granted && room is not null ? await ContextAsync(session, record, room, circle, ct) : null;
            if (decision.Granted && context is null)
            {
                // Fail closed: a grant is only ever sent with a context the room still supports.
                outcome = outcome with { Answer = ApprovalAnswer.CannotRun };
                return;
            }

            var onBehalfOf = decision.By is { } by && by != pending.Owner ? pending.Owner : (Guid?)null;
            // The call's budget was decided with its step and stored on it; the grant copies it and needs no agent.
            var budget = record.OpenCalls.First(o => o.CallId == callId).BudgetSeconds;
            var startBy = now + settings.ToolStartWindow;
            // An ordinary call (no budget) runs for at most an ordinary tool's time.
            DateTimeOffset? callsEndBy = decision.Granted
                ? startBy + (budget is { } b ? TimeSpan.FromSeconds(b) : ToolLimits.Ordinary) + TurnSettings.CallMargin
                : null;
            w.Stream.AppendOne(new ApprovalDecided(turnId, pending.Step, callId, decision.Granted, decision.By, onBehalfOf, decision.Reason, now,
                callsEndBy));
            if (decision.Granted)
            {
                // The tool runs as the owner: an admin's approval lets the owner's action through, it does not make it theirs.
                // It carries what the turn has read and who it speaks to now, for the workspace it may change.
                await ToolSends.SendAsync(w, new ExecuteTool(threadId, turnId, pending.Step,
                    new ToolCall(callId, pending.Tool, pending.ArgumentsJson), TurnContextWire.From(context!),
                    startBy, Approved: true, ApprovedTarget: pending.Target, BudgetSeconds: budget,
                    SourceTags: ToolSends.SourceTags(record), AudienceHasGuest: ToolSends.AudienceHasGuest(context!, circle),
                    ReadPrivate: ToolSends.ReadPrivate(record), SeenUrls: pending.SeenUrls), longTool: budget is not null);
            }
            else
            {
                // The decline is the agent's own words, so it is as visible as the room.
                w.Stream.AppendOne(new ToolCallCompleted(turnId, pending.Step, callId, DeclinedOutcome(decision.Reason), decision.Content,
                    Scope.Room(new RoomId(thread.RoomId)).ToString(), [], [], false, false, now));
                await ToolReplies.MoveOnAsync(w, threadId, record, record.OpenCalls.Where(o => o.CallId != callId).ToList(), now);
            }
            outcome = outcome with { Decision = decision };
        }, ct);

        return wrote ? outcome : Nothing;
    }

    /// <summary>Tells those who may see the card how it ended, once the decision is committed. Best-effort.</summary>
    public static async Task AnnounceAsync(ApprovalOutcome outcome, IDocumentStore store, ITurnNotifier notifier, ILogger logger)
    {
        if (outcome is not { Decision: { } decision, Approval: { } approval, Record: { } record }) return;
        var ctx = await TurnLoader.NoticeContextAsync(store, record, CancellationToken.None);
        if (ctx is null) return;
        await TurnNotices.NotifyAsync(logger, () => notifier.ApprovalResolved(ctx, approval, decision.Granted, decision.Reason, decision.By));
        if (!decision.Granted)
            await TurnNotices.NotifyAsync(logger, () => notifier.ToolFinished(ctx, approval.CallId, DeclinedOutcome(decision.Reason)));
    }

    /// <summary>
    /// The turn's context from the room as it is now, its audience pinned to who it started with; null when the speaker
    /// or the agent has left it.
    /// </summary>
    private static async Task<TurnContext?> ContextAsync(IQuerySession session, TurnRecord record, Room room, CircleSnapshot circle, CancellationToken ct)
    {
        var trigger = await session.LoadAsync<MessageRecord>(record.TriggerMessageId, ct);
        if (trigger is null || trigger.ThreadId != record.ThreadId || !AgentId.TryParse(record.Agent, out var agent)) return null;
        try
        {
            var ctx = TurnContextBuilder.Build(trigger, room, circle, agent, record.Audience);
            return ctx.Turn.Value == record.Id ? ctx : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// A call that must be approved before it runs. Declined at once in a turn nobody asked for (optional), when the
/// speaker has left the room (checked again under the thread lock), and when it acts on a person's things that are
/// not the speaker's. Otherwise the approval is put to the people in the room:
/// the call is marked waiting, its expiry is scheduled, and when nothing else is still running the turn parks,
/// letting go of the thread. The target is the one the tool found on the server, never what the model said.
/// </summary>
public static class ToolApprovalNeededHandler
{
    public static async Task Handle(ToolApprovalNeeded msg, IDocumentStore store, ICircleSnapshotSource snapshots, TurnWriter writer,
        ITurnNotifier notifier, TurnSettings settings, TimeProvider clock, ILogger<ToolApprovalNeeded> logger, CancellationToken ct)
    {
        // Open, running, at its step, not already waiting, and never approved before: a redelivered first run of a
        // call that has since been granted must not put it to a person again.
        bool Open(TurnRecord? r) => r is { Status: TurnStatus.Started }
            && r.OpenCalls.Any(o => o.CallId == msg.CallId && o.Step == msg.Step && !o.AwaitingApproval && !o.Granted);

        LoadedTurn? loaded = null;
        string? cannot = null;
        try
        {
            loaded = await TurnLoader.LoadAsync(store, snapshots, msg.ThreadId, msg.TurnId, ct);
        }
        catch (TurnCannotRunException e)
        {
            // The speaker or the agent left: nobody can be asked. The call is declined, and the turn's next step fails it.
            cannot = e.Message;
        }
        if (loaded is null && cannot is null)
        {
            logger.LogInformation("Approval asked for call {CallId} of turn {TurnId}, which has no record; dropping it.", msg.CallId, msg.TurnId);
            return;
        }

        TurnRecord? record = null;
        ApprovalRequested? asked = null;
        ToolCallCompleted? declined = null;
        var wrote = await writer.WriteAsync(msg.ThreadId, msg.TurnId, Open, async w =>
        {
            asked = null;
            declined = null;
            record = w.Record!;
            var thread = w.Stream.Aggregate!;
            var now = clock.GetUtcNow();
            var call = record.OpenCalls.First(o => o.CallId == msg.CallId && o.Step == msg.Step);
            var others = record.OpenCalls.Where(o => o != call).ToList();

            // The room as it is now, under the lock: a speaker who left after the turn was loaded is not put a card.
            var session = w.Outbox.Session!;
            var room = await session.LoadAsync<Room>(thread.RoomId, ct);
            var speakerLeft = room?.People.Contains(record.Speaker) != true;

            var refusal =
                record.Mode != TurnMode.Required ? Approvals.OptionalTurn
                : cannot is not null ? cannot
                : speakerLeft ? Approvals.OwnerLeft((await session.LoadAsync<Person>(record.Speaker, ct))?.DisplayName ?? "Someone")
                : Scope.TryParse(msg.Target, out var target) && target.Kind == ScopeKind.Person && target != Scope.Person(new PersonId(record.Speaker))
                    ? Approvals.SomeoneElses
                : null;
            if (refusal is not null)
            {
                declined = new ToolCallCompleted(msg.TurnId, msg.Step, msg.CallId, ToolOutcome.Denied, refusal,
                    Scope.Room(new RoomId(thread.RoomId)).ToString(), [], [], false, false, now);
                w.Stream.AppendOne(declined);
                await ToolReplies.MoveOnAsync(w, msg.ThreadId, record, others, now);
                return;
            }

            var ctx = loaded!.Context;
            var builtWithGuest = ctx.Audience.Any(p => loaded.Circle.People.TryGetValue(p, out var role) && role == CircleRole.Guest);
            asked = new ApprovalRequested(msg.TurnId, msg.Step, msg.CallId, record.Agent, call.Tool, call.ArgumentsJson,
                record.Speaker, msg.Target, [.. ctx.Audience.Select(p => p.Value).Order()], [.. record.SourceTags],
                msg.Reason, now + settings.ApprovalLifetime, now, builtWithGuest, msg.SeenUrls);
            w.Stream.AppendOne(asked);
            await w.Outbox.ScheduleAsync(new ExpireApproval(msg.ThreadId, msg.TurnId, msg.CallId), asked.ExpiresAt);

            // Decided with this call now waiting: when nothing else is running, the turn parks. That is all that is
            // scheduled for a parked turn; the watchdog its claim left behind does nothing to it when it comes.
            var waiting = new OpenCall { Step = call.Step, CallId = call.CallId, Tool = call.Tool, ArgumentsJson = call.ArgumentsJson, AwaitingApproval = true };
            await ToolReplies.MoveOnAsync(w, msg.ThreadId, record, [.. others, waiting], now);
        }, ct);

        if (!wrote)
        {
            logger.LogInformation("Approval asked for call {CallId} of turn {TurnId} when the call was not open; dropping it.", msg.CallId, msg.TurnId);
            return;
        }

        if (asked is not null)
            await TurnNotices.NotifyAsync(logger, () => notifier.ApprovalRequested(loaded!.Context, PendingApproval.From(asked)));
        else if (declined is not null)
            await TurnNotices.NotifyAsync(logger, async () =>
            {
                if (await TurnLoader.NoticeContextAsync(store, record!, CancellationToken.None) is { } notice)
                    await notifier.ToolFinished(notice, msg.CallId, ToolOutcome.Denied);
            });
    }
}

/// <summary>
/// Carries on a parked turn whose approvals are all answered. It claims the thread again (<see cref="ClaimKind.Resume"/>):
/// only a parked turn with no open call is taken; a turn holding the thread inside its lease makes it look again
/// shortly, and one past its lease is closed as interrupted first. Taking it appends <c>TurnResumed</c> with the
/// next step and a fresh watchdog, and the typing bubble comes back. A turn whose speaker has left the room is
/// failed instead.
/// </summary>
public static class ResumeTurnHandler
{
    public static async Task<OutgoingMessages> Handle(ResumeTurn cmd, IDocumentStore store, ICircleSnapshotSource snapshots,
        ITurnNotifier notifier, TurnWriter writer, TurnSettings settings, TimeProvider clock, ILogger<ResumeTurn> logger, CancellationToken ct)
    {
        LoadedTurn? loaded = null;
        string? cannot = null;
        try
        {
            loaded = await TurnLoader.LoadAsync(store, snapshots, cmd.ThreadId, cmd.TurnId, ct);
        }
        catch (TurnCannotRunException e)
        {
            cannot = e.Message;
        }
        if (loaded is null && cannot is null)
        {
            logger.LogInformation("Turn {TurnId} has no record; nothing to resume.", cmd.TurnId);
            return [];
        }

        var lease = TurnSettings.Lease(settings.Timeout);
        TurnRecord? record = null;
        var claim = await ThreadClaim.TakeAsync(writer, cmd.ThreadId, cmd.TurnId, ClaimKind.Resume, null, async w =>
        {
            record = w.Record!;
            var now = clock.GetUtcNow();
            if (cannot is not null)
            {
                w.Stream.AppendOne(new TurnFailed(cmd.TurnId, cannot.Length <= 500 ? cannot : cannot[..500]));
                return;
            }
            w.Stream.AppendOne(new TurnResumed(cmd.TurnId, now));
            await w.Outbox.PublishAsync(new DecideNext(cmd.ThreadId, cmd.TurnId, record.Step + 1));
            await w.Outbox.ScheduleAsync(new CheckTurn(cmd.ThreadId, cmd.TurnId), now + lease);
        }, settings, clock, logger, ct);

        var notice = loaded?.Context ?? (record is null ? null : await TurnLoader.NoticeContextAsync(store, record, CancellationToken.None));
        if (notice is not null)
            await TurnNotices.InterruptedAsync(notifier, logger, claim.Interrupted, closed => notice with { Turn = new TurnId(closed.TurnId) },
                loaded?.AgentNames ?? new Dictionary<string, string>());

        switch (claim.Outcome)
        {
            case ClaimOutcome.RetryAfter:
                // Nothing written: the same message comes back and claims again.
                return [cmd.DelayedFor(claim.Delay)];
            case ClaimOutcome.Done:
                return [];
        }

        if (cannot is not null)
        {
            logger.LogWarning("Turn {TurnId} cannot go on after its approvals: {Reason}", cmd.TurnId, cannot);
            if (notice is not null)
                await TurnNotices.NotifyAsync(logger, () => notifier.TurnFailed(notice, TurnNotices.FailureMessage("The agent"), cannot,
                    everyone: record?.Mode == TurnMode.Required));
            return [];
        }

        await TurnNotices.NotifyAsync(logger, () => notifier.TurnStarted(loaded!.Context));
        return [];
    }
}

/// <summary>
/// Declines an approval nobody answered. Scheduled for its expiry ("expired"), or sent at once when its owner leaves
/// the room ("owner-left"). It acts only on an approval that is still pending and still due for that reason (lapsed,
/// or the owner really gone); otherwise it does nothing.
/// </summary>
public static class ExpireApprovalHandler
{
    public static async Task Handle(ExpireApproval cmd, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier,
        TurnSettings settings, TimeProvider clock, ILogger<ExpireApproval> logger, CancellationToken ct)
    {
        var outcome = await Approvals.DecideAsync(writer, settings, clock, cmd.ThreadId, cmd.TurnId, cmd.CallId, async scene =>
        {
            var approval = scene.Approval;
            if (cmd.Reason == Approvals.OwnerLeftReason && !scene.OwnerInRoom)
                return new ApprovalVerdict(ApprovalAnswer.Decided, ApprovalDecision.Decline(null, Approvals.OwnerLeftReason,
                    Approvals.OwnerLeft(await scene.NameOfAsync(approval.Owner))));
            if (approval.ExpiresAt <= scene.Now)
                return new ApprovalVerdict(ApprovalAnswer.Decided, ApprovalDecision.Decline(null, Approvals.Expired, Approvals.NobodyInTime));
            return new ApprovalVerdict(ApprovalAnswer.NotFound);
        }, ct);

        if (outcome.Decision is null)
        {
            logger.LogInformation("Approval of call {CallId} of turn {TurnId} needs no {Reason}; leaving it.", cmd.CallId, cmd.TurnId, cmd.Reason);
            return;
        }
        await Approvals.AnnounceAsync(outcome, store, notifier, logger);
    }
}
