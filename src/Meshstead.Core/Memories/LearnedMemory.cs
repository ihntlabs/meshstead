namespace Meshstead.Memories;

/// <summary>
/// Something an agent learned from what people said in a chat (<see cref="Home"/> is <c>person:{id}</c> or
/// <c>room:{id}</c>, and every id in <see cref="Sources"/> is a message in <see cref="ThreadId"/>). Read only through
/// <see cref="LearnedStore"/>, which checks that everyone listening can read every source.
/// </summary>
public sealed class LearnedMemory
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Agent { get; set; } = "";
    public string Home { get; set; } = "";
    public Guid ThreadId { get; set; }
    public string Text { get; set; } = "";
    public List<Guid> Sources { get; set; } = [];
    public Guid? About { get; set; }
    public Guid? ReplacedBy { get; set; }
    public float[]? Embedding { get; set; }
    /// <summary>Identifier for the embedding space, formatted <c>{provider}/{model}/{dims}</c>.</summary>
    public string? EmbeddingKey { get; set; }
    public DateTimeOffset At { get; set; }
    /// <summary>
    /// Null while its chat exists. Once the chat (or room) is deleted without forgetting, the people who could read it at that moment:
    /// it is then usable only where every listener is one of them, under either memory reach. Set once, never widened.
    /// </summary>
    public List<Guid>? KnownTo { get; set; }

    /// <summary>
    /// A fact about <see cref="About"/> from their own private chat that they would tell anyone: its agent may use it in a shared room
    /// they are in. Only the learner sets it (and its person may flip it); a row from before it existed reads false.
    /// </summary>
    public bool Basic { get; set; }
}
