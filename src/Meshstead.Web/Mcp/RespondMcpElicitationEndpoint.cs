using System.Text.Json;
using Marten;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Mcp;

public sealed record RespondMcpElicitationRequest(
    string Action,
    Dictionary<string, JsonElement>? Content = null)
{
    public override string ToString() => nameof(RespondMcpElicitationRequest);
}

public sealed record McpElicitationActionScene(
    McpElicitationRequestInfo Request,
    string TargetPersonName,
    bool CanAccept,
    bool CanDecline,
    bool Archived);

public static class RespondMcpElicitationEndpoint
{
    public const string AlreadyResolvedTitle = "This MCP elicitation request is no longer active.";

    public static async Task<(ProblemDetails, McpElicitationActionScene?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        IQuerySession session,
        IMcpElicitationCoordinator coordinator,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var req = coordinator.Find(id);
        if (req is null)
            return (Refusals.NotFound(), null);

        var room = await session.LoadAsync<Room>(req.RoomId, ct);
        if (room is null || room.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(req.OrgId), ct);
        var viewer = new PersonId(caller.Id);
        var roomId = new RoomId(req.RoomId);
        if (!ApprovalAuthority.CanSeeElicitation(viewer, req, roomId, org))
            return (Refusals.NotFound(), null);

        var (canAccept, canDecline) = ApprovalAuthority.ForElicitationRole(viewer, req, roomId, org);
        var targetName = (await session.LoadAsync<Person>(req.TargetPersonId, ct))?.DisplayName ?? "Someone";
        return (WolverineContinue.NoProblems, new McpElicitationActionScene(req, targetName, canAccept, canDecline, room.Archived));
    }

    public static ProblemDetails Validate(
        RespondMcpElicitationRequest? body,
        [NotBody] McpElicitationActionScene scene)
    {
        if (body is null || !TryParseAction(body.Action, out var action))
            return Refusals.BadRequest("Action must be 'accept', 'decline', or 'cancel'.");

        if (action == McpElicitationAction.Accept && !scene.CanAccept)
            return Refusals.Forbidden();
        if (action is McpElicitationAction.Decline or McpElicitationAction.Cancel && !scene.CanDecline)
            return Refusals.Forbidden();

        if (scene.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);
        if (scene.Request.Status != McpElicitationStatus.Pending)
            return Refusals.Conflict(AlreadyResolvedTitle);

        if (action == McpElicitationAction.Accept
            && !McpElicitationSchemaValidator.ValidateContent(scene.Request.Schema, body.Content, out _, out var err))
        {
            return Refusals.BadRequest(err ?? "Invalid elicitation response.");
        }

        return WolverineContinue.NoProblems;
    }

    [NonTransactional]
    [WolverinePost("/api/mcp-elicitations/{id}/respond")]
    public static Results<Ok<McpElicitationView>, ProblemHttpResult> Post(
        Guid id,
        RespondMcpElicitationRequest body,
        [NotBody] Person caller,
        [NotBody] McpElicitationActionScene scene,
        IMcpElicitationCoordinator coordinator)
    {
        TryParseAction(body.Action, out var action);
        Dictionary<string, JsonElement>? normalized = null;
        if (action == McpElicitationAction.Accept)
            McpElicitationSchemaValidator.ValidateContent(scene.Request.Schema, body.Content, out normalized, out _);

        var resolution = new McpElicitationResolution(action, normalized);
        if (!coordinator.TryComplete(id, resolution, out var updated) || updated is null)
            return TypedResults.Problem(Refusals.Conflict(AlreadyResolvedTitle));

        var (canAccept, canDecline) = (false, false);
        return TypedResults.Ok(McpElicitationView.Of(updated, scene.TargetPersonName, canAccept, canDecline));
    }

    private static bool TryParseAction(string? raw, out McpElicitationAction action)
    {
        if (string.Equals(raw?.Trim(), "accept", StringComparison.OrdinalIgnoreCase))
        {
            action = McpElicitationAction.Accept;
            return true;
        }
        if (string.Equals(raw?.Trim(), "decline", StringComparison.OrdinalIgnoreCase))
        {
            action = McpElicitationAction.Decline;
            return true;
        }
        if (string.Equals(raw?.Trim(), "cancel", StringComparison.OrdinalIgnoreCase))
        {
            action = McpElicitationAction.Cancel;
            return true;
        }
        action = default;
        return false;
    }
}
