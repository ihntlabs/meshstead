using System.Text;

namespace Meshstead.Boards;

/// <summary>
/// A Kanban work board owned by an org, scoped to the org (<c>org:&lt;id&gt;</c>), a room (<c>room:&lt;id&gt;</c>),
/// or a person (<c>person:&lt;id&gt;</c>). Managed through <see cref="BoardStore"/>.
/// </summary>
public sealed class WorkBoard
{
    public const int MaxNameChars = 100;
    public const int MaxDescriptionChars = 1_000;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Name { get; set; } = "";
    public string NameKey { get; set; } = "";
    /// <summary><c>NameKey</c> while live and <c>{NameKey}|{Id:N}</c> when archived, freeing the name for reuse.</summary>
    public string LiveNameKey { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Canonical <see cref="Meshstead.Scope"/> text (<c>org:</c>, <c>room:</c>, or <c>person:</c>).</summary>
    public string Scope { get; set; } = "";
    public Guid? RoomId { get; set; }
    public Guid? GroupId { get; set; }
    public int NextCardNumber { get; set; } = 1;
    public string CreatedByKind { get; set; } = "";
    public string CreatedById { get; set; } = "";
    public string CreatedByName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool Archived { get; set; }
    public bool AutoDispatch { get; set; } = true;
    public string? ReviewerAgentId { get; set; }
    public string? CoordinatorAgentId { get; set; }
    public Guid? WorkflowRoomId { get; set; }
    public int MaxConcurrentDispatches { get; set; } = 2;
    public int MaxHandoffsPerCard { get; set; } = 6;
    public bool DenyAndCarryOn { get; set; }
    public bool AllowCodeShip { get; set; }

    public static string KeyFor(string name) => name.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();
}
