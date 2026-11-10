using System.Text.Json.Serialization;

namespace Porchlight.Web.Admin;

/// <summary>Members see id and name; admins also see soul, provider and model.</summary>
public sealed record AgentView(
    string Id,
    string DisplayName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Soul = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Provider = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null);
