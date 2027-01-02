using JasperFx.Events;
using Meshstead.Agents;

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
    /// <summary>The source thread this conversation was continued from, if any.</summary>
    public Guid? ContinuedFromThreadId { get; set; }
    /// <summary>Title of the source thread when this continuation was created.</summary>
    public string? ContinuedFromTitle { get; set; }
    /// <summary>The linked continuation thread created from this thread, if any.</summary>
    public Guid? ContinuedToThreadId { get; set; }
    /// <summary>Title of the linked continuation thread when it was created.</summary>
    public string? ContinuedToTitle { get; set; }
    /// <summary>When this thread was continued into a linked fresh thread.</summary>
    public DateTimeOffset? ContinuedAt { get; set; }
    /// <summary>Source thread this thread was branched from, if any.</summary>
    public Guid? BranchedFromThreadId { get; set; }
    /// <summary>Title of the source thread when this branch was created.</summary>
    public string? BranchedFromTitle { get; set; }
    /// <summary>Message in the source thread from which this branch diverged (for mid-thread Edit &amp; resend, the original message id on the parent stream).</summary>
    public Guid? BranchedFromMessageId { get; set; }
    /// <summary>Child branches created from messages in this thread, oldest first. Filtered against live non-closed, non-hidden threads at read time in ListThreadsEndpoint.</summary>
    public List<ThreadBranchEntry> Branches { get; set; } = [];
    /// <summary>Number of times this thread has been compacted (<see cref="ThreadCompacted"/>).</summary>
    public int CompactionCount { get; set; }
    /// <summary>When the thread was closed (deleted); null while it is open.</summary>
    public DateTimeOffset? ClosedAt { get; set; }
    public Guid? ClosedBy { get; set; }
    /// <summary>A closed thread is written by nothing: every writer checks this under the thread's lock.</summary>
    public bool Closed => ClosedAt is not null;
    public Guid? ActiveTurn { get; set; }
    /// <summary>The agent of <see cref="ActiveTurn"/>, when known; null when the thread is free.</summary>
    public string? ActiveAgent { get; set; }
    /// <summary>Parked turns waiting on approvals or resume hand-off, keyed by turn id with their agent id.</summary>
    public Dictionary<Guid, string> ParkedTurns { get; set; } = [];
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
    /// <summary>Queued <see cref="TurnMode.Required"/> turns still in Wolverine's outbox before <see cref="TurnWaiting"/> or <see cref="TurnStarted"/> is appended, keyed by turn id.</summary>
    public Dictionary<Guid, string> PendingRequiredTurns { get; set; } = [];
    /// <summary>All queued turns (both <see cref="TurnMode.Required"/> and debounced <see cref="TurnMode.Optional"/>) awaiting start/skip, keyed by turn id. Note: <see cref="PendingRequiredTurns"/> stays Required-only for agent-hop deduplication and existing unit tests.</summary>
    public Dictionary<Guid, string> PendingTurns { get; set; } = [];
    /// <summary>Finished turns superseded by Regenerate, Retry, Escalate, Edit &amp; resend, or DeleteMessage; excluded from <see cref="MartenConversationReader.ReadContextAsync"/> step queries and <c>DownloadZip</c> exports.</summary>
    public HashSet<Guid> SupersededTurns { get; set; } = [];
    /// <summary>Subset of <see cref="SupersededTurns"/> retired via <see cref="SupersedeKind.EditResend"/> (Edit &amp; resend or DeleteMessage); also excluded from live <see cref="Artifacts.ChatArtifactStore"/> and <c>TurnPartAdded</c> endpoints.</summary>
    public HashSet<Guid> RetiredTurns { get; set; } = [];
    /// <summary>Tool calls waiting on a person, keyed <see cref="TurnStepRecord.CallKey"/>; they leave when decided or when their turn ends.</summary>
    public Dictionary<string, PendingApproval> PendingApprovals { get; set; } = [];
    /// <summary>Turns waiting for the thread, in arrival order; the first is handed the thread when it frees.</summary>
    public List<QueuedTurn> Waiting { get; set; } = [];
    /// <summary>The input size of each agent's latest model call, by agent id; compaction forgets them.</summary>
    public Dictionary<string, long> LastInputTokens { get; set; } = [];
    /// <summary>Warm prompt-cache state per agent id; compaction clears it.</summary>
    public Dictionary<string, PromptCacheState> PromptCache { get; set; } = [];
    /// <summary>Audience-bound active structured checklist items per agent id; preserved across steps and thread compaction.</summary>
    public Dictionary<string, ActiveChecklist> ActiveChecklists { get; set; } = [];

    /// <summary>Whether messages posted in this chat are currently off the record (<see cref="RecordingChanged"/>).</summary>
    public bool OffRecord { get; set; }

    /// <summary>When the first off-record message was posted in this chat; null when none has been.</summary>
    public DateTimeOffset? FirstOffRecordAt { get; set; }

    /// <summary>Timestamp of the most recent message posted in this thread; null before any message.</summary>
    public DateTimeOffset? LastMessageAt { get; set; }

    /// <summary>Id of the most recent message posted in this thread; null before any message.</summary>
    public Guid? LastMessageId { get; set; }

    /// <summary>Default duration for chat yolo mode (8 hours).</summary>
    public static readonly TimeSpan YoloDuration = TimeSpan.FromHours(8);

    /// <summary>Minimum allowed chat yolo duration in minutes (15 minutes).</summary>
    public const int MinYoloDurationMinutes = 15;

    /// <summary>Maximum allowed chat yolo duration in minutes (24 hours).</summary>
    public const int MaxYoloDurationMinutes = 1440;

    /// <summary>Default chat yolo duration in minutes (8 hours).</summary>
    public const int DefaultYoloDurationMinutes = 480;

    /// <summary>Clamps an optional duration in minutes to <see cref="MinYoloDurationMinutes"/>..<see cref="MaxYoloDurationMinutes"/>.</summary>
    public static TimeSpan ClampYoloDuration(int? durationMinutes) =>
        TimeSpan.FromMinutes(Math.Clamp(durationMinutes ?? DefaultYoloDurationMinutes, MinYoloDurationMinutes, MaxYoloDurationMinutes));

    /// <summary>When each person's chat yolo mode expires in this thread (<see cref="YoloTurnedOn"/> / <see cref="YoloTurnedOff"/>).</summary>
    public Dictionary<Guid, DateTimeOffset> YoloUntil { get; set; } = [];

    /// <summary>True while <paramref name="person"/> has active chat yolo in this thread at <paramref name="now"/>.</summary>
    public bool IsYoloActive(Guid person, DateTimeOffset now) =>
        YoloUntil.TryGetValue(person, out var until) && until > now;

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

    /// <summary>True when <paramref name="agent"/> has a turn currently parked on an approval or queued to resume on this thread.</summary>
    public bool HasParkedTurnForAgent(string agent) =>
        ParkedTurns.Values.Any(a => string.Equals(a, agent, StringComparison.Ordinal))
        || PendingApprovals.Values.Any(p => string.Equals(p.Agent, agent, StringComparison.Ordinal))
        || Waiting.Any(w => w.Resume && string.Equals(w.Agent, agent, StringComparison.Ordinal));

    /// <summary>
    /// True when any turn is queued (Required or Optional debounce), waiting for the thread lock, parked on approval,
    /// or actively running (with <paramref name="activeTurnExpired"/> false when the caller checked <c>TurnLease.End</c>).
    /// </summary>
    public bool HasInFlightTurn(bool activeTurnExpired = false) =>
        (ActiveTurn is not null && !activeTurnExpired)
        || ParkedTurns.Count > 0
        || PendingApprovals.Count > 0
        || Waiting.Count > 0
        || PendingTurns.Count > 0
        || PendingRequiredTurns.Count > 0;

    public static ConversationThread Create(IEvent<ThreadStarted> e) => new()
    {
        Id = e.Data.ThreadId,
        RoomId = e.Data.RoomId,
        OrgId = e.Data.OrgId,
        Title = e.Data.Title,
        StartedAt = e.Timestamp,
        StartedBy = e.Data.StartedBy,
        ContinuedFromThreadId = e.Data.ContinuedFromThreadId,
        ContinuedFromTitle = e.Data.ContinuedFromTitle,
        BranchedFromThreadId = e.Data.BranchedFromThreadId,
        BranchedFromTitle = e.Data.BranchedFromTitle,
        BranchedFromMessageId = e.Data.BranchedFromMessageId,
    };

    public void Apply(ThreadBranched e)
    {
        if (Branches.Any(b => b.BranchThreadId == e.BranchThreadId)) return;
        Branches.Add(new ThreadBranchEntry(e.BranchThreadId, e.BranchTitle, e.SourceMessageId, e.At));
    }

    public void Apply(TurnSuperseded e)
    {
        SupersededTurns.Add(e.TurnId);
        if (e.Kind == SupersedeKind.EditResend)
            RetiredTurns.Add(e.TurnId);
    }

    public void Apply(ThreadContinued e)
    {
        ContinuedToThreadId = e.ContinuedToThreadId;
        ContinuedToTitle = e.ContinuedToTitle;
        ContinuedAt = e.At;
    }

    public void Apply(ThreadContinuedFrom e)
    {
        if (e.OffRecord) FirstOffRecordAt ??= e.At;
        if (e.ActiveChecklists is { Count: > 0 })
        {
            foreach (var (agent, checklist) in e.ActiveChecklists)
            {
                if (checklist.Tasks is { Count: > 0 } && checklist.Audience is { Count: > 0 })
                    ActiveChecklists[agent] = new ActiveChecklist([.. checklist.Audience], [.. checklist.Tasks]);
            }
        }
    }

    public void Apply(ThreadClosed e)
    {
        ClosedAt = e.At;
        ClosedBy = e.By;
    }

    public void Apply(TurnStarted e)
    {
        ActiveTurn = e.TurnId;
        ActiveAgent = e.Agent;
        ParkedTurns.Remove(e.TurnId);
        StopWaiting(e.TurnId);
        PendingRequiredTurns.Remove(e.TurnId);
        PendingTurns.Remove(e.TurnId);
    }
    public void Apply(TurnCompleted e) => End(e.TurnId);
    public void Apply(TurnFailed e) => End(e.TurnId);
    public void Apply(TurnPassed e) => End(e.TurnId);
    public void Apply(TurnSkipped e)
    {
        StopWaiting(e.TurnId);
        PendingRequiredTurns.Remove(e.TurnId);
        PendingTurns.Remove(e.TurnId);
    }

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
            WaitForAgentIdle = e.WaitForAgentIdle,
            ReasoningEffort = e.ReasoningEffort,
            ForceEscalate = e.ForceEscalate,
        });
    }

    private void StopWaiting(Guid turnId) => Waiting.RemoveAll(w => w.TurnId == turnId);

    public void Apply(TurnParked e)
    {
        var agent = (ActiveTurn == e.TurnId ? ActiveAgent : null)
            ?? PendingApprovals.Values.FirstOrDefault(p => p.TurnId == e.TurnId)?.Agent;
        if (!string.IsNullOrEmpty(agent))
            ParkedTurns[e.TurnId] = agent;
        if (ActiveTurn == e.TurnId)
        {
            ActiveTurn = null;
            ActiveAgent = null;
        }
    }

    public void Apply(TurnResumed e)
    {
        ActiveTurn = e.TurnId;
        ActiveAgent = ParkedTurns.Remove(e.TurnId, out var agent)
            ? agent
            : Waiting.FirstOrDefault(w => w.TurnId == e.TurnId)?.Agent
                ?? PendingApprovals.Values.FirstOrDefault(p => p.TurnId == e.TurnId)?.Agent;
        StopWaiting(e.TurnId);
    }

    public void Apply(TurnStepDecided e)
    {
        if (e.Usage?.InputTokens is { } input) LastInputTokens[e.Agent] = input;
        if (e.Usage is { } usage && ((usage.CachedInputTokens ?? 0) > 0 || (usage.CacheCreationInputTokens ?? 0) > 0))
        {
            var ttl = usage.CacheTtlSeconds is > 0 ? usage.CacheTtlSeconds.Value : PromptCacheHints.ShortTtlSeconds;
            var warmUntil = e.At + TimeSpan.FromSeconds(ttl) - TimeSpan.FromSeconds(5);
            if (warmUntil > e.At)
            {
                PromptCache[e.Agent] = new PromptCacheState
                {
                    Agent = e.Agent,
                    Tier = usage.CacheTier ?? PromptCacheTier.Interactive,
                    TtlSeconds = ttl,
                    WarmUntil = warmUntil,
                    LastUpdatedAt = e.At,
                    Provider = usage.Provider,
                    Model = usage.Model,
                    LastCacheCreationTokens = usage.CacheCreationInputTokens,
                    LastCacheReadTokens = usage.CachedInputTokens,
                    LastReasoningEffort = usage.Effort,
                };
            }
        }
    }

    public void Apply(ThreadCompacted e)
    {
        CompactionCount++;
        LastInputTokens.Clear();
        PromptCache.Clear();
        if (e.ActiveChecklist is { Count: > 0 } && e.Audience is { Count: > 0 })
            ActiveChecklists[e.Agent] = new ActiveChecklist([.. e.Audience], [.. e.ActiveChecklist]);
    }

    public void Apply(TurnChecklistUpdated e)
    {
        if (e.Tasks.Count == 0 || e.Audience is not { Count: > 0 })
            ActiveChecklists.Remove(e.Agent);
        else
            ActiveChecklists[e.Agent] = new ActiveChecklist([.. e.Audience], [.. e.Tasks]);
    }

    public void Apply(ApprovalRequested e) =>
        PendingApprovals[TurnStepRecord.CallKey(e.TurnId, e.CallId)] = PendingApproval.From(e);

    public void Apply(ApprovalDecided e) => PendingApprovals.Remove(TurnStepRecord.CallKey(e.TurnId, e.CallId));

    /// <summary>A turn ended: it no longer holds the thread, and nobody can approve what it was waiting on.</summary>
    public void Apply(TurnStopRequested e) => StoppedTurns.Add(e.TurnId);

    private void End(Guid turnId)
    {
        var agent = ActiveTurn == turnId
            ? ActiveAgent
            : ParkedTurns.TryGetValue(turnId, out var parked) ? parked : null;
        if (ActiveTurn == turnId)
        {
            ActiveTurn = null;
            ActiveAgent = null;
        }
        ParkedTurns.Remove(turnId);
        StoppedTurns.Remove(turnId);
        StopWaiting(turnId);
        PendingRequiredTurns.Remove(turnId);
        PendingTurns.Remove(turnId);
        foreach (var key in PendingApprovals.Where(p => p.Value.TurnId == turnId).Select(p => p.Key).ToList())
            PendingApprovals.Remove(key);
        if (!string.IsNullOrEmpty(agent)
            && ActiveChecklists.TryGetValue(agent, out var active)
            && active.Tasks.All(t => t.Status == ChecklistStatus.Done))
        {
            ActiveChecklists.Remove(agent);
        }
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

    public void Apply(TurnQueued e)
    {
        LastQueued[e.Agent] = e.TriggerMessageId;
        PendingTurns[e.TurnId] = e.Agent;
        if (e.Mode == TurnMode.Required) PendingRequiredTurns[e.TurnId] = e.Agent;
    }

    public void Apply(RecordingChanged e) => OffRecord = e.OffRecord;

    public void Apply(ThreadRenamed e) => Title = e.Title;

    public void Apply(YoloTurnedOn e) => YoloUntil[e.Person] = e.Until;

    public void Apply(YoloTurnedOff e) => YoloUntil.Remove(e.Person);

    /// <summary>
    /// People's messages count towards drift; the agent's own post resets it and the idle clock. A job's post does neither: no person
    /// spoke, and no listening agent did.
    /// </summary>
    public void Apply(MessagePosted e)
    {
        LastMessageAt = e.At;
        LastMessageId = e.MessageId;
        if (e.OffRecord) FirstOffRecordAt ??= e.At;
        if (e.AuthorKind is AuthorKind.Job or AuthorKind.Process or AuthorKind.Subagent) return;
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

    public void Apply(ThreadRetentionHeadReset e)
    {
        LastMessageId = e.LastMessageId;
        LastMessageAt = e.LastMessageAt;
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
    /// <summary>Automated completion turn that waits until its agent has no active or parked turn on this thread.</summary>
    public bool WaitForAgentIdle { get; set; }
    /// <summary>Optional per-message reasoning effort override carried into the turn when it starts.</summary>
    public ReasoningEffort? ReasoningEffort { get; set; }
    /// <summary>When true, requests starting this turn on the agent's escalation model.</summary>
    public bool ForceEscalate { get; set; }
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
    public string Reason { get; set; } = "";
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    /// <summary>What "allow for this turn" would cover (<see cref="ApprovalRequested.TurnKey"/>); null: the card does not offer it.</summary>
    public string? TurnKey { get; set; }
    /// <summary>What "always allow" would cover (<see cref="ApprovalRequested.StandingKey"/>); null: the card does not offer it.</summary>
    public string? StandingKey { get; set; }
    /// <summary>One line naming the standing rule "always allow" would make.</summary>
    public string? StandingLabel { get; set; }
    /// <summary>What "allow for this turn" covers, in words (<see cref="ApprovalRequested.TurnLabel"/>); null: the card does not offer it.</summary>
    public string? TurnLabel { get; set; }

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
        Reason = e.Reason,
        RequestedAt = e.At,
        ExpiresAt = e.ExpiresAt,
        TurnKey = e.TurnKey,
        StandingKey = e.StandingKey,
        StandingLabel = e.StandingLabel,
        TurnLabel = e.TurnLabel,
    };
}

/// <summary>A linked child branch created from <see cref="SourceMessageId"/> on this thread.</summary>
public sealed record ThreadBranchEntry(Guid BranchThreadId, string Title, Guid SourceMessageId, DateTimeOffset At);

public sealed class Engagement
{
    public DateTimeOffset EngagedAt { get; set; }
    /// <summary>Last time the agent was named or posted; the idle clock runs from here.</summary>
    public DateTimeOffset LastActivity { get; set; }
    /// <summary>People's messages since the agent was last named or last posted.</summary>
    public int PeopleMessagesSince { get; set; }
}
