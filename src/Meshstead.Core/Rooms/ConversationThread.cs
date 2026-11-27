using JasperFx.Events;

namespace Meshstead.Rooms;

/// <summary>Inline snapshot of a thread stream (stream id = ThreadId).</summary>
public sealed class ConversationThread
{
    public Guid Id { get; set; }
    public Guid RoomId { get; set; }
    public Guid OrgId { get; set; }
    public string Title { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>The person who started the thread (<see cref="ThreadStarted.StartedBy"/>); null on a snapshot stored before this field (<see cref="ThreadStarter.OfAsync"/> reads it from the stream).</summary>
    public Guid? StartedBy { get; set; }
    /// <summary>When the thread was closed (deleted); null while it is open.</summary>
    public DateTimeOffset? ClosedAt { get; set; }
    public Guid? ClosedBy { get; set; }
    /// <summary>A closed thread is written by nothing: every writer checks this under the thread's lock.</summary>
    public bool Closed => ClosedAt is not null;
    public Guid? ActiveTurn { get; set; }
    /// <summary>Agents listening in this thread, by agent id.</summary>
    public Dictionary<string, Engagement> Engaged { get; set; } = [];
    /// <summary>
    /// Agents a person sent away (<see cref="DisengageReason.Dismissed"/>) and nobody has named since: a sole person's untagged
    /// message does not bring them back. Idle and drift endings are not in it. Empty on a snapshot stored before this field.
    /// </summary>
    public HashSet<string> Dismissed { get; set; } = [];
    /// <summary>
    /// When a person last sent each agent away (<see cref="DisengageReason.Dismissed"/>), by agent id. Never cleared: naming the agent
    /// again takes it out of <see cref="Dismissed"/> for its later turns, but a turn already running when it was sent away stays
    /// stopped (<see cref="SentAway"/>). Empty on a snapshot stored before this field.
    /// </summary>
    public Dictionary<string, DateTimeOffset> DismissedAt { get; set; } = [];
    /// <summary>Running turns a person pressed Stop on (<see cref="TurnStopRequested"/>); a turn leaves when it ends.</summary>
    public HashSet<Guid> StoppedTurns { get; set; } = [];
    /// <summary>The latest queued trigger message per agent (the debounce's "newest").</summary>
    public Dictionary<string, Guid> LastQueued { get; set; } = [];
    /// <summary>Tool calls waiting on a person, keyed <see cref="TurnStepRecord.CallKey"/>; they leave when decided or when their turn ends.</summary>
    public Dictionary<string, PendingApproval> PendingApprovals { get; set; } = [];
    /// <summary>Turns waiting for the thread, in arrival order; the first is handed the thread when it frees.</summary>
    public List<QueuedTurn> Waiting { get; set; } = [];
    /// <summary>The input size of each agent's latest model call, by agent id; compaction forgets them.</summary>
    public Dictionary<string, long> LastInputTokens { get; set; } = [];
    /// <summary>
    /// When the chat first recorded outside content: a result from outside (<see cref="ToolCallCompleted.Outside"/>), or a job's post
    /// that is not a trigger. Set once and never cleared, not by compaction nor by anything else; a new chat starts clean. Null on a
    /// snapshot stored before it was kept (which <see cref="OutsideTracked"/> then reads as marked).
    /// </summary>
    public DateTimeOffset? ReadOutsideAt { get; set; }
    /// <summary>The chat was started keeping its mark (<see cref="ThreadStarted.OutsideTracked"/>); false on a chat, or a snapshot, from before.</summary>
    public bool OutsideTracked { get; set; }

    /// <summary>Whether messages posted in this chat are currently off the record (<see cref="RecordingChanged"/>).</summary>
    public bool OffRecord { get; set; }

    /// <summary>When the first off-record message was posted in this chat; null when none has been.</summary>
    public DateTimeOffset? FirstOffRecordAt { get; set; }

    /// <summary>
    /// The chat has read outside content: a result from outside, or a job's post that is not a trigger, recorded in it; or it was
    /// started before this was kept. Never cleared; a new chat starts clean. The one definition of the chat's mark.
    /// </summary>
    public bool ReadOutside => ReadOutsideAt is not null || !OutsideTracked;

    /// <summary>
    /// The one stop rule: <paramref name="turn"/> is a listening (Optional) turn whose agent a person sent away: the agent is in
    /// <see cref="Dismissed"/>, or the turn started at or before its agent was last sent away (<see cref="DismissedAt"/>), so naming
    /// the agent again does not bring back the turn it was sent away from. A named turn is never stopped by it, and a turn with no
    /// mode reads as named. An idle or drift lapse is in neither, so it never stops a turn that has started. Read only under the thread lock,
    /// on the thread as that lock read it, by: the step write (its calls are refused and the turn ends), the reply write (it
    /// says nothing), ask time (no card), a person's grant (a decline), and the <c>ExpireApproval("sent-away")</c> verdict.
    /// </summary>
    /// <summary>
    /// Why <paramref name="turn"/> must stop, or null: <see cref="StopReasons.Stopped"/> when a person pressed Stop on it, else
    /// <see cref="StopReasons.SentAway"/> when <see cref="SentAway"/> holds. Every place that stops a turn reads this, under the thread lock.
    /// </summary>
    public string? StopReason(TurnRecord turn) =>
        StoppedTurns.Contains(turn.Id) ? StopReasons.Stopped : SentAway(turn) ? StopReasons.SentAway : null;

    public bool SentAway(TurnRecord turn) =>
        (turn.Mode ?? TurnMode.Required) == TurnMode.Optional
        && (Dismissed.Contains(turn.Agent)
            || DismissedAt.TryGetValue(turn.Agent, out var at) && turn.StartedAt is { } started && started <= at);

    public static ConversationThread Create(IEvent<ThreadStarted> e) => new()
    {
        Id = e.Data.ThreadId,
        RoomId = e.Data.RoomId,
        OrgId = e.Data.OrgId,
        Title = e.Data.Title,
        StartedAt = e.Timestamp,
        StartedBy = e.Data.StartedBy,
        OutsideTracked = e.Data.OutsideTracked,
    };

    public void Apply(ThreadClosed e)
    {
        ClosedAt = e.At;
        ClosedBy = e.By;
    }

    public void Apply(TurnStarted e)
    {
        ActiveTurn = e.TurnId;
        StopWaiting(e.TurnId);
    }
    public void Apply(TurnCompleted e) => End(e.TurnId);
    public void Apply(TurnFailed e) => End(e.TurnId);
    public void Apply(TurnPassed e) => End(e.TurnId);
    public void Apply(TurnSkipped e) => StopWaiting(e.TurnId);

    public void Apply(TurnWaiting e)
    {
        if (Waiting.Any(w => w.TurnId == e.TurnId)) return;
        Waiting.Add(new QueuedTurn
        {
            TurnId = e.TurnId,
            TriggerMessageId = e.TriggerMessageId,
            Agent = e.Agent,
            Mode = e.Mode,
            NamedPlainly = e.NamedPlainly,
            At = e.At,
            Resume = e.Resume,
        });
    }

    private void StopWaiting(Guid turnId) => Waiting.RemoveAll(w => w.TurnId == turnId);

    public void Apply(TurnParked e) { if (ActiveTurn == e.TurnId) ActiveTurn = null; }
    public void Apply(TurnResumed e)
    {
        ActiveTurn = e.TurnId;
        StopWaiting(e.TurnId);
    }

    public void Apply(TurnStepDecided e)
    {
        if (e.Usage?.InputTokens is { } input) LastInputTokens[e.Agent] = input;
    }

    public void Apply(ThreadCompacted e) => LastInputTokens.Clear();

    /// <summary>A result from outside marks the chat, the first time only (<see cref="ReadOutsideAt"/>).</summary>
    public void Apply(ToolCallCompleted e)
    {
        if (e.Outside) ReadOutsideAt ??= e.At;
    }

    public void Apply(ApprovalRequested e) =>
        PendingApprovals[TurnStepRecord.CallKey(e.TurnId, e.CallId)] = PendingApproval.From(e);

    public void Apply(ApprovalDecided e) => PendingApprovals.Remove(TurnStepRecord.CallKey(e.TurnId, e.CallId));

    /// <summary>A turn ended: it no longer holds the thread, and nobody can approve what it was waiting on.</summary>
    public void Apply(TurnStopRequested e) => StoppedTurns.Add(e.TurnId);

    private void End(Guid turnId)
    {
        if (ActiveTurn == turnId) ActiveTurn = null;
        StoppedTurns.Remove(turnId);
        StopWaiting(turnId);
        foreach (var key in PendingApprovals.Where(p => p.Value.TurnId == turnId).Select(p => p.Key).ToList())
            PendingApprovals.Remove(key);
    }

    public void Apply(AgentEngaged e)
    {
        Engaged[e.Agent] = new Engagement { EngagedAt = e.At, LastActivity = e.At, PeopleMessagesSince = 0 };
        Dismissed.Remove(e.Agent); // naming the agent again brings it back
    }

    public void Apply(AgentDisengaged e)
    {
        Engaged.Remove(e.Agent);
        if (e.Reason != DisengageReason.Dismissed) return;
        Dismissed.Add(e.Agent);
        DismissedAt[e.Agent] = e.At;
    }

    public void Apply(TurnQueued e) => LastQueued[e.Agent] = e.TriggerMessageId;

    public void Apply(RecordingChanged e) => OffRecord = e.OffRecord;

    /// <summary>
    /// People's messages count towards drift; the agent's own post resets it and the idle clock. A job's post does neither: no person
    /// spoke, and no listening agent did. A job's post that is not its trigger (an output post, a notice, or one whose part is missing:
    /// when in doubt it is outside) marks the chat (<see cref="ReadOutsideAt"/>); a trigger is its owner's own instruction (confirmed on
    /// the card, or written from their own words in a clean private chat).
    /// </summary>
    public void Apply(MessagePosted e)
    {
        if (e.OffRecord) FirstOffRecordAt ??= e.At;
        if (e.AuthorKind == AuthorKind.Job && e.Job?.Part != JobPart.Trigger) ReadOutsideAt ??= e.At;
        if (e.AuthorKind == AuthorKind.Job) return;
        if (e.AuthorKind == AuthorKind.Person)
        {
            foreach (var engagement in Engaged.Values) engagement.PeopleMessagesSince++;
        }
        else if (Engaged.TryGetValue(e.AuthorId, out var mine))
        {
            mine.LastActivity = e.At;
            mine.PeopleMessagesSince = 0;
        }
    }
}

/// <summary>A turn waiting for its thread (<see cref="TurnWaiting"/>): enough to send its start again.</summary>
public sealed class QueuedTurn
{
    public Guid TurnId { get; set; }
    public Guid TriggerMessageId { get; set; }
    public string Agent { get; set; } = "";
    public TurnMode Mode { get; set; }
    public bool NamedPlainly { get; set; }
    public DateTimeOffset At { get; set; }
    /// <summary>A parked turn waiting to carry on: it is handed a <c>ResumeTurn</c>, not a <c>RunTurn</c>.</summary>
    public bool Resume { get; set; }
}

/// <summary>A tool call parked on a person's decision, as the thread shows it.</summary>
public sealed class PendingApproval
{
    public Guid TurnId { get; set; }
    public int Step { get; set; }
    public string CallId { get; set; } = "";
    public string Agent { get; set; } = "";
    public string Tool { get; set; } = "";
    public string ArgumentsJson { get; set; } = "";
    /// <summary>The person who asked, and so who the call acts for.</summary>
    public Guid Owner { get; set; }
    /// <summary>The scope, as text, of what the call acts on.</summary>
    public string Target { get; set; } = "";
    /// <summary>Who may see the approval card.</summary>
    public List<Guid> Audience { get; set; } = [];
    public List<string> SourceTags { get; set; } = [];
    public string Reason { get; set; } = "";
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    /// <summary>The call's addresses the turn had seen (<see cref="ApprovalRequested.SeenUrls"/>); null before Task 17.</summary>
    public List<string>? SeenUrls { get; set; }
    /// <summary>What "allow for this turn" would cover (<see cref="ApprovalRequested.TurnKey"/>); null: the card does not offer it.</summary>
    public string? TurnKey { get; set; }
    /// <summary>What "always allow" would cover (<see cref="ApprovalRequested.StandingKey"/>); null: the card does not offer it.</summary>
    public string? StandingKey { get; set; }
    /// <summary>One line naming the standing rule "always allow" would make.</summary>
    public string? StandingLabel { get; set; }
    /// <summary>What "allow for this turn" covers, in words (<see cref="ApprovalRequested.TurnLabel"/>); null: the card does not offer it.</summary>
    public string? TurnLabel { get; set; }
    /// <summary>
    /// Whether the call's turn had read content from outside when it asked (<see cref="ApprovalRequested.ReadOutside"/>); its grant is sent
    /// with it. Null before it was kept, which the grant reads as read.
    /// </summary>
    public bool? ReadOutside { get; set; }

