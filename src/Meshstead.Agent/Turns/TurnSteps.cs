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
