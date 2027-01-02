using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Rooms;

public enum RoomKind { Private, Shared, Direct }

/// <summary>A conversation space with an explicit member list of people and agents.</summary>
public sealed class Room
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public RoomKind Kind { get; set; }
    public string Name { get; set; } = "";
    public List<Guid> People { get; set; } = [];
    public List<string> Agents { get; set; } = [];
    /// <summary>Agents removed from a shared room whose per-agent workspaces remain to be cleaned up when the room is deleted.</summary>
    public List<string> FormerAgents { get; set; } = [];

    /// <summary>
    /// Who looks after a shared room. Always null for a private room. Null on a shared room only until the startup
    /// upgrade gives it one. May be an admin who is not in <see cref="People"/> (the fallback owner).
    /// </summary>
    public Guid? Owner { get; set; }
    /// <summary>When each listed person joined; list order is seniority for rooms from before dates were kept.</summary>
    public Dictionary<Guid, DateTimeOffset> JoinedAt { get; set; } = [];
    public DateTimeOffset? ArchivedAt { get; set; }
    public Guid? ArchivedBy { get; set; }
    /// <summary>Set when the room's deletion has begun; it is gone to everyone from then.</summary>
    public DateTimeOffset? DeletingAt { get; set; }

    /// <summary>
    /// The chat the person's scheduled jobs post in ("Briefs &amp; alerts"), set by the first run that creates it. Private rooms only; null
    /// until a job has run, and again if the chat was deleted (the next run makes a new one).
    /// </summary>
    public Guid? BriefsThreadId { get; set; }

    /// <summary>
    /// Primary continuous channel stream for <see cref="RoomKind.Shared"/> and <see cref="RoomKind.Direct"/> rooms.
    /// Always null for <see cref="RoomKind.Private"/> rooms.
    /// </summary>
    public Guid? MainThreadId { get; set; }

    /// <summary>
    /// When true on a shared room, every active member of the organization belongs to the room automatically
    /// (including newly invited people).
    /// </summary>
    public bool OpenToOrg { get; set; }

    /// <summary>Optional <see cref="Orgs.OrgGroup"/> id that this shared room is scoped to.</summary>
    public Guid? GroupId { get; set; }

    /// <summary>
    /// When true on a shared room with <see cref="GroupId"/> set, every current member of that group
    /// belongs to the room automatically.
    /// </summary>
    public bool OpenToGroup { get; set; }

    public const int DefaultChatRetentionDays = 0;
    public const int MinChatRetentionDays = 1;
    public const int MaxChatRetentionDays = 3650;

    /// <summary>
    /// When true on a shared room (the default), room members may use thread auto-approve (YOLO) on their own
    /// <c>@mention</c> turns in this room. Set false to lock down a sensitive shared room so every approval card asks.
    /// </summary>
    public bool AllowMemberYolo { get; set; } = true;

    /// <summary>
    /// Days before messages and inactive threads in this room are automatically deleted by the daily retention sweep.
    /// <c>0</c> (<see cref="DefaultChatRetentionDays"/>) keeps chat history indefinitely.
    /// </summary>
    public int ChatRetentionDays { get; set; }

    public bool Archived => ArchivedAt is not null;
    public bool Gone => DeletingAt is not null;

    public bool HasMember(PersonId person) => People.Contains(person.Value);

    /// <summary>
    /// A private room's id is derived from (person, agent), so there is exactly one per pair and
    /// creating it twice is naturally idempotent.
    /// </summary>
    public static Guid PrivateRoomId(PersonId person, AgentId agent)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:private-room:{person.Value:N}:{agent.Value}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }

    /// <summary>
    /// A direct (1:1 person-to-person) room's id is derived from the sorted pair of person ids,
    /// so there is exactly one per pair and creating it twice is naturally idempotent.
    /// </summary>
    public static Guid DirectRoomId(PersonId a, PersonId b)
    {
        var first = a.Value.ToString("N");
        var second = b.Value.ToString("N");
        if (string.CompareOrdinal(first, second) > 0)
            (first, second) = (second, first);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:direct-room:{first}:{second}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }

    /// <summary>
    /// A room's primary channel stream id is derived deterministically from its room id,
    /// so concurrent opens for the same room converge on one stream.
    /// </summary>
    public static Guid MainThreadIdFor(Guid roomId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:main-thread:{roomId:N}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }
}
