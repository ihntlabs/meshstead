using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Starts a queued subagent run on the <c>subagents</c> local queue.</summary>
[MessageIdentity("meshstead.subagent.start.v1")]
public sealed record StartSubagentRun(Guid RunId);

/// <summary>Executes one LLM + tool step for an isolated subagent run.</summary>
[MessageIdentity("meshstead.subagent.step.v1")]
public sealed record RunSubagentStep(Guid RunId, int Step, int Attempt = 0, Guid? LeaseId = null);

/// <summary>
/// Lease watchdog for an in-flight <see cref="SubagentRun"/> step. Scheduled atomically via <c>IMartenOutbox</c>
/// when a step starts or renews its lease.
/// </summary>
[MessageIdentity("meshstead.subagent.check.v1")]
public sealed record CheckSubagentRun(Guid RunId, int ExpectedStep, Guid LeaseId, DateTimeOffset LeaseExpiresAt);

/// <summary>Resumes a paused or failed <see cref="SubagentRun"/> from its last durable checkpoint.</summary>
[MessageIdentity("meshstead.subagent.resume.v1")]
public sealed record ResumeSubagentRun(Guid RunId, int AdditionalSteps = 0);

/// <summary>
/// Durable completion notification published atomically via <c>IMartenOutbox</c> when a subagent run finishes,
/// routed to the parent thread's partition so completion is injected back into the parent turn/room.
/// </summary>
[MessageIdentity("meshstead.subagent.completed.v1")]
public sealed record SubagentRunCompleted(Guid RunId, Guid ThreadId) : IThreadMessage;
