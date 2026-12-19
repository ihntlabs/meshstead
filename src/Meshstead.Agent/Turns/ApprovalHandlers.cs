using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Orgs;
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
    /// <summary>A grant asked to reach further than the card offers (<see cref="Approvals.CantWiden"/>); nothing was written.</summary>
    CannotWiden,
}

/// <summary>How far a person's grant reaches: this call, the rest of its turn, or always (Task 19).</summary>
public enum ApprovalMode { Once, Turn, Always }

/// <summary>
/// A decision to write: a grant, or a decline with the words the model is given as the call's result. <see cref="Mode"/> is
/// how far a grant reaches; a decline is always <see cref="ApprovalMode.Once"/>.
/// </summary>
public sealed record ApprovalDecision(bool Granted, Guid? By, string Reason, string Content, ApprovalMode Mode = ApprovalMode.Once)
{
    public static ApprovalDecision Grant(Guid by, ApprovalMode mode = ApprovalMode.Once) => new(true, by, "granted", "", mode);
    public static ApprovalDecision Decline(Guid? by, string reason, string content) => new(false, by, reason, content);
}

/// <summary>What a decider concluded: how to answer, and the decision to write, if any.</summary>
public sealed record ApprovalVerdict(ApprovalAnswer Answer, ApprovalDecision? Decision = null);

