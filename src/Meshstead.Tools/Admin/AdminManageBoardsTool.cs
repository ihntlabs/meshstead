using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Boards;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_manage_boards</c>: conversational admin management of Kanban <see cref="WorkBoard"/> documents
/// (<c>create</c>, <c>update_settings</c>, <c>archive</c>).
/// Strictly unkeyed (<c>TurnKey = null</c>) single-call approval so <c>AllowCodeShip</c> and <c>AutoDispatch</c>
/// always require explicit single-call approval.
/// </summary>
public sealed class AdminManageBoardsTool : ITool
{
    public const string Name = "admin_manage_boards";
    public const string Group = AdminManageAgentTool.Group;

    private const string Schema = """
        {
          "type": "object",
          "required": ["action"],
          "properties": {
            "action": {
              "type": "string",
              "enum": ["create", "update_settings", "archive"],
              "description": "Board management action."
            },
            "board": {
              "type": "string",
              "description": "For update_settings or archive: board GUID or name."
            },
            "name": {
              "type": "string",
              "description": "For create: board display name."
            },
            "description": {
              "type": ["string", "null"],
              "description": "For create: optional board description."
            },
            "scope": {
              "type": "string",
              "enum": ["org", "room", "personal"],
              "description": "For create: visibility scope (default org)."
            },
            "room_id": {
              "type": ["string", "null"],
              "description": "For create with scope=room: shared room GUID."
            },
            "auto_dispatch": { "type": "boolean", "description": "Automatically dispatch Ready cards assigned to agents." },
            "coordinator_agent_id": { "type": ["string", "null"], "description": "Agent id coordinating this board's workflow." },
            "reviewer_agent_id": { "type": ["string", "null"], "description": "Agent id reviewing InReview cards on this board." },
            "workflow_room_id": { "type": ["string", "null"], "description": "Shared room GUID where card workflow threads are created." },
            "max_concurrent_dispatches": { "type": "integer", "minimum": 1, "maximum": 10, "description": "Max cards dispatched concurrently (1–10)." },
            "max_handoffs_per_card": { "type": "integer", "minimum": 1, "maximum": 20, "description": "Max agent handoffs per card (1–20)." },
            "deny_and_carry_on": { "type": "boolean", "description": "Whether unattended card runs continue past non-hardline denials." },
            "allow_code_ship": { "type": "boolean", "description": "Whether unattended card runs may push/ship code (requires explicit approval)." },
            "archived": { "type": "boolean", "description": "For archive: true to archive (default), false to restore." }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Create, configure workflow settings (auto-dispatch, coordinator/reviewer agents, workflow room, code-ship), or archive a Kanban work board. Requires explicit single-call admin approval.",
        Schema,
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: Group);

    private sealed record SettingsPatch(
        bool? AutoDispatch,
        bool HasCoordinator, string? CoordinatorAgentId,
        bool HasReviewer, string? ReviewerAgentId,
        bool HasWorkflowRoom, Guid? WorkflowRoomId,
        int? MaxConcurrentDispatches,
        int? MaxHandoffsPerCard,
        bool? DenyAndCarryOn,
        bool? AllowCodeShip);

    private sealed record ValidatedPlan(
        string Action,
        Person Admin,
        Scope TargetScope,
        WorkBoard? Existing = null,
        string? Name = null,
        string? Description = null,
        Guid? RoomId = null,
        SettingsPatch? Patch = null,
        bool Archived = true);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        // Strictly unkeyed (TurnKey = null, StandingKey = null): AllowCodeShip / AutoDispatch always ask per call.
        return new ApprovalNeed(BuildSummary(plan!), plan!.TargetScope);
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Workspaces.For(ctx).Scope);
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ToolResult.Fail(failure, vis);

        var p = plan!;
        var db = services.GetRequiredService<IDocumentStore>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();
        var notifier = services.GetService<IBoardChangeNotifier>();

        switch (p.Action)
        {
            case "create":
            {
                var boardStore = services.GetRequiredService<BoardStore>();
                var actor = CardActor.Person(p.Admin.Id, p.Admin.DisplayName);
                var created = await boardStore.CreateBoardAsync(
                    ctx.Org.Value, p.Name!, p.Description, p.TargetScope, p.RoomId, actor, now, ct);
                if (!created.Ok || created.Value is null)
                    return ToolResult.Fail(created.Error ?? "Could not create board.", vis);

                var board = created.Value;
                if (p.Patch is { } patch)
                {
                    await using var session = db.LightweightSession();
                    var live = await session.LoadAsync<WorkBoard>(board.Id, ct) ?? board;
                    var err = ApplyPatch(live, patch, now);
                    if (err is not null)
                        return ToolResult.Fail(err, vis);
                    session.Store(live);
                    await session.SaveChangesAsync(ct);
                    board = live;
                }

                if (notifier is not null)
                    await notifier.BoardChangedAsync(ctx.Org.Value, board.Id, BoardChangeKinds.BoardCreated, ct: ct);

                return ToolResult.Ok(SerializeBoard("create", board), vis);
            }

            case "update_settings":
            {
                await using var session = db.LightweightSession();
                var board = await session.LoadAsync<WorkBoard>(p.Existing!.Id, ct);
                if (board is null || board.OrgId != ctx.Org.Value)
                    return ToolResult.Fail("Board no longer exists.", vis);

                var err = ApplyPatch(board, p.Patch!, now);
                if (err is not null)
                    return ToolResult.Fail(err, vis);

                session.Store(board);
                await session.SaveChangesAsync(ct);

                if (notifier is not null)
                    await notifier.BoardChangedAsync(ctx.Org.Value, board.Id, BoardChangeKinds.BoardUpdated, ct: ct);

                return ToolResult.Ok(SerializeBoard("update_settings", board), vis);
            }

            case "archive":
            {
                await using var session = db.LightweightSession();
                var board = await session.LoadAsync<WorkBoard>(p.Existing!.Id, ct);
                if (board is null || board.OrgId != ctx.Org.Value)
                    return ToolResult.Fail("Board no longer exists.", vis);

                board.Archived = p.Archived;
                board.LiveNameKey = p.Archived ? $"{board.NameKey}|{board.Id:N}" : board.NameKey;
                board.UpdatedAt = now;
                session.Store(board);
                await session.SaveChangesAsync(ct);

                if (notifier is not null)
                    await notifier.BoardChangedAsync(ctx.Org.Value, board.Id, BoardChangeKinds.BoardArchived, ct: ct);

                return ToolResult.Ok(SerializeBoard("archive", board), vis);
            }

            default:
                return ToolResult.Fail($"Unsupported action '{p.Action}'.", vis);
        }
    }

    private static string? ApplyPatch(WorkBoard board, SettingsPatch patch, DateTimeOffset now) =>
        BoardStore.ApplySettings(
            board,
            autoDispatch: patch.AutoDispatch ?? board.AutoDispatch,
            reviewerAgentId: patch.HasReviewer ? patch.ReviewerAgentId : board.ReviewerAgentId,
            coordinatorAgentId: patch.HasCoordinator ? patch.CoordinatorAgentId : board.CoordinatorAgentId,
            maxConcurrentDispatches: patch.MaxConcurrentDispatches ?? board.MaxConcurrentDispatches,
            maxHandoffsPerCard: patch.MaxHandoffsPerCard ?? board.MaxHandoffsPerCard,
            denyAndCarryOn: patch.DenyAndCarryOn ?? board.DenyAndCarryOn,
            now: now,
            workflowRoomId: patch.HasWorkflowRoom ? patch.WorkflowRoomId : board.WorkflowRoomId,
            allowCodeShip: patch.AllowCodeShip ?? board.AllowCodeShip);

    private static string SerializeBoard(string action, WorkBoard b) =>
        JsonSerializer.Serialize(new
        {
            action,
            id = b.Id,
            name = b.Name,
            description = b.Description,
            scope = b.Scope,
            room_id = b.RoomId,
            archived = b.Archived,
            auto_dispatch = b.AutoDispatch,
            coordinator_agent_id = b.CoordinatorAgentId,
            reviewer_agent_id = b.ReviewerAgentId,
            workflow_room_id = b.WorkflowRoomId,
            max_concurrent_dispatches = b.MaxConcurrentDispatches,
            max_handoffs_per_card = b.MaxHandoffsPerCard,
            deny_and_carry_on = b.DenyAndCarryOn,
            allow_code_ship = b.AllowCodeShip,
        }, AdminToolHelpers.JsonOptions);

    private static async Task<(ValidatedPlan? Plan, string? Failure)> ValidateAsync(
        string rawJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!AdminToolHelpers.TryParseObject(rawJson, out var root, out var parseErr))
            return (null, parseErr);

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        var (admin, authErr) = await AdminToolHelpers.AuthorizeActiveAdminAsync(ctx, q, "manage Kanban boards", ct);
        if (authErr is not null)
            return (null, authErr);

        if (!AdminToolHelpers.TryGetRequiredString(root, "action", out var action, out var actErr))
            return (null, actErr);

        switch (action)
        {
            case "create":
            {
                if (!AdminToolHelpers.TryGetRequiredString(root, "name", out var name, out var nameErr))
                    return (null, nameErr);
                if (name.Length > WorkBoard.MaxNameChars)
                    return (null, $"Board name must be at most {WorkBoard.MaxNameChars} characters.");
                if (!AdminToolHelpers.TryGetOptionalString(root, "description", out _, out var desc, out var descErr))
                    return (null, descErr);
                if (desc is { Length: > WorkBoard.MaxDescriptionChars })
                    return (null, $"Board description must be at most {WorkBoard.MaxDescriptionChars} characters.");

                if (!AdminToolHelpers.TryGetOptionalString(root, "scope", out _, out var rawScope, out var scopeErr))
                    return (null, scopeErr);
                if (!AdminToolHelpers.TryGetOptionalGuid(root, "room_id", out _, out var roomId, out var roomErr))
                    return (null, roomErr);

                var scopeKind = (rawScope ?? "org").Trim().ToLowerInvariant();
                Scope scope;
                Guid? resolvedRoomId = null;
                switch (scopeKind)
                {
                    case "org":
                        scope = Scope.Org(ctx.Org);
                        break;
                    case "personal":
                        scope = Scope.Person(ctx.Speaker);
                        break;
                    case "room":
                        if (roomId is null)
                            return (null, "Parameter \"room_id\" is required when scope is \"room\".");
                        var room = await q.LoadAsync<Room>(roomId.Value, ct);
                        if (room is null || room.OrgId != ctx.Org.Value || room.Kind != RoomKind.Shared || room.DeletingAt is not null)
                            return (null, $"Shared room '{roomId.Value}' was not found in this organization.");
                        scope = Scope.Room(new RoomId(room.Id));
                        resolvedRoomId = room.Id;
                        break;
                    default:
                        return (null, "Parameter \"scope\" must be \"org\", \"room\", or \"personal\".");
                }

                var (patch, patchErr) = await ParseSettingsPatchAsync(root, ctx, q, ct);
                if (patchErr is not null)
                    return (null, patchErr);

                return (new ValidatedPlan(action, admin!, scope, Name: name, Description: desc?.Trim(), RoomId: resolvedRoomId, Patch: patch), null);
            }

            case "update_settings":
            {
                var (board, boardErr) = await ResolveBoardAsync(root, ctx, q, ct);
                if (boardErr is not null || board is null)
                    return (null, boardErr);

                var (patch, patchErr) = await ParseSettingsPatchAsync(root, ctx, q, ct);
                if (patchErr is not null)
                    return (null, patchErr);
                if (patch is null)
                    return (null, "Provide at least one setting to update.");

                var target = Scope.TryParse(board.Scope, out var parsed) ? parsed : Scope.Org(ctx.Org);
                return (new ValidatedPlan(action, admin!, target, Existing: board, Patch: patch), null);
            }

            case "archive":
            {
                var (board, boardErr) = await ResolveBoardAsync(root, ctx, q, ct);
                if (boardErr is not null || board is null)
                    return (null, boardErr);

                if (!AdminToolHelpers.TryGetOptionalBool(root, "archived", out _, out var archived, out var archErr))
                    return (null, archErr);

                var target = Scope.TryParse(board.Scope, out var parsed) ? parsed : Scope.Org(ctx.Org);
                return (new ValidatedPlan(action, admin!, target, Existing: board, Archived: archived ?? true), null);
            }

            default:
                return (null, "Parameter \"action\" must be one of: create, update_settings, archive.");
        }
    }

    private static async Task<(WorkBoard? Board, string? Error)> ResolveBoardAsync(
        JsonElement root, TurnContext ctx, IQuerySession q, CancellationToken ct)
    {
        if (!AdminToolHelpers.TryGetRequiredString(root, "board", out var boardRef, out var refErr))
            return (null, refErr);

        if (Guid.TryParse(boardRef, out var id))
        {
            var found = await q.LoadAsync<WorkBoard>(id, ct);
            return found is not null && found.OrgId == ctx.Org.Value
                ? (found, null)
                : (null, $"Board '{id}' was not found in this organization.");
        }

        var key = WorkBoard.KeyFor(boardRef);
        var matches = await q.Query<WorkBoard>()
            .Where(b => b.OrgId == ctx.Org.Value && b.NameKey == key)
            .ToListAsync(ct);
        if (matches.Count == 1) return (matches[0], null);
        if (matches.Count > 1) return (null, $"Multiple boards match \"{boardRef}\"; specify the board GUID.");
        return (null, $"No board named \"{boardRef}\" was found in this organization.");
    }

    private static async Task<(SettingsPatch? Patch, string? Error)> ParseSettingsPatchAsync(
        JsonElement root, TurnContext ctx, IQuerySession q, CancellationToken ct)
    {
        if (!AdminToolHelpers.TryGetOptionalBool(root, "auto_dispatch", out var hasAuto, out var autoDispatch, out var err)) return (null, err);
        if (!AdminToolHelpers.TryGetOptionalString(root, "coordinator_agent_id", out var hasCoord, out var coordId, out err)) return (null, err);
        if (!AdminToolHelpers.TryGetOptionalString(root, "reviewer_agent_id", out var hasRev, out var revId, out err)) return (null, err);
        if (!AdminToolHelpers.TryGetOptionalGuid(root, "workflow_room_id", out var hasWfRoom, out var wfRoomId, out err)) return (null, err);
        if (!AdminToolHelpers.TryGetOptionalInt(root, "max_concurrent_dispatches", out var hasConc, out var maxConc, out err)) return (null, err);
        if (!AdminToolHelpers.TryGetOptionalInt(root, "max_handoffs_per_card", out var hasHandoffs, out var maxHandoffs, out err)) return (null, err);
        if (!AdminToolHelpers.TryGetOptionalBool(root, "deny_and_carry_on", out var hasDeny, out var denyCarryOn, out err)) return (null, err);
        if (!AdminToolHelpers.TryGetOptionalBool(root, "allow_code_ship", out var hasShip, out var allowCodeShip, out err)) return (null, err);

        if (!hasAuto && !hasCoord && !hasRev && !hasWfRoom && !hasConc && !hasHandoffs && !hasDeny && !hasShip)
            return (null, null);

        if (maxConc is < 1 or > 10)
            return (null, "Parameter \"max_concurrent_dispatches\" must be between 1 and 10.");
        if (maxHandoffs is < 1 or > 20)
            return (null, "Parameter \"max_handoffs_per_card\" must be between 1 and 20.");

        string? normCoord = string.IsNullOrWhiteSpace(coordId) ? null : coordId.Trim();
        if (normCoord is not null)
        {
            var agent = await q.LoadAsync<AgentDefinition>(normCoord, ct);
            if (agent is null || agent.OrgId != ctx.Org.Value)
                return (null, $"Coordinator agent '{normCoord}' does not exist in this organization.");
        }

        string? normRev = string.IsNullOrWhiteSpace(revId) ? null : revId.Trim();
        if (normRev is not null)
        {
            var agent = await q.LoadAsync<AgentDefinition>(normRev, ct);
            if (agent is null || agent.OrgId != ctx.Org.Value)
                return (null, $"Reviewer agent '{normRev}' does not exist in this organization.");
        }

        if (wfRoomId is { } rid)
        {
            var room = await q.LoadAsync<Room>(rid, ct);
            if (room is null || room.OrgId != ctx.Org.Value || room.Kind != RoomKind.Shared || room.DeletingAt is not null)
                return (null, $"Workflow room '{rid}' is not an active shared room in this organization.");
        }

        return (new SettingsPatch(
            autoDispatch, hasCoord, normCoord, hasRev, normRev, hasWfRoom, wfRoomId,
            maxConc, maxHandoffs, denyCarryOn, allowCodeShip), null);
    }

    private static string BuildSummary(ValidatedPlan p)
    {
        var sb = new StringBuilder();
        switch (p.Action)
        {
            case "create":
                sb.Append($"Create Kanban board \"{p.Name}\" ({p.TargetScope})");
                break;
            case "update_settings":
                sb.Append($"Update settings for board \"{p.Existing!.Name}\"");
                break;
            case "archive":
                sb.Append($"{(p.Archived ? "Archive" : "Restore")} board \"{p.Existing!.Name}\"");
                break;
        }
        if (p.Patch is { } patch)
        {
            if (patch.AutoDispatch is { } ad) sb.Append($"\nAuto-dispatch: {(ad ? "on" : "off")}");
            if (patch.HasCoordinator) sb.Append($"\nCoordinator: {patch.CoordinatorAgentId ?? "(none)"}");
            if (patch.HasReviewer) sb.Append($"\nReviewer: {patch.ReviewerAgentId ?? "(none)"}");
            if (patch.AllowCodeShip is { } ship) sb.Append($"\nAllow unattended code-ship: {(ship ? "YES" : "no")}");
        }
        return sb.ToString();
    }
}
