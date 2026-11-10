namespace Meshstead.Rooms;

/// <summary>What a turn does next, once the events being appended have applied.</summary>
public enum NextMove
{
    /// <summary>Nothing: something else will move the turn.</summary>
    Wait,
    /// <summary>Every open call waits on a person: let go of the thread.</summary>
    Park,
    /// <summary>The turn was parked and its approvals are answered: take the thread back.</summary>
    Resume,
    /// <summary>All results are in: ask the model for the next step.</summary>
    Decide,
}

/// <summary>The one rule for what a turn does after a step or a result, so no handler decides it on its own.</summary>
public static class TurnProgress
{
    /// <summary>
    /// The next move. Callers pass the status and open calls as they will be once the events they are
    /// appending have applied, never the record as loaded.
    /// </summary>
    public static NextMove After(TurnStatus status, IReadOnlyCollection<OpenCall> openCalls)
    {
        if (openCalls.Any(c => !c.AwaitingApproval)) return NextMove.Wait;
        if (openCalls.Count > 0) return status == TurnStatus.Started ? NextMove.Park : NextMove.Wait;
        return status switch
        {
            TurnStatus.AwaitingApproval => NextMove.Resume,
            TurnStatus.Started => NextMove.Decide,
            _ => NextMove.Wait,
        };
    }
}
