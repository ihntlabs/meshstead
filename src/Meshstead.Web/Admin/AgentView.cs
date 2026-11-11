using System.Text.Json.Serialization;

namespace Meshstead.Web.Admin;

/// <summary>
/// Members see id and name; admins also see soul, provider, model, the tool list and the context window.
/// An admin's view leaves <c>contextWindow</c> out when none is set.
/// </summary>
public sealed record AgentView(
    string Id,
    string DisplayName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Soul = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Provider = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Tools = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ContextWindow = null);
