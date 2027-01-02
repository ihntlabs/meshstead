using Marten;
using Meshstead.Artifacts;
using Meshstead.Boards;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Preview;

public sealed record PreviewConfigView(bool Enabled, bool Wildcard);

public sealed record OpenPreviewRequest(string? Reference, string? Agent, int Port, string? Path);

public sealed record OpenPreviewResponse(string Url, int Port, string Path);

public static class GetPreviewConfigEndpoint
{
    [WolverineGet("/api/preview/config")]
    public static PreviewConfigView Get(PreviewUrl previewUrl) =>
        new(previewUrl.Configured, previewUrl.IsWildcard);
}

public static class ListWorkspacePortsEndpoint
{
    public static async Task<(ProblemDetails, ListeningPorts?)> LoadAsync(Guid threadId, string reference,
        [NotBody] Person caller, IQuerySession session, CheckpointStore checkpoints, IOrgSnapshotSource snapshots,
        ISandboxClient sandbox, ILoggerFactory logs, CancellationToken ct)
    {
        var (gate, thread, _) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems)) return (gate, null);
        var (refusal, checkpoint) = await WorkspacePanelAccess.CheckAsync(thread!, reference, caller, session, checkpoints, snapshots,
            logs.CreateLogger("Meshstead.Web.Chat.WorkspacePanel"), ct);
        if (!ReferenceEquals(refusal, WolverineContinue.NoProblems)) return (refusal, null);
        try
        {
            return (WolverineContinue.NoProblems, await sandbox.ListPortsAsync(checkpoint!.Workspace, ct));
        }
        catch (SandboxUnavailableException e)
        {
            return (WorkspacePanelAccess.Unavailable(e), null);
        }
    }

    [WolverineGet("/api/threads/{threadId}/workspaces/{reference}/ports")]
    public static ListeningPorts Get(Guid threadId, [NotBody] ListeningPorts ports) => ports;
}

public static class ListThreadPreviewsEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(Guid threadId, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    [WolverineGet("/api/threads/{threadId}/previews")]
    public static async Task<IReadOnlyList<TurnPartView>> Get(Guid threadId, [NotBody] ConversationThread thread, [NotBody] Person caller,
        IQuerySession session, IOrgSnapshotSource snapshots, CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var person = new PersonId(caller.Id);
        var eventTypeName = ((Marten.Events.EventGraph)session.DocumentStore.Options.Events).EventMappingFor(typeof(TurnPartAdded)).EventTypeName;
        var events = await session.Events.QueryAllRawEvents()
            .Where(e => e.StreamId == threadId && e.EventTypeName == eventTypeName)
            .OrderBy(e => e.Version)
            .ToListAsync(ct);
        var views = new List<TurnPartView>();
        foreach (var e in events)
        {
            if (e.Data is TurnPartAdded { Kind: TurnPartKinds.Preview, KindVersion: TurnPartKinds.PreviewVersion } part
                && !thread.RetiredTurns.Contains(part.TurnId)
                && PreviewPartData.TryParse(part.DataJson) is not null
                && VisibilityPolicy.CanSee(person, RecordVisibility.From(part.Scope), org))
            {
                views.Add(TurnPartView.From(threadId, part, e.Version));
            }
        }
        return views;
    }
}

public static class OpenPreviewEndpoint
{
    public sealed record ResolvedPreview(Guid RoomId, Workspace Workspace);

    public static async Task<(ProblemDetails, ResolvedPreview?)> LoadAsync(Guid threadId, OpenPreviewRequest request,
        [NotBody] Person caller, IQuerySession session, CheckpointStore checkpoints, IOrgSnapshotSource snapshots,
        PreviewUrl previewUrl, ILoggerFactory logs, CancellationToken ct)
    {
        var (gate, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems)) return (gate, null);
        if (!previewUrl.Configured)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = "Live preview is not configured on this server." }, null);
        if (!PreviewPort.IsAllowed(request.Port))
            return (Refusals.BadRequest("Port must be between 1 and 65535 (not 3128)."), null);
        if (!PreviewPartData.TryNormalizePath(request.Path, out _))
            return (Refusals.BadRequest("Preview path must start with '/' and not '/_meshstead'."), null);

        if (!string.IsNullOrWhiteSpace(request.Reference))
        {
            var (refusal, checkpoint) = await WorkspacePanelAccess.CheckAsync(thread!, request.Reference, caller, session, checkpoints, snapshots,
                logs.CreateLogger("Meshstead.Web.Chat.WorkspacePanel"), ct);
            if (!ReferenceEquals(refusal, WolverineContinue.NoProblems)) return (refusal, null);
            if (!Scope.TryParse(checkpoint!.Scope, out var ckScope)) return (Refusals.NotFound(), null);
            return (WolverineContinue.NoProblems, new ResolvedPreview(room!.Id, new Workspace(checkpoint.Workspace, ckScope)));
        }

        var agent = request.Agent?.Trim();
        if (string.IsNullOrWhiteSpace(agent))
            return (Refusals.NotFound(), null);

        Workspace? workspace;
        if (room!.Agents.Contains(agent, StringComparer.Ordinal))
        {
            workspace = room.Kind == RoomKind.Private
                ? Workspaces.TryOfPrivateRoom(room.People, [agent])
                : new Workspace(WorkspaceKey.ForRoom(room.Id), Scope.Room(new RoomId(room.Id)));
        }
        else
        {
            workspace = await TryResolveCardWorkspaceAsync(threadId, agent, caller.OrgId, session, ct);
        }
        if (workspace is null) return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(thread!.OrgId), ct);
        return Workspaces.ViewerMayRead(workspace, new PersonId(caller.Id), org)
            ? (WolverineContinue.NoProblems, new ResolvedPreview(room.Id, workspace))
            : (Refusals.NotFound(), null);
    }

    internal static async Task<Workspace?> TryResolveCardWorkspaceAsync(
        Guid threadId,
        string agent,
        Guid orgId,
        IQuerySession session,
        CancellationToken ct)
    {
        var card = await session.Query<WorkCard>()
            .FirstOrDefaultAsync(c => c.LinkedThreadId == threadId && c.OrgId == orgId, ct);
        if (card is null || !WorkspaceKey.IsValid(card.WorkspaceKey))
            return null;
        if (!WorkspaceKey.IsSharedRoom(card.WorkspaceKey)
            && !string.Equals(WorkspaceKey.AgentOf(card.WorkspaceKey), agent, StringComparison.Ordinal))
            return null;
        if (WorkspaceKey.RoomOf(card.WorkspaceKey) is { } roomId)
            return new Workspace(card.WorkspaceKey!, Scope.Room(new RoomId(roomId)));
        if (WorkspaceKey.PersonOf(card.WorkspaceKey) is { } personId)
            return new Workspace(card.WorkspaceKey!, Scope.Person(new PersonId(personId)));
        return null;
    }

    [WolverinePost("/api/threads/{threadId}/preview")]
    public static OpenPreviewResponse Post(Guid threadId, OpenPreviewRequest request, [NotBody] ResolvedPreview resolved,
        [NotBody] Person caller, PreviewUrl previewUrl, PreviewSessionStore sessions)
    {
        PreviewPartData.TryNormalizePath(request.Path, out var normalizedPath);
        var ticket = sessions.IssueTicket(
            new PersonId(caller.Id),
            new OrgId(caller.OrgId),
            new RoomId(resolved.RoomId),
            threadId,
            resolved.Workspace,
            request.Port);
        var url = previewUrl.BuildEnterUri(ticket.Slug, ticket.Token, normalizedPath);
        return new OpenPreviewResponse(url, request.Port, normalizedPath);
    }
}
