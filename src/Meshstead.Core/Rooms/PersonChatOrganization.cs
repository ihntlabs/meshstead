namespace Meshstead.Rooms;

/// <summary>
/// One flat personal sidebar folder created by a person to group rooms they belong to.
/// Serialized inside <see cref="PersonChatOrganization.Folders"/> (carries no standalone person or thread foreign key).
/// </summary>
public sealed class PersonRoomFolder
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Per-person chat organization preferences: pinned rooms, pinned threads, and flat room folders.
/// Keyed by the owner's <c>Person.Id</c> (<see cref="Id"/> == <see cref="PersonId"/>) with optimistic concurrency enabled.
/// </summary>
public sealed class PersonChatOrganization
{
    public const int MaxFolders = 20;
    public const int MaxFolderNameLength = 40;
    public const int MaxPinnedRooms = 25;
    public const int MaxPinnedThreads = 50;

    public const string FolderNameRequiredMessage = "A folder name is required (up to 40 characters).";
    public const string FolderNameControlCharsMessage = "Folder names cannot contain control characters.";
    public const string DuplicateFolderNameMessage = "You already have a folder with that name.";
    public const string MaxFoldersMessage = "You can have up to 20 folders.";
    public const string MaxPinnedRoomsMessage = "You can pin up to 25 rooms.";
    public const string MaxPinnedThreadsMessage = "You can pin up to 50 threads.";
    public const string FolderIdRequiredMessage = "A folder ID is required.";
    public const string MainChannelAlreadyAnchoredMessage = "A room's main channel is already anchored at the top.";

    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public Guid OrgId { get; set; }

    /// <summary>Pinned room ID -> UTC timestamp when pinned.</summary>
    public Dictionary<Guid, DateTimeOffset> PinnedRooms { get; set; } = [];

    /// <summary>Pinned thread ID -> UTC timestamp when pinned.</summary>
    public Dictionary<Guid, DateTimeOffset> PinnedThreads { get; set; } = [];

    /// <summary>Flat personal room folders (capped at <see cref="MaxFolders"/>).</summary>
    public List<PersonRoomFolder> Folders { get; set; } = [];

    /// <summary>Room ID -> Folder ID assignment (each room maps to at most one folder in <see cref="Folders"/>).</summary>
    public Dictionary<Guid, Guid> RoomFolders { get; set; } = [];

    public DateTimeOffset UpdatedAt { get; set; }

    public static PersonChatOrganization Create(Guid personId, Guid orgId, DateTimeOffset now) => new()
    {
        Id = personId,
        PersonId = personId,
        OrgId = orgId,
        UpdatedAt = now,
    };

    public static (string? Trimmed, string? Error) ValidateFolderName(string? raw)
    {
        var trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0 || trimmed.Length > MaxFolderNameLength)
        {
            return (null, FolderNameRequiredMessage);
        }

        if (trimmed.Any(char.IsControl))
        {
            return (null, FolderNameControlCharsMessage);
        }

        return (trimmed, null);
    }

    public bool HasFolderNamed(string trimmedName, Guid? exceptFolderId = null) =>
        Folders.Any(f =>
            f.Id != exceptFolderId
            && string.Equals(f.Name, trimmedName, StringComparison.OrdinalIgnoreCase));

    public bool RemoveFolder(Guid folderId)
    {
        var removedFolder = Folders.RemoveAll(f => f.Id == folderId) > 0;

        var staleRooms = RoomFolders
            .Where(kv => kv.Value == folderId)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var roomId in staleRooms)
        {
            RoomFolders.Remove(roomId);
        }

        return removedFolder || staleRooms.Count > 0;
    }

    public bool PruneRooms(IReadOnlySet<Guid> liveAccessibleRoomIds)
    {
        var stalePins = PinnedRooms.Keys
            .Where(roomId => !liveAccessibleRoomIds.Contains(roomId))
            .ToList();

        foreach (var roomId in stalePins)
        {
            PinnedRooms.Remove(roomId);
        }

        var validFolderIds = Folders.Select(f => f.Id).ToHashSet();
        var staleAssignments = RoomFolders
            .Where(kv => !liveAccessibleRoomIds.Contains(kv.Key) || !validFolderIds.Contains(kv.Value))
            .Select(kv => kv.Key)
            .ToList();

        foreach (var roomId in staleAssignments)
        {
            RoomFolders.Remove(roomId);
        }

        return stalePins.Count > 0 || staleAssignments.Count > 0;
    }

    public bool PruneThreads(IReadOnlySet<Guid> liveAccessibleThreadIds)
    {
        var stalePins = PinnedThreads.Keys
            .Where(threadId => !liveAccessibleThreadIds.Contains(threadId))
            .ToList();

        foreach (var threadId in stalePins)
        {
            PinnedThreads.Remove(threadId);
        }

        return stalePins.Count > 0;
    }
}