/// <summary>
/// Everything a decision is made from, read under the thread lock: the approval, the turn's record, the thread, and
/// its room and org as they are now.
/// </summary>
public sealed record ApprovalScene(PendingApproval Approval, TurnRecord Record, ConversationThread Thread, Room? Room,
    OrgSnapshot Org, IQuerySession Session, DateTimeOffset Now)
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
    public const string SomeoneElses = "This belongs to someone else.";
    public const string NobodyInTime = "Nobody approved this in time.";
    public const string Expired = "expired";
    public const string OwnerLeftReason = "owner-left";
    /// <summary>
    /// A room was archived: its waiting cards are declined with this reason, and a turn that meets the archived room ends with it
    /// (<see cref="TurnLoader.LoadAsync"/>). Declined only while the room is still archived (a restore in between cancels nothing).
    /// </summary>
    public const string RoomArchivedReason = "room-archived";
    /// <summary>A grant of a call stored without its keys checked (<see cref="SecretForms.Unchecked"/>): refused, never run.</summary>
    public const string UncheckedReason = "unchecked";
    /// <summary>A grant for the turn (or always) of a card that does not offer it.</summary>
    public const string CantWiden = "This approval can't be widened.";
    /// <summary>A call a turn allowance would have run, declined because its turn can no longer act in its room.</summary>
    public const string CannotRunHere = "This turn can no longer act in its room, so this was not run.";

    /// <summary>How a call that was declined ends: refused when its arguments were never checked for keys, else denied.</summary>
    public static ToolOutcome DeclinedOutcome(string reason) => reason == UncheckedReason ? ToolOutcome.Refused : ToolOutcome.Denied;

    public static string Declined(string name) => $"{name} declined this.";
    public static string OwnerLeft(string name) => $"{name} is no longer in this room.";
    /// <summary>The words the model is given for a call declined because its room was archived.</summary>
    public const string RoomArchived = "This room is archived, so this was not run.";
    public const string RoomGone = "This room is being deleted, so this was not run.";
    /// <summary>
    /// The words the model is given for a call not run because a person sent its agent away from a listening turn
    /// (<see cref="ConversationThread.SentAway"/>); the turn ends with <see cref="SentAwayReason"/>.
    /// </summary>
    public const string SentAway = "You were sent away, so this was not run.";
    /// <summary>
    /// The reason a person's Send away gives: a listening turn it stops passes with it (<see cref="TurnPassed.Reason"/>), and
    /// a card it withdraws is declined with it (<see cref="ApprovalDecided.Reason"/>).
    /// </summary>
    public const string SentAwayReason = StopReasons.SentAway;

    /// <summary>The words the model is given for a call not run because a person pressed Stop on its turn.</summary>
    public const string Stopped = "Stopped by a person, so this was not run.";

    /// <summary>The reason Stop gives: the turn passes with it, and a card it withdraws is declined with it.</summary>
    public const string StoppedReason = StopReasons.Stopped;

    /// <summary>The reason an unattended job with <see cref="Job.DenyAndCarryOn"/> declines a call instead of parking on a card.</summary>
    public const string DenyAndCarryOnReason = "deny-and-carry-on";

    /// <summary>The words the model is given when a job with <see cref="Job.DenyAndCarryOn"/> declines an unapproved call and carries on.</summary>
    public const string DenyAndCarryOnContent = "Denied automatically because this job is set to deny and carry on rather than wait for approval.";

    /// <summary>The words for a call not run for <paramref name="reason"/> (<see cref="ConversationThread.StopReason"/>).</summary>
    public static string RefusalFor(string reason) => reason == StoppedReason ? Stopped : SentAway;

    private static readonly ApprovalOutcome Nothing = new(ApprovalAnswer.NotFound, null, null, null);

    /// <summary>
    /// Decides the approval of call <paramref name="callId"/> of a turn. <paramref name="decide"/> runs under the thread
    /// lock, once per attempt, with the scene read afresh; whatever it returns is written in the same transaction. A
    /// grant also sends the call to run (<see cref="ToolSends"/>): approved, for the approval's target, with a context rebuilt
    /// from the room as it is now, due to start within <see cref="TurnSettings.ToolStartWindow"/>, and with the budget stored on
    /// the call; the grant says when that call must have ended (<see cref="ApprovalDecided.CallsEndBy"/>). A decline appends the
    /// call's denied result and moves the turn on. A grant on a listening turn whose agent was sent away
    /// (<see cref="ConversationThread.SentAway"/>) is a decline "sent-away" by nobody instead: the call never runs.
    /// "By X for Y": <c>OnBehalfOf</c> is the owner whenever someone else decided.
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
            var org = await new MartenOrgSnapshotSource(session).GetAsync(new OrgId(thread.OrgId), ct);

            var verdict = await decide(new ApprovalScene(pending, record, thread, room, org, session, now));
            outcome = new ApprovalOutcome(verdict.Answer, pending, null, record);
            if (verdict.Decision is not { } decision) return;
            // A call stored with placeholders where its arguments couldn't be checked for keys never runs, granted or not.
            if (decision.Granted && pending.ArgumentsJson.Contains(SecretForms.Unchecked, StringComparison.Ordinal))
                decision = ApprovalDecision.Decline(decision.By, UncheckedReason, SecretForms.NotChecked);
            // A listening turn whose agent a person sent away runs nothing more, even with a yes: the Send away's withdrawal of this
            // card has not landed yet. Nobody declined it, so it is recorded as the withdrawal is, by nobody.
            if (decision.Granted && thread.StopReason(record) is { } stop)
                decision = ApprovalDecision.Decline(null, stop, RefusalFor(stop));
            // Built only for a grant, so a card someone may not see, or may not act on, costs no more than none at all.
            var isAcpPermission = string.Equals(pending.Target, AcpApprovals.Target, StringComparison.Ordinal);
            var context = decision.Granted && !isAcpPermission && room is not null ? await ContextAsync(session, record, room, org, ct) : null;
            if (decision.Granted && !isAcpPermission && context is null)
            {
                // Fail closed: a grant is only ever sent with a context the room still supports.
                outcome = outcome with { Answer = ApprovalAnswer.CannotRun };
                return;
            }

            if (isAcpPermission)
            {
                // ACP dual-surface permission cards never publish ExecuteTool or DecideNext: meshstead-node resumes the stdio agent directly.
                if (decision.Granted)
                {
                    var key = decision.Mode switch
                    {
                        ApprovalMode.Turn => pending.TurnLabel is null ? null : pending.TurnKey,
                        ApprovalMode.Always => pending.StandingKey,
                        _ => null,
                    };
                    if (decision.Mode != ApprovalMode.Once && key is null)
                    {
                        outcome = outcome with { Answer = ApprovalAnswer.CannotWiden };
                        return;
                    }
                    if (decision.Mode == ApprovalMode.Always && decision.By != pending.Owner)
                    {
                        outcome = outcome with { Answer = ApprovalAnswer.Forbidden };
                        return;
                    }
                    var modeString = decision.Mode switch
                    {
                        ApprovalMode.Turn => ApprovalModes.Turn,
                        ApprovalMode.Always => ApprovalModes.Always,
                        _ => ApprovalModes.Once,
                    };
                    var forTurn = modeString == ApprovalModes.Turn;
                    w.Stream.AppendOne(new ApprovalDecided(turnId, pending.Step, callId, true, decision.By,
                        decision.By is { } by && by != pending.Owner ? pending.Owner : null, "granted", now,
                        CallsEndBy: null, Mode: modeString, Rule: null,
                        AllowTool: forTurn ? pending.Tool : null,
                        AllowTarget: forTurn ? pending.Target : null,
                        AllowKey: forTurn ? pending.TurnKey : null));
                    w.Stream.AppendOne(DeclinedResult(thread, record, pending.Step, callId, ToolOutcome.Succeeded,
                        "Approved for external ACP agent.", now));
                }
                else
                {
                    w.Stream.AppendOne(new ApprovalDecided(turnId, pending.Step, callId, false, decision.By,
                        decision.By is { } by && by != pending.Owner ? pending.Owner : null, decision.Reason, now));
                    w.Stream.AppendOne(DeclinedResult(thread, record, pending.Step, callId, DeclinedOutcome(decision.Reason),
                        decision.Content, now));
                }
                outcome = outcome with { Decision = decision };
                return;
            }

            if (decision.Granted)
            {
                // A grant reaches only as far as the card offers: for the turn, its turn key; always, its standing key. A card
                // with no words for what the turn covers (one from before they existed) does not offer the turn.
                var key = decision.Mode switch
                {
                    ApprovalMode.Turn => pending.TurnLabel is null ? null : pending.TurnKey,
                    ApprovalMode.Always => pending.StandingKey,
                    _ => null,
                };
                if (decision.Mode != ApprovalMode.Once && key is null)
                {
                    outcome = outcome with { Answer = ApprovalAnswer.CannotWiden };
                    return;
                }
                // A standing rule is only ever its owner's own: nobody makes one for somebody else.
                if (decision.Mode == ApprovalMode.Always && decision.By != pending.Owner)
                {
                    outcome = outcome with { Answer = ApprovalAnswer.Forbidden };
                    return;
                }
                var rule = decision.Mode == ApprovalMode.Always
                    ? await StandingRules.MakeAsync(session, thread, pending, key!, now, ct)
                    : (Guid?)null;
                await SendGrantedAsync(w, settings, threadId, record, pending, context!, decision.By!.Value,
                    decision.Mode switch
                    {
                        ApprovalMode.Turn => ApprovalModes.Turn,
                        ApprovalMode.Always => ApprovalModes.Always,
                        _ => ApprovalModes.Once,
                    }, key, rule, now);
            }
            else
            {
                w.Stream.AppendOne(new ApprovalDecided(turnId, pending.Step, callId, false, decision.By,
                    decision.By is { } by && by != pending.Owner ? pending.Owner : null, decision.Reason, now));
                w.Stream.AppendOne(DeclinedResult(thread, record, pending.Step, callId, DeclinedOutcome(decision.Reason),
                    decision.Content, now));
                await ToolReplies.MoveOnAsync(w, threadId, record, record.OpenCalls.Where(o => o.CallId != callId).ToList(), now);
            }
            outcome = outcome with { Decision = decision };
        }, ct);

        return wrote ? outcome : Nothing;
    }

    /// <summary>
    /// Writes a grant of <paramref name="approval"/> and sends its call to run, in the write <paramref name="w"/>: the one way an
    /// approved call is sent, whether a person pressed the button (<see cref="DecideAsync"/>) or an earlier grant covers it
    /// (<see cref="ToolApprovalNeededHandler"/>). It appends <see cref="ApprovalDecided"/>, granted, by <paramref name="by"/>,
    /// with <c>OnBehalfOf</c> the owner whenever someone else decided, and <paramref name="mode"/> and <paramref name="rule"/>;
    /// a grant for the turn (<see cref="ApprovalModes.Turn"/>) also names what it allows (the approval's tool, target and turn
    /// key), which the turn's record keeps. The call is sent approved, as its owner, for exactly the approval's target and
    /// under <paramref name="approvedKey"/> (null for "once") and, with a key, <paramref name="mode"/> as its
    /// <c>ApprovedMode</c> (the tool matches the key against that mode's key only), and always with the approval's standing key as its
    /// <c>CardStandingKey</c> (the tool must still name it, in every mode), with <paramref name="context"/> (the turn's, rebuilt from the
    /// room as it is now), what the turn has read, its seen addresses, the budget stored on the
    /// call (so a long tool's goes to the sandbox queue), and <see cref="TurnSettings.ToolStartWindow"/> to start in. The grant
    /// says when that call must have ended (<see cref="ApprovalDecided.CallsEndBy"/>). It moves the turn nowhere: the call is
    /// now running, and its result does that.
    /// </summary>
    public static async Task<ApprovalDecided> SendGrantedAsync(TurnWrite w, TurnSettings settings, Guid threadId, TurnRecord record,
        PendingApproval approval, TurnContext context, Guid by, string mode, string? approvedKey, Guid? rule, DateTimeOffset now)
    {
        var callId = approval.CallId;
        // No envelope here: a person's grant runs in its HTTP request, an allowance's in ToolApprovalNeeded's handler. The current
        // span is that request's or that message's (nothing in the grant makes another current), and either is the one to tag.
        JobSpans.Tag(System.Diagnostics.Activity.Current, context);
        // The call's budget and result cap were decided with its step and stored on it; the grant copies them and needs no agent.
        var open = record.OpenCalls.First(o => o.CallId == callId);
        var budget = open.BudgetSeconds;
        var startBy = now + settings.ToolStartWindow;
        // An ordinary call (no budget) runs for at most an ordinary tool's time.
        var callsEndBy = startBy + (budget is { } b ? TimeSpan.FromSeconds(b) : ToolLimits.Ordinary) + TurnSettings.CallMargin;
        var forTurn = mode == ApprovalModes.Turn;
        var decided = new ApprovalDecided(record.Id, approval.Step, callId, true, by, by != approval.Owner ? approval.Owner : null, "granted", now,
            callsEndBy, mode, rule, forTurn ? approval.Tool : null, forTurn ? approval.Target : null, forTurn ? approval.TurnKey : null);
        w.Stream.AppendOne(decided);

        // The tool runs as the owner: an admin's approval lets the owner's action through, it does not make it theirs.
        // It carries what the turn has read and who it speaks to now, for the workspace it may change.
        await ToolSends.SendAsync(w, new ExecuteTool(threadId, record.Id, approval.Step,
            new ToolCall(callId, approval.Tool, approval.ArgumentsJson), TurnContextWire.From(context),
            startBy, Approved: true, ApprovedTarget: approval.Target, BudgetSeconds: budget, MaxResultChars: open.MaxResultChars,
            ApprovedKey: approvedKey,
            ApprovedMode: approvedKey is null ? null : mode,
            // The standing key the card showed, on every grant whatever its mode: the call runs only while the tool still names it, so a
            // grant once or for the turn binds what the card named (the account a connection acts on) as "always" does.
            CardStandingKey: approval.StandingKey), longTool: budget is not null);
        return decided;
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

    /// <summary>The result of a call that was declined and never ran: scoped to the thread's room.</summary>
    internal static ToolCallCompleted DeclinedResult(ConversationThread thread, TurnRecord record, int step,
        string callId, ToolOutcome outcome, string content, DateTimeOffset now)
    {
        var scope = AgentId.TryParse(record.Agent, out _)
            ? Scope.Room(new RoomId(thread.RoomId))
            : Scope.Person(new PersonId(record.Speaker));
        return new ToolCallCompleted(record.Id, step, callId, outcome, content, scope.ToString(), false, now);
    }

    /// <summary>
    /// The turn's context from the room as it is now, its audience pinned to who it started with; null when the speaker
    /// or the agent has left it.
    /// </summary>
    internal static async Task<TurnContext?> ContextAsync(IQuerySession session, TurnRecord record, Room room, OrgSnapshot org, CancellationToken ct)
    {
        var trigger = await session.LoadAsync<MessageRecord>(record.TriggerMessageId, ct);
        if (trigger is null || trigger.ThreadId != record.ThreadId || !AgentId.TryParse(record.Agent, out var agent)) return null;
        var agentDefinition = await session.LoadAsync<AgentDefinition>(record.Agent, ct);
        try
        {
            var ctx = TurnContextBuilder.Build(trigger, room, org, agent, record.Audience, record.InitiatedBy, agentDefinition, turnId: new TurnId(record.Id));
            return ctx.Turn.Value == record.Id ? ctx : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// A call that must be approved before it runs. Declined at once in a listening turn whose agent was sent away
/// (<see cref="ConversationThread.SentAway"/>, before anything else), when the speaker has left the room (checked again
/// under the thread lock), and when it acts on a person's things that are not the speaker's. A listening turn is otherwise
/// asked as a named one is: its card goes to its speaker, the author of the message it answers. Then, when an earlier card of
/// the same turn was allowed for the turn with this call's tool, target and turn key, and its asker may still approve this
/// one, it is granted at once ("turn-allowance"), with no card; or else, for a named (Required) turn only, when the asker has
/// an active standing rule for its tool, target and standing key, and may still approve it, it is granted by that rule
/// ("standing-rule"), with no card. Otherwise the approval is put to the people in the room:
/// the call is marked waiting, its expiry is scheduled, and when nothing else is still running the turn parks,
/// letting go of the thread. The target is the one the tool found on the server, never what the model said.
/// </summary>
public static class ToolApprovalNeededHandler
{
    public static async Task Handle(ToolApprovalNeeded msg, IDocumentStore store, IOrgSnapshotSource snapshots, TurnWriter writer,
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
                // First, before any cover: a listening turn whose agent was sent away is put no card and covered by nothing.
                thread.StopReason(record) is { } stop ? Approvals.RefusalFor(stop)
                : cannot is not null ? cannot
                // Before any cover is looked up: an allowance or a standing rule never sends a call in an archived room, or one being deleted.
                : room is { Archived: true } ? Approvals.RoomArchived
                : room is { Gone: true } ? Approvals.RoomGone
                : speakerLeft ? Approvals.OwnerLeft((await session.LoadAsync<Person>(record.Speaker, ct))?.DisplayName ?? "Someone")
                : Scope.TryParse(msg.Target, out var target) && target.Kind == ScopeKind.Person && target != Scope.Person(new PersonId(record.Speaker))
                    ? Approvals.SomeoneElses
                : null;
            if (refusal is not null)
            {
                declined = Approvals.DeclinedResult(thread, record, msg.Step, msg.CallId, ToolOutcome.Denied, refusal, now);
                w.Stream.AppendOne(declined);
                await ToolReplies.MoveOnAsync(w, msg.ThreadId, record, others, now);
                return;
            }

            if (call.Tool == Meshstead.Memories.MemoryTools.Save && thread.OffRecord)
            {
                declined = Approvals.DeclinedResult(thread, record, msg.Step, msg.CallId, ToolOutcome.Failed,
                    Meshstead.Memories.MemoryStore.OffRecordRefusal, now);
                w.Stream.AppendOne(declined);
                await ToolReplies.MoveOnAsync(w, msg.ThreadId, record, others, now);
                return;
            }

            // An earlier grant covers this call, and it is granted with no card: "allow for this turn" on an earlier card of
            // this turn, or else a standing rule of the turn's asker. A call stored with placeholders where its arguments
            // couldn't be checked for keys never runs (Task 17), so nothing covers it.
            Job? runningJob = Initiators.ByJob(record.InitiatedBy) && Initiators.JobOf(record.InitiatedBy) is { } jobId
                ? await JobStore.OwnedAsync(session, jobId, record.Speaker, thread.OrgId, ct)
                : null;
            var cover = room is null || call.ArgumentsJson.Contains(SecretForms.Unchecked, StringComparison.Ordinal) ? null
                : msg.TurnKey is { } turnKey && AllowanceFor(record, call.Tool, msg.Target, turnKey) is { } allowance
                    ? new Cover(allowance.GrantedBy, ApprovalModes.TurnAllowance, turnKey, null)
                // Looked up by the turn's asker, so a rule approves only its owner's own calls. Only on a named turn: "always" was
                // given for an agent named with @, so a listening turn gets a card instead (an untagged "ok" never reaches a rule).
                : msg.StandingKey is { } standingKey
                  && (record.Mode ?? TurnMode.Required) == TurnMode.Required
                  && await RuleFor(session, thread.OrgId, record.Speaker, call.Tool, msg.Target, standingKey, ct) is { } rule
                    ? new Cover(record.Speaker, ApprovalModes.StandingRule, standingKey, rule.Id)
                // Yolo mode: third cover on named (or job) turns when the card offers a turn key, the holder has yolo active on this
                // turn's scope (job or chat), and MayYolo permits it below.
                : msg.TurnKey is { } yoloKey
                  && (record.Mode ?? TurnMode.Required) == TurnMode.Required
                  && IsYoloCovered(thread, record, runningJob, now)
                    ? new Cover(record.Speaker, ApprovalModes.Yolo, yoloKey, null)
                : null;
            if (cover is not null)
            {
                var org = await new MartenOrgSnapshotSource(session).GetAsync(new OrgId(thread.OrgId), ct);
                var context = await Approvals.ContextAsync(session, record, room!, org, ct);
                if (context is null)
                {
                    // Fail closed, as a grant does: never sent with a context the room no longer supports.
                    declined = Approvals.DeclinedResult(thread, record, msg.Step, msg.CallId, ToolOutcome.Denied,
                        Approvals.CannotRunHere, now);
                    w.Stream.AppendOne(declined);
                    await ToolReplies.MoveOnAsync(w, msg.ThreadId, record, others, now);
                    return;
                }

                // The card that would be asked, for the turn's audience as it is now. Whoever gave the grant must still be able
                // to give it on this card, against the org as it is now: neither an allowance nor a rule ever runs a call for
                // someone who couldn't approve it. (An allowance's giver is the asker too, so when it fails here a rule would.)
                var allowed = Asked(msg, record, call, context, settings, now);
                var approval = PendingApproval.From(allowed);
                var by = new PersonId(cover.By);
                var threadRoom = new RoomId(thread.RoomId);
                var permitted = cover.Mode switch
                {
                    ApprovalModes.StandingRule => ApprovalAuthority.MayAlwaysAllow(by, approval, threadRoom, org),
                    ApprovalModes.Yolo => ApprovalAuthority.MayYolo(by, approval, threadRoom, org),
                    _ => ApprovalAuthority.MayAllowForTurn(by, approval, threadRoom, org),
                };
                if (permitted)
                {
                    // The turn's record of it: the card and its grant, in one write; the thread adds and drops the pending
                    // entry. No card is sent, no expiry scheduled, and the turn does not move: the call is running.
                    w.Stream.AppendOne(allowed);
                    await Approvals.SendGrantedAsync(w, settings, msg.ThreadId, record, approval, context, cover.By,
                        cover.Mode, cover.Key, cover.Rule, now);
                    return;
                }
                // Not covered after all: the card is put, made from the same reads under the lock.
                asked = allowed;
            }

            var cardDenyAndCarryOn = false;
            if (Initiators.BoardCardOf(record.InitiatedBy) is { } cardId)
            {
                var card = await session.LoadAsync<Meshstead.Boards.WorkCard>(cardId, ct);
                if (card is not null && card.OrgId == thread.OrgId)
                {
                    var board = await session.LoadAsync<Meshstead.Boards.WorkBoard>(card.BoardId, ct);
                    cardDenyAndCarryOn = board is { Archived: false, DenyAndCarryOn: true };
                }
            }

            if (runningJob is { DenyAndCarryOn: true, State: JobState.On } || cardDenyAndCarryOn)
            {
                asked = null;
                declined = Approvals.DeclinedResult(thread, record, msg.Step, msg.CallId, ToolOutcome.Denied,
                    Approvals.DenyAndCarryOnContent, now);
                w.Stream.AppendOne(declined);
                await ToolReplies.MoveOnAsync(w, msg.ThreadId, record, others, now);
                return;
            }

            asked ??= Asked(msg, record, call, loaded!.Context, settings, now);
            w.Stream.AppendOne(asked);
            await w.Outbox.ScheduleAsync(new ExpireApproval(msg.ThreadId, msg.TurnId, msg.CallId), asked.ExpiresAt);
            await w.Outbox.PublishAsync(new Meshstead.Messages.RequestDelivery(
                thread.OrgId,
                asked.Owner,
                thread.RoomId,
                msg.ThreadId,
                $"approval:{asked.TurnId:N}:{asked.CallId}",
                Meshstead.Delivery.DeliveryKind.ApprovalRequested,
                TurnId: asked.TurnId,
                CallId: asked.CallId,
                JobId: Initiators.JobOf(record.InitiatedBy)));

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
            await TurnNotices.NotifyAsync(logger, () => notifier.ApprovalRequested(loaded!.Context, PendingApproval.From(asked), record!.Mode == TurnMode.Optional));
        else if (declined is not null)
            await TurnNotices.NotifyAsync(logger, async () =>
            {
                if (await TurnLoader.NoticeContextAsync(store, record!, CancellationToken.None) is { } notice)
                    await notifier.ToolFinished(notice, msg.CallId, declined.Outcome);
            });
    }

    /// <summary>
    /// The allowance of this turn that covers a call under <paramref name="key"/>: one given under that key, or else, for a command with
    /// several dangers (<see cref="ApprovalKeys.Parts"/>), the first of a set holding one for each of its rules. Null when a rule has none.
    /// </summary>
    private static TurnAllowance? AllowanceFor(TurnRecord record, string tool, string target, string key)
    {
        TurnAllowance? Given(string k) => record.Allowances.FirstOrDefault(a => a.Tool == tool && a.Target == target && a.Key == k);
        if (Given(key) is { } exact) return exact;
        var parts = ApprovalKeys.Parts(key);
        var each = parts.Count > 1 ? parts.Select(Given).ToList() : [];
        return each.Count > 0 && each.All(a => a is not null) ? each[0] : null;
    }

    /// <summary>
    /// The standing rule of <paramref name="owner"/>'s that covers a call under <paramref name="key"/>: the rule for that key, or else, for a
    /// command with several dangers (<see cref="ApprovalKeys.Parts"/>), the first of the rules held for each of them. Null when one has none.
    /// Each is read with <see cref="StandingRules.FindAsync"/>, in key order, so two calls never take them in different orders.
    /// </summary>
    private static async Task<StandingApprovalRule?> RuleFor(IDocumentSession session, Guid orgId, Guid owner, string tool, string target,
        string key, CancellationToken ct)
    {
        if (await StandingRules.FindAsync(session, orgId, owner, tool, target, key, ct) is { } exact) return exact;
        var parts = ApprovalKeys.Parts(key);
        if (parts.Count < 2) return null;
        StandingApprovalRule? first = null;
        foreach (var part in parts)
        {
            if (await StandingRules.FindAsync(session, orgId, owner, tool, target, part, ct) is not { } rule) return null;
            first ??= rule;
        }
        return first;
    }

    /// <summary>
    /// Whether yolo mode is active for <paramref name="record"/> at <paramref name="now"/>: a job turn reads only its own
    /// <see cref="Job"/> (never its thread's chat yolo), and a person turn reads only that person's chat yolo on the thread.
    /// </summary>
    private static bool IsYoloCovered(ConversationThread thread, TurnRecord record, Job? runningJob, DateTimeOffset now)
    {
        if (Initiators.ByJob(record.InitiatedBy))
            return runningJob is { Yolo: true, State: JobState.On, MayEnableYolo: true };
        if (Initiators.IsUnattended(record.InitiatedBy))
            return false;

        return thread.IsYoloActive(record.Speaker, now);
    }

    /// <summary>What covers a call without a card: who gave the grant, its mode, the key it was given under, and the rule, if one.</summary>
    private sealed record Cover(Guid By, string Mode, string Key, Guid? Rule);

    /// <summary>
    /// The card the call asks for: for <paramref name="ctx"/>'s audience (who may see it),
    /// with the need's keys, so the card says what it may be widened to.
    /// </summary>
    private static ApprovalRequested Asked(ToolApprovalNeeded msg, TurnRecord record, OpenCall call, TurnContext ctx, TurnSettings settings,
        DateTimeOffset now) =>
        new(msg.TurnId, msg.Step, msg.CallId, record.Agent, call.Tool, call.ArgumentsJson,
            record.Speaker, msg.Target, [.. ctx.Audience.Select(p => p.Value).Order()],
            msg.Reason, now + settings.ApprovalLifetime, now, msg.TurnKey, msg.StandingKey, msg.StandingLabel, msg.TurnLabel);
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
    public static async Task<OutgoingMessages> Handle(ResumeTurn cmd, IDocumentStore store, IOrgSnapshotSource snapshots,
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

        // A turn the claim closed is announced from its own record, to its own pinned audience, not this turn's.
        await TurnNotices.InterruptedAsync(store, notifier, logger, claim.Interrupted, loaded?.AgentNames ?? new Dictionary<string, string>(),
            CancellationToken.None);
        var notice = loaded?.Context ?? (record is null ? null : await TurnLoader.NoticeContextAsync(store, record, CancellationToken.None));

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
                await TurnNotices.NotifyAsync(logger, () => notifier.TurnFailed(notice, TurnNotices.FailureMessage("The agent"), cannot));
            return [];
        }

        await TurnNotices.NotifyAsync(logger, () => notifier.TurnStarted(loaded!.Context, listening: record?.Mode == TurnMode.Optional));
        return [];
    }
}

/// <summary>
/// Declines an approval nobody answered. Scheduled for its expiry ("expired"), or sent at once when its owner leaves
/// the room ("owner-left"), its room is archived ("room-archived") or its agent is sent away ("sent-away"). It acts only on an
/// approval that is still pending and still due for that reason (lapsed, the owner really gone, the room still archived, a
/// listening turn whose agent was sent away while it ran, even if named again since: <see cref="ConversationThread.SentAway"/>);
/// otherwise it does nothing.
/// </summary>
public static class ExpireApprovalHandler
{
    public static async Task Handle(ExpireApproval cmd, IDocumentStore store, TurnWriter writer, ITurnNotifier notifier,
        TurnSettings settings, TimeProvider clock, ILogger<ExpireApproval> logger, CancellationToken ct,
        IAcpPermissionCoordinator? acpPermissions = null)
    {
        var outcome = await Approvals.DecideAsync(writer, settings, clock, cmd.ThreadId, cmd.TurnId, cmd.CallId, async scene =>
        {
            var approval = scene.Approval;
            if (cmd.Reason == Approvals.OwnerLeftReason && !scene.OwnerInRoom)
                return new ApprovalVerdict(ApprovalAnswer.Decided, ApprovalDecision.Decline(null, Approvals.OwnerLeftReason,
                    Approvals.OwnerLeft(await scene.NameOfAsync(approval.Owner))));
            if (cmd.Reason == Approvals.RoomArchivedReason && scene.Room is { Archived: true })
                return new ApprovalVerdict(ApprovalAnswer.Decided, ApprovalDecision.Decline(null, Approvals.RoomArchivedReason, Approvals.RoomArchived));
            // A person's Send away: a listening turn's card only. A named turn's card, or one whose agent was named again since, is left.
            // A person's Stop: any turn's card.
            if (cmd.Reason is Approvals.SentAwayReason or Approvals.StoppedReason && scene.Thread.StopReason(scene.Record) is { } stop)
                return new ApprovalVerdict(ApprovalAnswer.Decided, ApprovalDecision.Decline(null, stop, Approvals.RefusalFor(stop)));
            if (approval.ExpiresAt <= scene.Now)
                return new ApprovalVerdict(ApprovalAnswer.Decided, ApprovalDecision.Decline(null, Approvals.Expired, Approvals.NobodyInTime));
            return new ApprovalVerdict(ApprovalAnswer.NotFound);
        }, ct);

        if (outcome.Decision is null)
        {
            logger.LogInformation("Approval of call {CallId} of turn {TurnId} needs no {Reason}; leaving it.", cmd.CallId, cmd.TurnId, cmd.Reason);
            return;
        }
        if (acpPermissions is not null && string.Equals(outcome.Approval?.Target, AcpApprovals.Target, StringComparison.Ordinal))
        {
            try
            {
                await acpPermissions.NotifyServerDecisionAsync(cmd.TurnId, cmd.CallId, false, "deny", ct);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Failed to notify ACP permission coordinator for expired call {CallId} of turn {TurnId}.", cmd.CallId, cmd.TurnId);
            }
        }
        await Approvals.AnnounceAsync(outcome, store, notifier, logger);
    }
}
