using System.Security.Cryptography;
using System.Text;

namespace Porchlight.Rooms;

public enum RoomKind { Private, Group }

/// <summary>A conversation space with an explicit member list of people and agents.</summary>
public sealed class Room
{
    public Guid Id { get; set; }
    public Guid CircleId { get; set; }
    public RoomKind Kind { get; set; }
    public string Name { get; set; } = "";
    public List<Guid> People { get; set; } = [];
    public List<string> Agents { get; set; } = [];
    /// <summary>The agent that answers when nobody is mentioned. Empty means no automatic replies.</summary>
    public string DefaultAgent { get; set; } = "";

    public bool HasMember(PersonId person) => People.Contains(person.Value);

    /// <summary>
    /// A private room's id is derived from (person, agent), so there is exactly one per pair and
    /// creating it twice is naturally idempotent.
    /// </summary>
    public static Guid PrivateRoomId(PersonId person, AgentId agent)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"porchlight:private-room:{person.Value:N}:{agent.Value}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), RFC 9562
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // variant
        return new Guid(bytes);
    }
}
