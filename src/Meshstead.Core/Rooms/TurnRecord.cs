using JasperFx.Events;
using Marten.Events.Projections;
using Meshstead.Agents;

namespace Meshstead.Rooms;

public enum TurnStatus { Queued, Started, Completed, Failed, Passed, Skipped, AwaitingApproval }

/// <summary>
/// One turn's state, keyed by turn id: the O(1) idempotency check a turn makes when it claims its
/// thread. Written inline with the thread's events, so whoever holds the thread lock reads it current.
/// Turns that ended before this document existed have none.
/// </summary>
public sealed class TurnRecord
{
    /// <summary>The turn id.</summary>
    public Guid Id { get; set; }
    public Guid ThreadId { get; set; }
    public string Agent { get; set; } = "";
    public TurnStatus Status { get; set; }
    /// <summary>Why the turn passed (<see cref="TurnPassed.Reason"/>); null until it does, and on every record projected before it was kept.</summary>
    public string? PassReason { get; set; }
    /// <summary>When the turn claimed its thread; null when it has not, or when it started before turns had a lease.</summary>
    public DateTimeOffset? StartedAt { get; set; }
    /// <summary>Who hears of the turn failing depends on this; null when no event that carries it was seen.</summary>
    public TurnMode? Mode { get; set; }
    /// <summary>The person the turn acts for.</summary>
    public Guid Speaker { get; set; }
    /// <summary>
    /// Who set the turn going (<see cref="TurnStarted.InitiatedBy"/>): stored when it starts and read from here for its whole life,
    /// never rebuilt from a job that may have changed since. Null for a turn started before it was stored: a person's message.
    /// </summary>
    public List<Initiator>? InitiatedBy { get; set; }
    public Guid TriggerMessageId { get; set; }
    /// <summary>The agent was named without <c>@</c>, so it may be talked about.</summary>
    public bool NamedPlainly { get; set; }
    /// <summary>The latest step the model decided; 0 before the first.</summary>
    public int Step { get; set; }
    /// <summary>Tool calls asked for and not yet completed.</summary>
    public List<OpenCall> OpenCalls { get; set; } = [];
    /// <summary>Every call id the turn has ever requested, in order; ids are never removed.</summary>
    public List<string> CallIds { get; set; } = [];
    /// <summary>The last time anything happened in the turn; its lease runs from here.</summary>
    public DateTimeOffset? LastActivityAt { get; set; }
    /// <summary>
    /// When the calls the turn is running must have ended: the latest <c>CallsEndBy</c> of the decision and the grants
    /// that sent them, while an open call is not waiting for approval; null otherwise. The lease runs at least this long.
    /// </summary>
    public DateTimeOffset? CallsEndBy { get; set; }
    /// <summary>Model calls that produced a step.</summary>
    public int ProviderCalls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    /// <summary>Times the turn summarised the thread's older history.</summary>
    public int Compactions { get; set; }
    /// <summary>
    /// Who the turn speaks to: the room's people when it started (<see cref="TurnStarted.Audience"/>). Null for a turn
    /// started before audiences were pinned, which speaks to the room as it is at each step.
    /// </summary>
    public List<Guid>? Audience { get; set; }
    /// <summary>
    /// What the turn may run without asking again: one per "allow for this turn" granted on one of its cards. It lives here
    /// and nowhere else, so it ends with the turn. A record stored before allowances existed reads it as empty.
    /// </summary>
    public List<TurnAllowance> Allowances { get; set; } = [];
    /// <summary>
    /// The entry of the agent's chain (<see cref="AgentDefinition.Chain"/>) the turn answers with (<see cref="TurnProviderSwitched"/>): 0, its
    /// own provider and model, until a step moves it, and on every record stored before it existed.
    /// </summary>
    public int ProviderEntry { get; set; }
    /// <summary>The provider the turn's first move left (<see cref="TurnProviderSwitched.FromProvider"/>); null until it moves.</summary>
    public string? SwitchFromProvider { get; set; }
    /// <summary>The model the turn's first move left (<see cref="TurnProviderSwitched.FromModel"/>); null until it moves.</summary>
    public string? SwitchFromModel { get; set; }
    /// <summary>Why the turn first moved (<see cref="TurnProviderSwitched.Reason"/>); null until it does. The reply's line names it.</summary>
    public FallbackReason? SwitchReason { get; set; }
    /// <summary>The turn step at which the most recent provider switch occurred; 0 until switched.</summary>
    public int ProviderSwitchedAtStep { get; set; }
    /// <summary>The reason for the most recent provider switch; null until switched.</summary>
    public FallbackReason? LatestSwitchReason { get; set; }
    /// <summary>Mid-turn steering notes sent by people while the turn was running.</summary>
    public List<SteeringNote> SteeringNotes { get; set; } = [];
    /// <summary>Agent-to-agent hop depth for this turn (0 for person/job/card triggers).</summary>
    public int AgentHop { get; set; }
    /// <summary>Optional per-message reasoning effort override; null defers to the agent's default.</summary>
    public ReasoningEffort? ReasoningEffort { get; set; }
    /// <summary>True when this turn is running (or ran) on the agent's dedicated <see cref="AgentDefinition.EscalationModel"/> chain. Sticky across outage failover moves.</summary>
    public bool Escalated { get; set; }
    /// <summary>True when <see cref="ReasoningEffort"/> was auto-selected by the Decision-2 classifier.</summary>
    public bool EffortAutoSelected { get; set; }
    /// <summary>True once a pre-completion verification nudge step has been injected for this turn (at most once per turn).</summary>
    public bool VerificationNudged { get; set; }
    /// <summary>True once a harness read-only advisor interjection has fired for this turn (at most once per turn).</summary>
    public bool AdvisorInterjected { get; set; }
    /// <summary>Concise scrubbed guidance returned by the latest harness advisor interjection for this turn.</summary>
    public string? LastAdvisorGuidance { get; set; }
    /// <summary>Structured checklist tasks updated during this turn (<see cref="TurnChecklistUpdated"/>).</summary>
    public List<ChecklistItem> Checklist { get; set; } = [];
    /// <summary>True once this turn has explicitly updated or cleared its structured checklist.</summary>
    public bool ChecklistTouched { get; set; }
    /// <summary>Internal/diagnostic failure reason recorded by <see cref="TurnFailed"/> (e.g. <c>spend_cap:...</c>); never exposed on member-facing chat DTOs.</summary>
    public string? FailureReason { get; set; }
    /// <summary>When this turn was superseded by Regenerate, Retry, Escalate, Edit &amp; resend, or DeleteMessage; null while current.</summary>
    public DateTimeOffset? SupersededAt { get; set; }
}

