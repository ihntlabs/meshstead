using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Devices;

/// <summary>
/// Canonical Wall-1 eligibility gate for <c>meshstead-node</c> local device tools.
/// Enforced identically at three layers:
/// 1. <c>DecideNextHandler</c> tool offering;
/// 2. Every <c>device_*</c> tool's <c>ApprovalNeededAsync</c> and <c>InvokeAsync</c>;
/// 3. <c>INodeBridge</c> immediately before hub dispatch.
/// </summary>
public static class NodeAccess
{
    public const string PrivateRoomOnlyRefusal =
        "Local device tools are only available in your own active 1-on-1 private chat, initiated directly by you (never in shared rooms, unattended runs, or subagents).";

    public const string OrgDisabledRefusal =
        "Personal device access is disabled for your organization.";

    public static bool IsDeviceToolName(string? name) =>
        !string.IsNullOrEmpty(name) && name.StartsWith("device_", StringComparison.Ordinal);

    /// <summary>
    /// Evaluates the full Wall-1 turn gate:
    /// 1. Room is active <see cref="RoomKind.Private"/> with sole member == <see cref="TurnContext.Speaker"/>;
    /// 2. <see cref="TurnContext.Audience"/> contains only <see cref="TurnContext.Speaker"/>;
    /// 3. <see cref="Initiators.BySpeaker"/> proves single Person initiator == speaker (blocks Job, BoardCard, webhook, Agent, Process);
    /// 4. Not inside any subagent run (<paramref name="parentSubagentRunId"/> is null and <paramref name="delegationDepth"/> == 0);
    /// 5. Speaker is active with a defined role, organization allows personal devices, and (when provided) device is active and owned by speaker.
    /// </summary>
    public static bool IsEligibleTurn(
        TurnContext ctx,
        Room? room,
        Person? speaker,
        Organization? org,
        Guid? parentSubagentRunId = null,
        int delegationDepth = 0,
        UserDevice? device = null)
    {
        if (org is not null && !org.AllowPersonalDevices)
            return false;

        if (room is not { Kind: RoomKind.Private, Archived: false, Gone: false, DeletingAt: null })
            return false;

        if (room.OrgId != ctx.Org.Value)
            return false;

        if (room.People is not [var sole] || sole != ctx.Speaker.Value)
            return false;

        if (ctx.Audience.Count != 1 || !ctx.Audience.Contains(ctx.Speaker))
            return false;

        if (!Initiators.BySpeaker(ctx.InitiatedBy, ctx.Speaker))
            return false;

        if (parentSubagentRunId is not null || delegationDepth != 0)
            return false;

        if (speaker is null || speaker.OrgId != ctx.Org.Value || speaker.DisabledAt is not null || !Enum.IsDefined(speaker.Role))
            return false;

        if (device is not null && (device.RevokedAt is not null || device.PersonId != ctx.Speaker.Value || device.OrgId != ctx.Org.Value))
            return false;

        return true;
    }
}
