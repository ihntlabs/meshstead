using Marten;

namespace Meshstead.Rooms;

/// <summary>
/// Reads who turns spoke to and when they started, for <see cref="GuestHistory"/>. A turn's work is read by a guest only when the
/// guest was in its audience and had been in the room since before it started; both are on its <see cref="TurnRecord"/>.
/// </summary>
public static class TurnWitnesses
{
    /// <summary>One <c>LoadManyAsync</c> for the turns: each as its audience and start; an id with no record is absent.</summary>
    public static async Task<IReadOnlyDictionary<Guid, TurnWitness>> LoadAsync(IQuerySession q, IEnumerable<Guid> turnIds, CancellationToken ct)
    {
        var records = await q.LoadManyAsync<TurnRecord>(ct, turnIds);
        return records.ToDictionary(r => r.Id, r => new TurnWitness(r.Audience, r.StartedAt));
    }

    /// <summary>
    /// Who wrote <paramref name="m"/>, for <see cref="GuestHistory.MayRead"/>: null for a person's or a job's message (read by time);
    /// for an agent's, its turn's witness, or <see cref="TurnWitness.Unknown"/> when it has no turn id or its turn has no record.
    /// </summary>
    public static TurnWitness? For(MessageRecord m, IReadOnlyDictionary<Guid, TurnWitness> turns) =>
        m.AuthorKind switch
        {
            AuthorKind.Person or AuthorKind.Job => null,
            AuthorKind.Agent => m.TurnId is { } turn && turns.TryGetValue(turn, out var witness) ? witness : TurnWitness.Unknown,
            _ => TurnWitness.Unknown, // a kind added later reads as unknown until someone decides: fail closed
        };
}