/// <summary>A mid-turn steering note sent by a person (<see cref="TurnSteered"/>).</summary>
public sealed record SteeringNote(Guid By, string Text, DateTimeOffset At);

/// <summary>
/// "Allow for this turn": a later call of the same turn runs without a card when its tool, its target (as text) and its
/// turn key are all these. <see cref="GrantedBy"/> is the person who pressed it, the card's own asker.
/// </summary>
public sealed record TurnAllowance(string Tool, string Target, string Key, Guid GrantedBy);

/// <summary>A tool call a turn asked for and has not seen the end of.</summary>
public sealed class OpenCall
{
    public int Step { get; set; }
    public string CallId { get; set; } = "";
    public string Tool { get; set; } = "";
    public string ArgumentsJson { get; set; } = "";
    /// <summary>The call waits on a person's approval.</summary>
    public bool AwaitingApproval { get; set; }
    /// <summary>Who must approve it; set while <see cref="AwaitingApproval"/>.</summary>
    public Guid? Owner { get; set; }
    /// <summary>When the approval lapses; set while <see cref="AwaitingApproval"/>.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
    /// <summary>The call was approved and sent to run. It is never put to a person again.</summary>
    public bool Granted { get; set; }
    /// <summary>The call's budget (<see cref="RequestedCall.BudgetSeconds"/>), copied by every send of it; null for an ordinary tool.</summary>
    public int? BudgetSeconds { get; set; }
    /// <summary>The call's result cap (<see cref="RequestedCall.MaxResultChars"/>), copied by every send of it; null when none was stored.</summary>
    public int? MaxResultChars { get; set; }
}

