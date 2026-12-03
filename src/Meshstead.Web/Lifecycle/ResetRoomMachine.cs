using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class ResetRoomMachineEndpoint
{
    /// <summary>The managed-room gate (<see cref="RoomAccess.ManagedAsync"/>): the owner, or any admin of the room's org.</summary>
    public static Task<(ProblemDetails, Room?)> LoadAsync(Guid roomId, [NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.ManagedAsync(roomId, caller, ct);

    /// <summary>
    /// Removes the room's machine: what runs in it ends, what was installed goes, its /workspace stays, and the next command gets a new
    /// one. The sandbox is asked here, not by a message, so a 204 means it is gone; when it cannot be reached the answer is 503 with its own
    /// sentence and nothing is recorded. Then the room is noted (a notice and an audit record).
    /// </summary>
    [WolverinePost("/api/rooms/{roomId}/machine/reset")]
    public static async Task<(IResult, RoomChange?, LifecycleNotice?)> Post([NotBody] Room room, [NotBody] Person caller, ISandboxClient sandbox,
        Preview.PreviewSessionStore previews, TimeProvider clock, CancellationToken ct)
    {
        try
        {
            foreach (var agent in room.Agents.Distinct(StringComparer.Ordinal))
            {
                var ws = WorkspaceKey.ForRoom(room.Id, agent);
                previews.RevokeForWorkspace(ws);
                await sandbox.StopAsync(ws, ct);
            }
        }
        catch (SandboxUnavailableException e)
        {
            return (Results.Problem(WorkspacePanelAccess.Unavailable(e)), null, null);
        }
        return (Results.NoContent(), RoomChange.NoteOnly(room).Noted(RoomEventKind.MachineReset, caller.Id, null, clock.GetUtcNow()),
            LifecycleNotice.RoomChanged(room, room.People));
    }
}
