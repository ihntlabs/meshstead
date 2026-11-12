namespace Meshstead.Tools;

/// <summary>
/// A list that belongs to one person (<c>person:</c>) or one room (<c>room:</c>), such as a shopping list. Who may
/// read or change it follows from <see cref="Scope"/>, which is set when the list is made and never changes.
/// Read only through <see cref="ListStore"/>.
/// </summary>
public sealed class SharedList
{
    public Guid Id { get; set; }
    public Guid CircleId { get; set; }

    /// <summary>The name as it was first given, trimmed.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// What names are compared by: the name trimmed, in Unicode form C, and in lower case (see <see cref="ListStore.KeyFor"/>).
    /// One owner never has two lists with the same key.
    /// </summary>
    public string NameKey { get; set; } = "";

    /// <summary>Whose list this is, in the canonical text form of a <see cref="Meshstead.Scope"/>.</summary>
    public string Scope { get; set; } = "";

    public List<ListItem> Items { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// The union of the tags of every turn that changed the list: a read of it carries them. Only ever grows. Empty on
    /// a list from before it existed.
    /// </summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>Some turn that changed the list had no guest listening: it is not read to a guest. False on an older list.</summary>
    public bool WrittenWithoutGuest { get; set; }
}

/// <summary>One line on a list.</summary>
public sealed class ListItem
{
    public string Text { get; set; } = "";
    public bool Done { get; set; }
    public DateTimeOffset AddedAt { get; set; }

    /// <summary>Who was speaking when it was added. Always the turn's speaker, never anything a call says.</summary>
    public Guid AddedBy { get; set; }
}
