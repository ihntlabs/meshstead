namespace Meshstead.Memories;

/// <summary>
/// One thing an agent was asked to remember: a person's own (<c>person:</c>, from their private chats) or a shared room's
/// (<c>room:</c>). Read only through <see cref="MemoryStore"/>.
/// </summary>
public sealed class Memory
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }

    /// <summary>Whose it is, in the canonical text form of a <see cref="Meshstead.Scope"/>. Set when it is saved and never changed.</summary>
    public string Scope { get; set; } = "";

    /// <summary>One line of at most <see cref="MemoryStore.MaxChars"/> characters.</summary>
    public string Text { get; set; } = "";

    /// <summary>The tags of what the turn that saved it had read: a read of it carries them.</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>Who was speaking when it was saved.</summary>
    public Guid SavedBy { get; set; }

    /// <summary>The agent that saved it. A person's own memory is that agent's alone unless <see cref="AllAgents"/>; a room's is every agent's in it.</summary>
    public string Agent { get; set; } = "";

    /// <summary>Set by its person alone: every agent they talk with in private may use it, not only <see cref="Agent"/>.</summary>
    public bool AllAgents { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>A person's own note, about them, that its agent may use in a shared room they are in. Never set on a room's note.</summary>
    public bool Basic { get; set; }

    /// <summary>The chat it was saved in, for that chat's "remembered" line; null on a note saved before it was kept.</summary>
    public Guid? ThreadId { get; set; }
}