    /// <summary>The pending approval an <see cref="ApprovalRequested"/> describes.</summary>
    public static PendingApproval From(ApprovalRequested e) => new()
    {
        TurnId = e.TurnId,
        Step = e.Step,
        CallId = e.CallId,
        Agent = e.Agent,
        Tool = e.Tool,
        ArgumentsJson = e.ArgumentsJson,
        Owner = e.Owner,
        Target = e.Target,
        Audience = [.. e.Audience],
        SourceTags = [.. e.SourceTags],
        Reason = e.Reason,
        RequestedAt = e.At,
        ExpiresAt = e.ExpiresAt,
        SeenUrls = e.SeenUrls is null ? null : [.. e.SeenUrls],
        TurnKey = e.TurnKey,
        StandingKey = e.StandingKey,
        StandingLabel = e.StandingLabel,
        TurnLabel = e.TurnLabel,
        ReadOutside = e.ReadOutside,
    };
}

public sealed class Engagement
{
    public DateTimeOffset EngagedAt { get; set; }
    /// <summary>Last time the agent was named or posted; the idle clock runs from here.</summary>
    public DateTimeOffset LastActivity { get; set; }
    /// <summary>People's messages since the agent was last named or last posted.</summary>
    public int PeopleMessagesSince { get; set; }
}
