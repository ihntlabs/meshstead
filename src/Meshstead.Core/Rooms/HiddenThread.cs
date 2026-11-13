namespace Meshstead.Rooms;

/// <summary>
/// One person hid one chat from their own list ("Hide for me"). A preference, not a fact of the chat: it deletes nothing and
/// stops no turn. Deleted with the chat.
/// </summary>
public sealed class HiddenThread
{
    /// <summary><see cref="IdFor"/> of the person and the thread.</summary>
    public string Id { get; set; } = "";
    public Guid PersonId { get; set; }
    public Guid ThreadId { get; set; }
    public DateTimeOffset At { get; set; }

    public static string IdFor(Guid person, Guid thread) => $"{person:N}:{thread:N}";
}
