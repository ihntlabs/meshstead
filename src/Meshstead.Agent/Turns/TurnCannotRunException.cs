namespace Meshstead.Turns;

/// <summary>
/// The turn exists but can no longer run as it was asked: its trigger, room or agent is gone, or the speaker
/// or agent has left the room. Its own type, so a step fails the turn for this and never for a passing
/// database or driver fault, which must propagate instead: Wolverine runs the step again for a transient one
/// (<see cref="DatabaseFaults"/>).
/// </summary>
public sealed class TurnCannotRunException(string reason) : Exception(reason);
