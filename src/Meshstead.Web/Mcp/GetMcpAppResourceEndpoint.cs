using System.Text;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Mcp;

/// <summary>
/// HTML bundle and host-validated security metadata returned by
/// <c>GET /api/threads/{threadId}/mcp-apps/{partId}/resource</c> for rendering a sandboxed MCP App iframe.
/// </summary>
public sealed record McpAppResourceResponse(
    string Html,
    string MimeType,
    McpAppCsp? Csp,
    bool ClipboardWrite,
    bool PrefersBorder,
    string ServerName,
    bool Untrusted);

public sealed record McpAppResourceScene(McpAppPartData PartData, string Html);

/// <summary>
/// Serves the snapshotted HTML resource for a visible <see cref="TurnPartKinds.McpApp"/> part strictly from
/// <see cref="IArtifactFileStore"/> (zero live MCP network calls on GET).
/// </summary>
public static class GetMcpAppResourceEndpoint
{
    public static async Task<(ProblemDetails, McpAppResourceScene?)> LoadAsync(
        Guid threadId,
        string partId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        IArtifactFileStore files,
        CancellationToken ct)
    {
        var (problem, thread, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(problem, WolverineContinue.NoProblems) || thread is null || room is null)
            return (problem, null);

        if (string.IsNullOrWhiteSpace(partId))
            return (Refusals.NotFound(), null);

        var eventTypeName = ((Marten.Events.EventGraph)session.DocumentStore.Options.Events)
            .EventMappingFor(typeof(TurnPartAdded)).EventTypeName;
        var events = await session.Events.QueryAllRawEvents()
            .Where(e => e.StreamId == threadId && e.EventTypeName == eventTypeName)
            .OrderBy(e => e.Version)
            .ToListAsync(ct);

        TurnPartAdded? matched = null;
        foreach (var e in events)
        {
            if (e.Data is TurnPartAdded { Kind: TurnPartKinds.McpApp, KindVersion: TurnPartKinds.McpAppVersion } part
                && string.Equals(part.PartId, partId, StringComparison.Ordinal))
            {
                matched = part;
                break;
            }
        }

        if (matched is null)
            return (Refusals.NotFound(), null);

        var partData = McpAppPartData.TryParse(matched.DataJson);
        if (partData is null || string.IsNullOrEmpty(partData.ArtifactId) || !ArtifactIds.IsValid(partData.ArtifactId))
            return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        if (!VisibilityPolicy.CanSee(new PersonId(caller.Id), RecordVisibility.From(matched.Scope), org))
            return (Refusals.NotFound(), null);

        var html = await ReadBoundedHtmlAsync(files, threadId, partData.ArtifactId, McpRules.MaxAppResourceBytes, ct);
        if (html is null)
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, new McpAppResourceScene(partData, html));
    }

    [WolverineGet("/api/threads/{threadId}/mcp-apps/{partId}/resource")]
    public static McpAppResourceResponse Get(
        [NotBody] Person caller,
        [NotBody] McpAppResourceScene scene,
        HttpContext http)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";

        var data = scene.PartData;
        return new McpAppResourceResponse(
            scene.Html,
            data.MimeType,
            data.Csp,
            data.ClipboardWrite && !data.Untrusted,
            data.PrefersBorder,
            data.ServerName,
            data.Untrusted);
    }

    private static async Task<string?> ReadBoundedHtmlAsync(
        IArtifactFileStore files,
        Guid threadId,
        string artifactId,
        int maxBytes,
        CancellationToken ct)
    {
        try
        {
            await using var stream = await files.OpenReadAsync(threadId, artifactId, ct);
            if (stream is null)
                return null;

            using var ms = new MemoryStream();
            var buffer = new byte[8_192];
            var total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    return null;
                ms.Write(buffer, 0, read);
            }

            if (total == 0)
                return null;

            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, total);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