/// <summary>Inline: one <see cref="TurnRecord"/> per turn id, from every <see cref="ITurnEvent"/>.</summary>
public sealed partial class TurnRecordProjection : MultiStreamProjection<TurnRecord, Guid>
{
    public TurnRecordProjection() => Identity<ITurnEvent>(e => e.TurnId);

    public override TurnRecord Evolve(TurnRecord? snapshot, Guid id, IEvent e)
    {
        // Waiting for the thread says nothing about the turn itself: it leaves the record as it was, and
        // makes none, so a claim still reads a turn that only waited as one with no record yet.
        if (e.Data is TurnWaiting) return snapshot!;

        snapshot ??= new TurnRecord { Id = id, ThreadId = e.StreamId };

        switch (e.Data)
        {
            case TurnQueued q:
                snapshot.Agent = q.Agent;
                snapshot.Mode = q.Mode;
                // A queued turn's trigger is known before it starts, so a summary can stop short of it (CompactThreadHandler).
                snapshot.TriggerMessageId = q.TriggerMessageId;
                snapshot.Status = TurnStatus.Queued;
                break;
            case TurnStarted s:
                snapshot.Agent = s.Agent;
                snapshot.Mode = s.Mode;
                snapshot.StartedAt = s.At;
                snapshot.Speaker = s.Speaker;
                snapshot.TriggerMessageId = s.TriggerMessageId;
                snapshot.NamedPlainly = s.NamedPlainly;
                snapshot.Audience = s.Audience is null ? null : [.. s.Audience];
                snapshot.InitiatedBy = s.InitiatedBy is null ? null : [.. s.InitiatedBy];
                snapshot.LastActivityAt = s.At;
                snapshot.AgentHop = s.AgentHop;
                snapshot.ReasoningEffort = s.ReasoningEffort;
                snapshot.Escalated = s.Escalated;
                if (s.Escalated)
                {
                    snapshot.ProviderEntry = 0;
                    snapshot.SwitchFromProvider ??= s.SwitchFromProvider;
                    snapshot.SwitchFromModel ??= s.SwitchFromModel;
                    snapshot.SwitchReason ??= FallbackReason.ManualEscalation;
                    snapshot.LatestSwitchReason = FallbackReason.ManualEscalation;
                }
                snapshot.Status = TurnStatus.Started;
                break;
            case TurnStepDecided d:
                snapshot.Step = d.Step;
                snapshot.OpenCalls.AddRange(d.Calls.Select(c => new OpenCall
                    { Step = d.Step, CallId = c.CallId, Tool = c.Tool, ArgumentsJson = c.ArgumentsJson, BudgetSeconds = c.BudgetSeconds,
                      MaxResultChars = c.MaxResultChars }));
                snapshot.CallIds.AddRange(d.Calls.Select(c => c.CallId));
                if (d.Calls.Count > 0) snapshot.CallsEndBy = Later(snapshot.CallsEndBy, d.CallsEndBy);
                snapshot.ProviderCalls++;
                if (d.VerificationNudge) snapshot.VerificationNudged = true;
                if (d.AdvisorInterjected)
                {
                    snapshot.AdvisorInterjected = true;
                    if (d.VerificationNudge && !string.IsNullOrWhiteSpace(d.AdvisorGuidance))
                        snapshot.LastAdvisorGuidance = d.AdvisorGuidance;
                }
                AddUsage(snapshot, d.Usage);
                snapshot.LastActivityAt = d.At;
                break;
            case TurnStepRetried r:
                snapshot.LastActivityAt = r.At;
                break;
            case TurnLeaseExtended ext:
                snapshot.LastActivityAt = ext.At;
                break;
            case TurnProviderSwitched p:
                snapshot.ProviderEntry = p.Entry;
                if (p.Escalated) snapshot.Escalated = true;
                // The reply's line names the turn's first move, kept across later ones.
                snapshot.SwitchFromProvider ??= p.FromProvider;
                snapshot.SwitchFromModel ??= p.FromModel;
                snapshot.SwitchReason ??= p.Reason;
                snapshot.ProviderSwitchedAtStep = p.Step;
                snapshot.LatestSwitchReason = p.Reason;
                snapshot.LastActivityAt = p.At;
                break;
            case TurnReasoningEffortResolved eff:
                if (snapshot.ReasoningEffort is null)
                {
                    snapshot.ReasoningEffort = eff.Effort;
                    snapshot.EffortAutoSelected = eff.AutoSelected;
                }
                snapshot.LastActivityAt = eff.At;
                break;
            case ToolCallCompleted c:
                snapshot.OpenCalls.RemoveAll(o => o.CallId == c.CallId);
                snapshot.LastActivityAt = c.At;
                ClearCallsEndWhenNoneRun(snapshot);
                break;
            case ToolCallLeaseExtended ext:
                if (snapshot.OpenCalls.Any(o => o.CallId == ext.CallId && !o.AwaitingApproval))
                    snapshot.CallsEndBy = Later(snapshot.CallsEndBy, ext.CallsEndBy);
                snapshot.LastActivityAt = ext.At;
                break;
            case ApprovalRequested a:
                if (snapshot.OpenCalls.Find(o => o.CallId == a.CallId) is { } asked)
                {
                    asked.AwaitingApproval = true;
                    asked.Owner = a.Owner;
                    asked.ExpiresAt = a.ExpiresAt;
                }
                ClearCallsEndWhenNoneRun(snapshot);
                break;
            case ApprovalDecided { Granted: true } g:
                // A denial leaves the call open: its ToolCallCompleted (Denied) closes it.
                if (snapshot.OpenCalls.Find(o => o.CallId == g.CallId) is { } granted)
                {
                    granted.AwaitingApproval = false;
                    granted.Owner = null;
                    granted.ExpiresAt = null;
                    granted.Granted = true;
                    // The call runs from the grant: the turn's calls end no sooner than the grant allows.
                    snapshot.CallsEndBy = Later(snapshot.CallsEndBy, g.CallsEndBy);
                }
                // "Allow for this turn", naming what it allows: kept for the rest of the turn. Nothing else makes one.
                if (g is { Mode: ApprovalModes.Turn, AllowTool: { } tool, AllowTarget: { } target, AllowKey: { } key, By: { } by })
                {
                    var allowance = new TurnAllowance(tool, target, key, by);
                    if (!snapshot.Allowances.Contains(allowance)) snapshot.Allowances.Add(allowance);
                }
                break;
            case TurnParked:
                snapshot.Status = TurnStatus.AwaitingApproval;
                break;
            case TurnResumed u:
                snapshot.Status = TurnStatus.Started;
                snapshot.LastActivityAt = u.At;
                break;
            case ThreadCompacted k:
                snapshot.Compactions++;
                AddUsage(snapshot, k.Usage);
                snapshot.LastActivityAt = k.At;
                break;
            case TurnCompleted:
                snapshot.Status = TurnStatus.Completed;
                break;
            case TurnFailed f:
                snapshot.Status = TurnStatus.Failed;
                snapshot.FailureReason = f.Reason;
                break;
            case TurnPassed p:
                snapshot.Status = TurnStatus.Passed;
                snapshot.PassReason = p.Reason;
                break;
            case TurnSkipped k:
                snapshot.Agent = k.Agent;
                snapshot.Status = TurnStatus.Skipped;
                break;
            case TurnSteered st:
                snapshot.SteeringNotes.Add(new SteeringNote(st.By, st.Text, st.At));
                snapshot.LastActivityAt = st.At;
                break;
            case TurnChecklistUpdated cl:
                snapshot.Checklist = [.. cl.Tasks];
                snapshot.ChecklistTouched = true;
                snapshot.LastActivityAt = cl.At;
                break;
            case TurnSuperseded sup:
                snapshot.SupersededAt ??= sup.SupersededAt;
                break;
        }

        return snapshot;
    }

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>The calls' end only means something while a call is running: none open, or all waiting on a person, clears it.</summary>
    private static void ClearCallsEndWhenNoneRun(TurnRecord record)
    {
        if (!record.OpenCalls.Any(o => !o.AwaitingApproval)) record.CallsEndBy = null;
    }

    private static void AddUsage(TurnRecord record, TokenUsage? usage)
    {
        record.InputTokens += usage?.InputTokens ?? 0;
        record.OutputTokens += usage?.OutputTokens ?? 0;
        record.CachedInputTokens += usage?.CachedInputTokens ?? 0;
    }
}
