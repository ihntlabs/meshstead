namespace Meshstead.Tools;

/// <summary>
/// Why an allowed connection ended. Never on the wire: the core's record of a command's connections, so it lives here and not in the
/// protocol the sandbox shares. Stored only by name, in a <see cref="NetworkUseRow"/>: a member is never renamed.
/// </summary>
public enum EgressEnd
{
    /// <summary>Either side closed it.</summary>
    Closed,
    /// <summary>No byte moved either way for the idle limit.</summary>
    Idle,
    /// <summary>The last command of its workspace ended.</summary>
    CommandEnded,
    /// <summary>Workspace network was turned off.</summary>
    SwitchedOff,
    /// <summary>The Git connection it was admitted for was revoked (replaced or removed).</summary>
    ConnectionRevoked,
}

public static class EgressEnds
{
    /// <summary>The note the Network line adds for a connection that ended so; null when its end needs none.</summary>
    public static string? Note(this EgressEnd end) => end switch
    {
        EgressEnd.Closed or EgressEnd.Idle => null,
        EgressEnd.CommandEnded => "cut when the command ended",
        EgressEnd.SwitchedOff => "cut when workspace network was turned off",
        EgressEnd.ConnectionRevoked => "cut when its Git connection was revoked",
        _ => throw new ArgumentOutOfRangeException(nameof(end), end, null),
    };
}
