using System.Text.Json;
using Meshstead.Mcp;

namespace Meshstead.Web.Mcp;

public sealed record McpElicitationFieldView(
    string Name,
    string Type,
    string? Title,
    string? Description,
    bool Required,
    int? MinLength,
    int? MaxLength,
    string? Format,
    IReadOnlyList<string>? EnumValues,
    IReadOnlyList<string>? EnumNames,
    double? Minimum,
    double? Maximum,
    JsonElement? DefaultValue)
{
    public static McpElicitationFieldView Of(McpElicitationField f) => new(
        f.Name,
        f.Type,
        f.Title,
        f.Description,
        f.Required,
        f.MinLength,
        f.MaxLength,
        f.Format,
        f.EnumValues,
        f.EnumNames,
        f.Minimum,
        f.Maximum,
        f.DefaultValue);
}

public sealed record McpElicitationView(
    Guid Id,
    Guid ThreadId,
    Guid TurnId,
    string CallId,
    string Agent,
    string ServerSlug,
    string ServerName,
    string ToolName,
    string Message,
    IReadOnlyList<McpElicitationFieldView> Fields,
    string Status,
    Guid TargetPersonId,
    string TargetPersonName,
    bool CanAccept,
    bool CanDecline,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ResolvedAt)
{
    public static McpElicitationView Of(
        McpElicitationRequestInfo req,
        string targetPersonName,
        bool canAccept,
        bool canDecline) => new(
            req.Id,
            req.ThreadId,
            req.TurnId,
            req.CallId,
            req.Agent,
            req.ServerSlug,
            req.ServerName,
            req.ToolName,
            req.Message,
            [.. req.Schema.Fields.Select(McpElicitationFieldView.Of)],
            ToWireStatus(req.Status),
            req.TargetPersonId,
            targetPersonName,
            canAccept,
            canDecline,
            req.CreatedAt,
            req.ExpiresAt,
            req.ResolvedAt);

    public static string ToWireStatus(McpElicitationStatus status) => status switch
    {
        McpElicitationStatus.Pending => "pending",
        McpElicitationStatus.Accepted => "accepted",
        McpElicitationStatus.Declined => "declined",
        McpElicitationStatus.Cancelled => "cancelled",
        McpElicitationStatus.TimedOut => "timedOut",
        _ => "cancelled",
    };
}
