using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Devices;

/// <summary>
/// Single source of truth for Wall-1 scope checks on headless <see cref="NodeDeviceKind.WorkspaceHost"/> devices,
/// shared by <c>RunExternalAgentTurnHandler</c> and <c>NodeBridge</c>.
/// </summary>
public static class WorkspaceHostAccess
{
    public const string DisabledRefusal =
        "Workspace host nodes are disabled for this organization.";

    public const string PrivateRoomRefusal =
        "Workspace host nodes only serve shared organization rooms (never private 1-on-1 chats).";

    public const string RoomNotAllowedRefusal =
        "This room is not in the selected scope for this workspace host.";

    public static bool IsRoomAllowed(Guid roomId, WorkspaceHostScope? scope)
    {
        var effective = scope ?? new WorkspaceHostScope();
        return effective.RoomScope switch
        {
            LanBridgeRoomScopeMode.AllOrgRooms => true,
            LanBridgeRoomScopeMode.SelectedRooms => effective.AllowedRoomIds.Contains(roomId),
            _ => false,
        };
    }

    /// <summary>
    /// Evaluates whether a headless <see cref="NodeDeviceKind.WorkspaceHost"/> with <paramref name="scope"/>
    /// may execute <paramref name="ctx"/> in <paramref name="room"/>.
    /// Rejects private 1:1 rooms, inactive/cross-org rooms, unselected rooms, disallowed boards,
    /// scheduled/board-card runs unless <see cref="WorkspaceHostScope.AllowScheduledJobs"/> is enabled,
    /// and subagent runs unless <see cref="WorkspaceHostScope.AllowSubagents"/> is enabled.
    /// </summary>
    public static bool IsTurnAllowed(
        TurnContext ctx,
        Room? room,
        WorkspaceHostScope? scope,
        Guid? boardId = null,
        Guid? parentSubagentRunId = null,
        int delegationDepth = 0)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        if (room is not { Archived: false, Gone: false, DeletingAt: null } || room.OrgId != ctx.Org.Value)
            return false;

        // Personal laptops own Private 1:1 rooms; headless WorkspaceHost nodes serve shared org rooms only.
        if (room.Kind == RoomKind.Private)
            return false;

        var effective = scope ?? new WorkspaceHostScope();

        if (!IsRoomAllowed(room.Id, effective))
            return false;

        if (boardId is { } bid
            && effective.AllowedBoardIds.Count > 0
            && !effective.AllowedBoardIds.Contains(bid))
        {
            return false;
        }

        if ((Initiators.ByJob(ctx.InitiatedBy) || Initiators.ByBoardCard(ctx.InitiatedBy))
            && !effective.AllowScheduledJobs)
        {
            return false;
        }

        if ((parentSubagentRunId is not null
             || delegationDepth > 0
             || ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Subagent))
            && !effective.AllowSubagents)
        {
            return false;
        }

        return true;
    }
}
