using Meshstead.Messages;
using Wolverine.Attributes;

namespace Meshstead.Turns;

/// <summary>
/// Make step <see cref="Step"/> of a turn: one model call, and its outcome written to the thread stream.
/// It runs only while the turn is running and its last decided step is <c>Step - 1</c>, so a repeat does
/// nothing. <see cref="Attempt"/> counts the retries of this step's model call, from 0. <see cref="Compacted"/>: the
/// step has had its one compaction attempt (<see cref="CompactThread"/>), so it does not check again, and an overflow
/// now fails the turn.
/// </summary>
[MessageIdentity("meshstead.turn.decide.v1")]
public sealed record DecideNext(Guid ThreadId, Guid TurnId, int Step, int Attempt = 0, bool Compacted = false) : IThreadMessage;

/// <summary>
/// Summarise the thread's older history before step <see cref="Step"/> of a turn, for that turn's audience, then
/// hand back to <see cref="DecideNext"/> with <c>Compacted</c> set, whether or not there was anything to summarise.
/// It runs only while the step is still due, as <see cref="DecideNext"/> does. <see cref="Attempt"/> is the step's retry
/// count, handed back unchanged so compaction never resets the step's retry budget; a transient summarizer error
/// spends from it like any other retry. <see cref="Overflowed"/>: the provider refused the step's call as too long, so
/// without a summary the call cannot succeed; false when the step's own size check asked first, and the call may
/// still fit. A message written before the field existed reads as false.
/// </summary>
[MessageIdentity("meshstead.turn.compact.v1")]
public sealed record CompactThread(Guid ThreadId, Guid TurnId, int Step, int Attempt = 0, bool Overflowed = false) : IThreadMessage;

/// <summary>
/// The turn watchdog, scheduled for when a turn's lease would end. A turn still running with nothing
/// done for a whole lease has lost its runner, and is closed as interrupted; otherwise it looks again later.
/// </summary>
[MessageIdentity("meshstead.turn.check.v1")]
public sealed record CheckTurn(Guid ThreadId, Guid TurnId) : IThreadMessage;

/// <summary>
/// Carry on a parked turn whose approvals have all been answered: take the thread back and ask the model for
/// the next step. Only a turn that is parked with no open call resumes; for any other a repeat does nothing.
/// </summary>
[MessageIdentity("meshstead.turn.resume.v1")]
public sealed record ResumeTurn(Guid ThreadId, Guid TurnId) : IThreadMessage;

/// <summary>
/// Answer an approval nobody answered: scheduled for when it lapses (<see cref="Reason"/> "expired"), or sent at
/// once when its owner leaves the room ("owner-left"). It decides only an approval that is still pending and
/// still due for that reason; otherwise it does nothing.
/// </summary>
[MessageIdentity("meshstead.approval.expire.v1")]
public sealed record ExpireApproval(Guid ThreadId, Guid TurnId, string CallId, string Reason = "expired") : IThreadMessage;

/// <summary>
/// Run a personal bridged external CLI agent turn (<see cref="Meshstead.Agents.AgentRuntimeKind.ExternalAcp"/>)
/// over <c>/hubs/node</c> instead of entering the native <see cref="DecideNext"/> tool loop.
/// </summary>
[MessageIdentity("meshstead.turns.run-external-agent-turn.v1")]
public sealed record RunExternalAgentTurn(Guid ThreadId, Guid TurnId) : IThreadMessage;

/// <summary>
/// Run an external HTTP A2A v1.0 peer agent turn (<see cref="Meshstead.Agents.AgentRuntimeKind.ExternalA2a"/>)
/// instead of entering the native <see cref="DecideNext"/> tool loop.
/// </summary>
[MessageIdentity("meshstead.turns.run-a2a-agent-turn.v1")]
public sealed record RunA2aAgentTurn(Guid ThreadId, Guid TurnId) : IThreadMessage;
