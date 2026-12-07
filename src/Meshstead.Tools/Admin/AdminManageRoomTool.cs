using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_manage_room</c>: creates or updates a shared <see cref="Room"/> in the organization with explicit
/// single-call admin approval (<see cref="ApprovalNeed"/> with <c>TurnKey = null</c> and <c>StandingKey = null</c>).
/// </summary>
public sealed class AdminManageRoomTool : ITool
{
    public const string Name = "admin_manage_room";
    public const string Group = AdminManageAgentTool.Group;
    private const int MaxRoomNameLength = 100;

    private const string Schema = """
        {
          "type": "object",
          "required": ["action"],
          "properties": {
            "action": {
              "type": "string",
              "enum": ["create", "rename", "set_agents", "set_people", "set_access", "archive"],
              "description": "Room management action to perform."
            },
            "room_id": {
              "type": "string",
              "description": "Target shared room GUID. Required for all actions except create."
            },
            "name": {
              "type": "string",
              "description": "Room display name (1–100 characters). Required for create and rename."
            },
            "open_to_org": {
              "type": "boolean",
              "description": "Whether every active org member automatically belongs to this shared room."
            },
            "group_id": {
              "type": ["string", "null"],
              "description": "Optional OrgGroup GUID scoping this room, or null to clear."
            },
            "open_to_group": {
              "type": "boolean",
              "description": "When group_id is set, whether every member of that group belongs to the room automatically."
            },
            "people": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Person GUIDs in the room (for create or set_people)."
            },
            "agents": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Agent slug ids in the room (for create or set_agents)."
            },
            "archived": {
              "type": "boolean",
              "description": "Whether the room is archived (required for archive)."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Create or manage a shared room (rename, set agents/people, configure access, or archive). Requires explicit admin approval.",
        Schema,
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: Group);

    private sealed record ValidatedPlan(
        string Action,
        Person Admin,
        Room? Existing,
        string? RoomName,
        bool? OpenToOrg,
        bool HasGroupId,
        Guid? GroupId,
        OrgGroup? Group,
        bool? OpenToGroup,
        List<Guid>? People,
        List<string>? Agents,
        bool? Archived,
        List<Guid> OrgActivePeopleIds);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        return new ApprovalNeed(BuildSummary(plan!), Scope.Org(ctx.Org));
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

        await using var session = db.LightweightSession();
        Room room;
        switch (p.Action)
        {
            case "create":
            {
                var openToOrg = p.OpenToOrg ?? false;
                var openToGroup = p.GroupId is not null && (p.OpenToGroup ?? false);
                room = new Room
                {
                    Id = Guid.NewGuid(),
                    OrgId = ctx.Org.Value,
                    Kind = RoomKind.Shared,
                    Name = p.RoomName!,
                    Agents = p.Agents ?? [],
                    Owner = p.Admin.Id,
                    OpenToOrg = openToOrg,
                    GroupId = p.GroupId,
                    OpenToGroup = openToGroup,
                };
                RoomOwnership.Join(room, p.Admin.Id, now);
                IEnumerable<Guid> initialPeople = openToOrg
                    ? p.OrgActivePeopleIds
                    : openToGroup && p.Group is not null
                        ? p.Group.Members
                        : (p.People ?? []);
                foreach (var pid in initialPeople.Distinct())
                    RoomOwnership.Join(room, pid, now);

                session.Insert(room);
                AppendRoomEvent(session, room, RoomEventKind.Created, p.Admin.Id, null, now);
                break;
            }
            case "rename":
            {
                room = (await session.LoadAsync<Room>(p.Existing!.Id, ct))!;
                room.Name = p.RoomName!;
                session.Store(room);
                AppendRoomEvent(session, room, RoomEventKind.Renamed, p.Admin.Id, null, now);
                break;
            }
            case "set_agents":
            {
                room = (await session.LoadAsync<Room>(p.Existing!.Id, ct))!;
                var nextAgents = p.Agents!;
                foreach (var removed in room.Agents.Where(a => !nextAgents.Contains(a, StringComparer.Ordinal)))
                {
                    if (!room.FormerAgents.Contains(removed, StringComparer.Ordinal))
                        room.FormerAgents.Add(removed);
                }
                room.Agents = nextAgents;
                room.FormerAgents.RemoveAll(a => nextAgents.Contains(a, StringComparer.Ordinal));
                session.Store(room);
                AppendRoomEvent(session, room, RoomEventKind.AgentsChanged, p.Admin.Id, null, now);
                break;
            }
            case "set_people":
            {
                room = (await session.LoadAsync<Room>(p.Existing!.Id, ct))!;
                var desired = p.People!.ToHashSet();
                var toRemove = room.People.Where(id => !desired.Contains(id)).ToList();
                foreach (var pid in toRemove)
                    RoomOwnership.Remove(room, pid);
                foreach (var pid in p.People!)
                    RoomOwnership.Join(room, pid, now);

                if (room.Owner is { } ownerId && !room.People.Contains(ownerId))
                {
                    var orgPeople = await session.Query<Person>().Where(x => x.OrgId == ctx.Org.Value).ToListAsync(ct);
                    var roles = orgPeople.ToDictionary(x => new PersonId(x.Id), x => x.Role);
                    var fallback = RoomOwnership.FallbackAdmin(orgPeople);
                    var newOwner = RoomOwnership.HandOn(room, ownerId, roles, fallback);
                    if (newOwner is not null)
                        AppendRoomEvent(session, room, RoomEventKind.OwnerChanged, p.Admin.Id, newOwner, now);
                }

                session.Store(room);
                AppendRoomEvent(session, room, RoomEventKind.PeopleChanged, p.Admin.Id, null, now);
                break;
            }
            case "set_access":
            {
                room = (await session.LoadAsync<Room>(p.Existing!.Id, ct))!;
                if (p.OpenToOrg is { } openToOrg)
                    room.OpenToOrg = openToOrg;
                if (p.HasGroupId)
                    room.GroupId = p.GroupId;
                if (p.OpenToGroup is { } openToGroup)
                    room.OpenToGroup = room.GroupId is not null && openToGroup;
                else if (room.GroupId is null)
                    room.OpenToGroup = false;

                var added = 0;
                if (room.OpenToOrg)
                {
                    foreach (var pid in p.OrgActivePeopleIds)
                    {
                        if (!room.People.Contains(pid))
                        {
                            RoomOwnership.Join(room, pid, now);
                            added++;
                        }
                    }
                }
                else if (room.OpenToGroup && p.Group is not null)
                {
                    foreach (var pid in p.Group.Members)
                    {
                        if (!room.People.Contains(pid))
                        {
                            RoomOwnership.Join(room, pid, now);
                            added++;
                        }
                    }
                }

                session.Store(room);
                if (added > 0)
                    AppendRoomEvent(session, room, RoomEventKind.PeopleChanged, p.Admin.Id, null, now);
                break;
            }
            case "archive":
            {
                room = (await session.LoadAsync<Room>(p.Existing!.Id, ct))!;
                var archived = p.Archived!.Value;
                if (archived)
                {
                    room.ArchivedAt = now;
                    room.ArchivedBy = p.Admin.Id;
                    AppendRoomEvent(session, room, RoomEventKind.Archived, p.Admin.Id, null, now);
                }
                else
                {
                    room.ArchivedAt = null;
                    room.ArchivedBy = null;
                    AppendRoomEvent(session, room, RoomEventKind.Restored, p.Admin.Id, null, now);
                }
                session.Store(room);
                break;
            }
            default:
                return ToolResult.Fail($"Unsupported action '{p.Action}'.", vis);
        }

        await session.SaveChangesAsync(ct);

        var result = new
        {
            action = p.Action,
            room_id = room.Id,
            name = room.Name,
            kind = room.Kind.ToString(),
            open_to_org = room.OpenToOrg,
            group_id = room.GroupId,
            open_to_group = room.OpenToGroup,
            people = room.People,
            agents = room.Agents,
            archived = room.Archived,
        };
        return ToolResult.Ok(JsonSerializer.Serialize(result, AdminToolHelpers.JsonOptions), vis);
    }

    private static void AppendRoomEvent(
        IDocumentSession session,
        Room room,
        RoomEventKind kind,
        Guid actor,
        Guid? subject,
        DateTimeOffset at)
    {
        var (audit, notice) = RoomRecords.For(room, kind, actor, subject, at);
        session.Insert(audit);
        if (notice is not null)
            session.Insert(notice);
    }

    private static async Task<(ValidatedPlan? Plan, string? Failure)> ValidateAsync(
        string rawJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!AdminToolHelpers.TryParseObject(rawJson, out var root, out var parseErr))
            return (null, parseErr);

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        var (admin, authError) = await AdminToolHelpers.AuthorizeActiveAdminAsync(ctx, q, "manage rooms", ct);
        if (authError is not null)
            return (null, authError);

        if (!AdminToolHelpers.TryGetRequiredString(root, "action", out var action, out var actionErr))
            return (null, actionErr);

        if (action is not ("create" or "rename" or "set_agents" or "set_people" or "set_access" or "archive"))
            return (null, "Parameter \"action\" must be one of: create, rename, set_agents, set_people, set_access, archive.");

        Room? existing = null;
        if (action != "create")
        {
            if (!AdminToolHelpers.TryGetRequiredGuid(root, "room_id", out var roomId, out var roomIdErr))
                return (null, roomIdErr);

            existing = await q.LoadAsync<Room>(roomId, ct);
            if (existing is null || existing.OrgId != ctx.Org.Value || existing.DeletingAt is not null)
                return (null, $"No room '{roomId}' exists in this organization.");
            if (existing.Kind != RoomKind.Shared)
                return (null, "Only shared rooms can be managed with admin_manage_room.");
        }

        string? roomName = null;
        if (action is "create" or "rename")
        {
            if (!AdminToolHelpers.TryGetRequiredString(root, "name", out var rawName, out var nameErr))
                return (null, nameErr);
            if (rawName.Length > MaxRoomNameLength)
                return (null, $"Room name must be at most {MaxRoomNameLength} characters.");
            roomName = rawName;
        }

        if (!AdminToolHelpers.TryGetOptionalBool(root, "open_to_org", out _, out var openToOrg, out var otoErr))
            return (null, otoErr);
        if (!AdminToolHelpers.TryGetOptionalGuid(root, "group_id", out var hasGroupId, out var groupId, out var gidErr))
            return (null, gidErr);
        if (!AdminToolHelpers.TryGetOptionalBool(root, "open_to_group", out _, out var openToGroup, out var otgErr))
            return (null, otgErr);

        var effectiveGroupId = hasGroupId ? groupId : existing?.GroupId;
        OrgGroup? group = null;
        if (effectiveGroupId is { } gid)
        {
            group = await q.LoadAsync<OrgGroup>(gid, ct);
            if (group is null || group.OrgId != ctx.Org.Value)
                return (null, $"Group '{gid}' does not exist in this organization.");
        }

        if (!AdminToolHelpers.TryGetOptionalGuidList(root, "people", out var hasPeople, out var people, out var peopleErr))
            return (null, peopleErr);
        if (action == "set_people" && !hasPeople)
            return (null, "Parameter \"people\" is required for set_people.");

        if (hasPeople && people.Count > 0)
        {
            var foundPeople = await q.Query<Person>()
                .Where(p => p.OrgId == ctx.Org.Value && p.DisabledAt == null && people.Contains(p.Id))
                .Select(p => p.Id)
                .ToListAsync(ct);
            var foundSet = foundPeople.ToHashSet();
            var missing = people.FirstOrDefault(id => !foundSet.Contains(id));
            if (missing != Guid.Empty)
                return (null, $"Person '{missing}' does not exist or is deactivated in this organization.");
        }

        if (!AdminToolHelpers.TryGetOptionalStringList(root, "agents", out var hasAgents, out var agents, out var agentsErr))
            return (null, agentsErr);
        if (action == "set_agents" && !hasAgents)
            return (null, "Parameter \"agents\" is required for set_agents.");

        if (hasAgents && agents.Count > 0)
        {
            var foundAgents = await q.Query<AgentDefinition>()
                .Where(a => a.OrgId == ctx.Org.Value && a.ArchivedAt == null && agents.Contains(a.Id))
                .Select(a => a.Id)
                .ToListAsync(ct);
            var foundSet = foundAgents.ToHashSet(StringComparer.Ordinal);
            var missing = agents.FirstOrDefault(id => !foundSet.Contains(id));
            if (missing is not null)
                return (null, $"Agent '{missing}' does not exist or is archived in this organization.");
        }

        if (!AdminToolHelpers.TryGetOptionalBool(root, "archived", out var hasArchived, out var archived, out var archErr))
            return (null, archErr);
        if (action == "archive" && (!hasArchived || archived is null))
            return (null, "Parameter \"archived\" (boolean) is required for archive.");

        List<Guid> orgActivePeopleIds = [];
        if ((openToOrg == true) || (action == "set_access" && existing?.OpenToOrg == true && openToOrg != false))
        {
            orgActivePeopleIds = (await q.Query<Person>()
                .Where(p => p.OrgId == ctx.Org.Value && p.DisabledAt == null)
                .Select(p => p.Id)
                .ToListAsync(ct)).ToList();
        }

        return (new ValidatedPlan(
            action,
            admin!,
            existing,
            roomName,
            openToOrg,
            hasGroupId,
            groupId,
            group,
            openToGroup,
            hasPeople ? people : null,
            hasAgents ? agents : null,
            archived,
            orgActivePeopleIds), null);
    }

    private static string BuildSummary(ValidatedPlan p)
    {
        var sb = new StringBuilder();
        switch (p.Action)
        {
            case "create":
                sb.Append($"Create shared room \"{p.RoomName}\"");
                if (p.OpenToOrg == true) sb.Append(" (open to org)");
                if (p.Group is not null) sb.Append($" (group: {p.Group.Name})");
                if (p.Agents is { Count: > 0 }) sb.Append($"\nAgents: {string.Join(", ", p.Agents)}");
                if (p.People is { Count: > 0 }) sb.Append($"\nPeople: {p.People.Count}");
                break;
            case "rename":
                sb.Append($"Rename room \"{p.Existing!.Name}\" ({p.Existing.Id}) to \"{p.RoomName}\"");
                break;
            case "set_agents":
                sb.Append($"Set agents on room \"{p.Existing!.Name}\" ({p.Existing.Id}): {(p.Agents!.Count > 0 ? string.Join(", ", p.Agents) : "none")}");
                break;
            case "set_people":
                sb.Append($"Set {p.People!.Count} member(s) on room \"{p.Existing!.Name}\" ({p.Existing.Id})");
                break;
            case "set_access":
                sb.Append($"Update access on room \"{p.Existing!.Name}\" ({p.Existing.Id})");
                if (p.OpenToOrg is not null) sb.Append($"\nOpen to org: {p.OpenToOrg.Value}");
                if (p.HasGroupId) sb.Append($"\nGroup: {(p.Group is not null ? p.Group.Name : "none")}");
                if (p.OpenToGroup is not null) sb.Append($"\nOpen to group: {p.OpenToGroup.Value}");
                break;
            case "archive":
                sb.Append($"{(p.Archived!.Value ? "Archive" : "Restore")} room \"{p.Existing!.Name}\" ({p.Existing.Id})");
                break;
        }
        return sb.ToString();
    }
}
