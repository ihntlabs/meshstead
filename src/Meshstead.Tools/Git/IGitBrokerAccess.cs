namespace Meshstead.Tools.Git;

/// <summary>
/// How a command run reaches the Git broker's credential resolution (<see cref="GitBrokerAccess"/>): the turn's authenticated
/// context in, the speaker's Git transport options out. It takes no person, connection id or kind from anything but the context,
/// so a run cannot ask for someone else's credential.
/// </summary>
public interface IGitBrokerAccess
{
    /// <summary>
    /// The turn's Git transport options, one per registered Git provider the speaker has connected (or that cannot be read, or,
    /// when the store fails, every registered provider, each unavailable); empty where the turn may hold no lease, so anonymous
    /// Git stays available and nothing of another person's connection is reached.
    /// </summary>
    Task<IReadOnlyList<GitTransportOption>> ResolveAsync(TurnContext ctx, CancellationToken ct);
}
