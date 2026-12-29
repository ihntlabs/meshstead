using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using Marten.Events.Projections;
using Meshstead.Tools;

namespace Meshstead.Rooms;

public enum StepCallState { Running, AwaitingApproval, Done }

/// <summary>One tool call in a step: what was asked, where it stands, and once done what came back.</summary>
public sealed class StepCall
{
    public string CallId { get; set; } = "";
    public string Tool { get; set; } = "";
    public string ArgumentsJson { get; set; } = "";
    public StepCallState State { get; set; }
    /// <summary>Null until the call is done.</summary>
    public ToolOutcome? Outcome { get; set; }
    /// <summary>What came back; null until the call is done.</summary>
    public string? Content { get; set; }
    public string Scope { get; set; } = "";
    public bool Truncated { get; set; }
    /// <summary>The result is kept from a reader who may not see it. Set by whoever withholds it, never by the projection.</summary>
    public bool Withheld { get; set; }
    /// <summary>
    /// Who decided the call's grant (<see cref="ApprovalDecided.By"/>): for a turn allowance its giver, for a standing rule its
    /// owner. Null until the call is granted, on a decline, and on every record projected before it existed.
    /// </summary>
    public Guid? ApprovedBy { get; set; }
    /// <summary>How far the grant reached (<see cref="ApprovalDecided.Mode"/>, <see cref="ApprovalModes"/>); null whenever <see cref="ApprovedBy"/> is.</summary>
    public string? ApprovedMode { get; set; }
    /// <summary>Validated image artifacts returned by this call for model vision inspection; null when none or withheld.</summary>
    public List<StepImageRef>? Images { get; set; }
    /// <summary>Artifact ID (<c>"{turnId:N}:{callId}"</c>) holding full text when output exceeded inline threshold; null when inline or withheld.</summary>
    public string? ContentId { get; set; }
    /// <summary>Original character length of the full result before prompt/preview cuts; null when inline or withheld.</summary>
    public int? ContentLength { get; set; }
    /// <summary>Prompt cap (<c>MaxResultChars</c>) at which a truncated result was cut; null when not truncated or withheld.</summary>
    public int? CutAtChars { get; set; }
}

/// <summary>
/// One step of a turn that asked for tool calls, keyed by turn and step. A step that asked for none (the
/// turn's last) has no record. Written inline with the thread's events.
/// </summary>
public sealed class TurnStepRecord
{
    /// <summary><see cref="IdFor"/> of the turn and step.</summary>
    public string Id { get; set; } = "";
    public Guid ThreadId { get; set; }
    public Guid TurnId { get; set; }
    public int Step { get; set; }
    public string Agent { get; set; } = "";
    /// <summary>The message the turn was answering.</summary>
    public Guid InReplyTo { get; set; }
    public string? Text { get; set; }
    public List<StepCall> Calls { get; set; } = [];
    /// <summary>The step's reasoning (<see cref="TurnStepDecided.Reasoning"/>): for the same turn's later steps only.</summary>
    public string? Reasoning { get; set; }
    /// <summary>The step's encrypted reasoning (<see cref="TurnStepDecided.ReasoningItems"/>): for the same turn's later steps only.</summary>
    public List<ReasoningItem>? ReasoningItems { get; set; }
    /// <summary>The sign-in that produced <see cref="ReasoningItems"/> (<see cref="TurnStepDecided.ReasoningSource"/>).</summary>
    public string? ReasoningSource { get; set; }
    /// <summary>
    /// The provider that made the step (<see cref="TokenUsage.Provider"/> of its decision): a prompt for another provider shows the step as
    /// context, not as calls. Null on a step no model made (a gated job's check), and on every record projected before it existed.
    /// </summary>
    public string? Provider { get; set; }
    /// <summary>
    /// Position in the thread stream of the event that decided the step. Ignored by Marten's
    /// own versioning: on a multi-stream document it would overwrite this with the event's global
    /// sequence number on every later event.
    /// </summary>
    [JasperFxIgnore]
    public long Version { get; set; }

    public static string IdFor(Guid turnId, int step) => $"{turnId:N}:{step}";

    /// <summary>Names one call of one turn; call ids are only unique within their turn.</summary>
    public static string CallKey(Guid turnId, string callId) => $"{turnId:N}:{callId}";
}

/// <summary>Inline: one <see cref="TurnStepRecord"/> per step that asked for tool calls, from every <see cref="ITurnStepEvent"/>.</summary>
public sealed partial class TurnStepRecordProjection : MultiStreamProjection<TurnStepRecord, string>
{
    public TurnStepRecordProjection() => Identity<ITurnStepEvent>(e => TurnStepRecord.IdFor(e.TurnId, e.Step));

    public override TurnStepRecord? Evolve(TurnStepRecord? snapshot, string id, IEvent e)
    {
        switch (e.Data)
        {
            case TurnStepDecided { Calls.Count: > 0 } d:
                return new TurnStepRecord
                {
                    Id = id,
                    ThreadId = e.StreamId,
                    TurnId = d.TurnId,
                    Step = d.Step,
                    Agent = d.Agent,
                    InReplyTo = d.InReplyTo,
                    Text = d.Text,
                    Reasoning = d.Reasoning,
                    ReasoningItems = d.ReasoningItems is null ? null : [.. d.ReasoningItems],
                    ReasoningSource = d.ReasoningSource,
                    Provider = d.Usage?.Provider,
                    Version = e.Version,
                    Calls = [.. d.Calls.Select(c => new StepCall { CallId = c.CallId, Tool = c.Tool, ArgumentsJson = c.ArgumentsJson, State = StepCallState.Running })],
                };
            // The first call with this id not yet done: two calls that share an id in one step each get their own result.
            case ToolCallCompleted c when snapshot?.Calls.Find(x => x.CallId == c.CallId && x.State != StepCallState.Done) is { } done:
                done.State = StepCallState.Done;
                done.Outcome = c.Outcome;
                done.Content = c.Content;
                done.Scope = c.Scope;
                done.Truncated = c.Truncated;
                done.Images = c.Images is { Count: > 0 } ? [.. c.Images] : null;
                done.ContentId = c.ContentId;
                done.ContentLength = c.ContentLength;
                done.CutAtChars = c.CutAtChars;
                break;
            case ApprovalRequested r when snapshot?.Calls.Find(x => x.CallId == r.CallId) is { } asked:
                asked.State = StepCallState.AwaitingApproval;
                break;
            case ApprovalDecided { Granted: true } g when snapshot?.Calls.Find(x => x.CallId == g.CallId) is { State: StepCallState.AwaitingApproval } granted:
                granted.State = StepCallState.Running;
                granted.ApprovedBy = g.By;
                granted.ApprovedMode = g.Mode;
                break;
        }

        // A step with no calls, and a retry, project no document; an event for a step with no record leaves none.
        return snapshot;
    }
}
