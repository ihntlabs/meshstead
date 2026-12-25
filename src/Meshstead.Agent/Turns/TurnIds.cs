using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Turns;

public static class TurnIds
{
    /// <summary>
    /// A turn's id is derived from the message that triggered it and the agent answering, so a
    /// re-delivered or retried RunTurn recognises its own earlier attempt instead of answering
    /// twice, and two agents named in one message get two turns.
    /// </summary>
    public static TurnId ForTrigger(Guid triggerMessageId, string agent) =>
        Derive($"meshstead:turn:{triggerMessageId:N}:{agent}");

    /// <summary>
    /// A retry's turn id is derived deterministically from the failed turn id so duplicate retry posts are idempotent,
    /// while multiple sequential retries of subsequent failures each receive a distinct turn id.
    /// </summary>
    public static TurnId ForRetry(Guid failedTurnId) =>
        Derive($"meshstead:retry:{failedTurnId:N}");

    /// <summary>
    /// An escalated retry's turn id is derived deterministically from the source turn id in a separate namespace from
    /// <see cref="ForRetry"/> so duplicate requests are idempotent while never colliding with a plain failure retry.
    /// </summary>
    public static TurnId ForEscalation(Guid sourceTurnId) =>
        Derive($"meshstead:escalate:{sourceTurnId:N}");

    private static TurnId Derive(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new TurnId(new Guid(bytes));
    }
}
