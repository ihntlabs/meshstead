using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Preview;

public sealed record OpenScreenRequest(string? Agent = null, bool ViewOnly = true);

public sealed record OpenScreenResponse(string Url, int Port, bool ViewOnly, string Agent);

public sealed record StopScreenResponse(bool Stopped, string Agent);

internal static class ScreenWorkspaceResolver
{
    public const int NoVncPort = 6080;

    public static async Task<(ProblemDetails, Guid RoomId, Workspace? Workspace, string? Agent)> ResolveAsync(
        Guid threadId,
        string? requestedAgent,
        Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var (gate, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems))
            return (gate, Guid.Empty, null, null);

        var agent = string.IsNullOrWhiteSpace(requestedAgent)
            ? room!.Agents.FirstOrDefault()
            : requestedAgent.Trim();
        if (string.IsNullOrWhiteSpace(agent))
            return (Refusals.NotFound(), room!.Id, null, null);

        Workspace? workspace;
        if (room!.Agents.Contains(agent, StringComparer.Ordinal))
        {
            workspace = room.Kind == RoomKind.Private
                ? Workspaces.TryOfPrivateRoom(room.People, [agent])
                : new Workspace(WorkspaceKey.ForRoom(room.Id, agent), Scope.Room(new RoomId(room.Id)));
        }
        else
        {
            workspace = await OpenPreviewEndpoint.TryResolveCardWorkspaceAsync(threadId, agent, caller.OrgId, session, ct);
        }
        if (workspace is null)
            return (Refusals.NotFound(), room.Id, null, null);

        var org = await snapshots.GetAsync(new OrgId(thread!.OrgId), ct);
        return Workspaces.ViewerMayRead(workspace, new PersonId(caller.Id), org)
            ? (WolverineContinue.NoProblems, room.Id, workspace, agent)
            : (Refusals.NotFound(), room.Id, null, null);
    }
}

public static class OpenScreenEndpoint
{
    public sealed record ResolvedScreen(Guid RoomId, Workspace Workspace, string Agent);

    public static async Task<(ProblemDetails, ResolvedScreen?)> LoadAsync(
        Guid threadId,
        OpenScreenRequest request,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        PreviewUrl previewUrl,
        ISandboxClient sandbox,
        CancellationToken ct)
    {
        if (!previewUrl.Configured)
        {
            return (new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Live preview is not configured on this server.",
            }, null);
        }

        var (problem, roomId, workspace, agent) = await ScreenWorkspaceResolver.ResolveAsync(
            threadId, request.Agent, caller, session, snapshots, ct);
        if (!ReferenceEquals(problem, WolverineContinue.NoProblems) || workspace is null || agent is null)
            return (problem, null);

        try
        {
            var run = await sandbox.RunAsync(
                workspace.Key,
                new RunRequest("/usr/local/bin/meshstead-screen ensure", null, 15, CommandSeconds: 15),
                ct);
            if (run.ExitCode != 0)
            {
                return (new ProblemDetails
                {
                    Status = StatusCodes.Status503ServiceUnavailable,
                    Title = "Could not start the agent desktop in this workspace.",
                    Detail = string.IsNullOrWhiteSpace(run.Stderr) ? null : run.Stderr.Trim(),
                }, null);
            }
        }
        catch (SandboxUnavailableException e)
        {
            return (WorkspacePanelAccess.Unavailable(e), null);
        }

        return (WolverineContinue.NoProblems, new ResolvedScreen(roomId, workspace, agent));
    }

    [WolverinePost("/api/threads/{threadId}/screen")]
    public static OpenScreenResponse Post(
        Guid threadId,
        OpenScreenRequest request,
        [NotBody] ResolvedScreen resolved,
        [NotBody] Person caller,
        PreviewUrl previewUrl,
        PreviewSessionStore sessions)
    {
        var ticket = sessions.IssueTicket(
            new PersonId(caller.Id),
            new OrgId(caller.OrgId),
            new RoomId(resolved.RoomId),
            threadId,
            resolved.Workspace,
            ScreenWorkspaceResolver.NoVncPort);
        var path = $"/vnc.html?autoconnect=1&resize=scale&view_only={(request.ViewOnly ? "1" : "0")}";
        var url = previewUrl.BuildEnterUri(ticket.Slug, ticket.Token, path);
        return new OpenScreenResponse(url, ScreenWorkspaceResolver.NoVncPort, request.ViewOnly, resolved.Agent);
    }
}

public static class StopScreenEndpoint
{
    public sealed record StoppedScreen(string Agent);

    public static async Task<(ProblemDetails, StoppedScreen?)> LoadAsync(
        Guid threadId,
        string? agent,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        ISandboxClient sandbox,
        CancellationToken ct)
    {
        var (problem, _, workspace, resolvedAgent) = await ScreenWorkspaceResolver.ResolveAsync(
            threadId, agent, caller, session, snapshots, ct);
        if (!ReferenceEquals(problem, WolverineContinue.NoProblems) || workspace is null || resolvedAgent is null)
            return (problem, null);

        try
        {
            await sandbox.RunAsync(
                workspace.Key,
                new RunRequest("/usr/local/bin/meshstead-screen stop", null, 10, CommandSeconds: 10),
                ct);
        }
        catch (SandboxUnavailableException e)
        {
            return (WorkspacePanelAccess.Unavailable(e), null);
        }

        return (WolverineContinue.NoProblems, new StoppedScreen(resolvedAgent));
    }

    [WolverineDelete("/api/threads/{threadId}/screen")]
    public static StopScreenResponse Delete(Guid threadId, [NotBody] StoppedScreen stopped) =>
        new(true, stopped.Agent);
}
