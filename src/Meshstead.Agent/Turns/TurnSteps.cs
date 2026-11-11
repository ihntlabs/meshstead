using Meshstead.Messages;
using Wolverine.Attributes;

namespace Meshstead.Turns;

/// <summary>
/// Make step <see cref="Step"/> of a turn: one model call, and its outcome written to the thread stream.
/// It runs only while the turn is running and its last decided step is <c>Step - 1</c>, so a repeat does
/// nothing. <see cref="Attempt"/> counts the retries of this step's model call, from 0.
/// </summary>
[MessageIdentity("meshstead.turn.decide.v1")]
public sealed record DecideNext(Guid ThreadId, Guid TurnId, int Step, int Attempt = 0) : IThreadMessage;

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
