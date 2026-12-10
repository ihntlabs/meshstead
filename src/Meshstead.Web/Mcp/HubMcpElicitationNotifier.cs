using Marten;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Mcp;

/// <summary>
/// Direct SignalR broadcaster for interactive MCP elicitations, bypassing Wolverine's outbox so
/// waiting tool calls do not deadlock and sensitive user responses are never persisted.
/// </summary>
public sealed class HubMcpElicitationNotifier(
    IDocumentStore store,
    IServiceScopeFactory scopes,
    ConnectionRegistry registry,
    IHubContext<ChatHub> hub) : IMcpElicitationNotifier
{
    public Task NotifyRequestedAsync(McpElicitationRequestInfo request, CancellationToken ct) =>
        BroadcastAsync(request, "mcpElicitationRequested", ct);

    public Task NotifyUpdatedAsync(McpElicitationRequestInfo request, CancellationToken ct) =>
        BroadcastAsync(request, "mcpElicitationUpdated", ct);

    private async Task BroadcastAsync(McpElicitationRequestInfo req, string method, CancellationToken ct)
    {
        var joined = registry.InThread(req.ThreadId);
        if (joined.Count == 0) return;

        await using var diScope = scopes.CreateAsyncScope();
        var snapshots = diScope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
        var org = await snapshots.GetAsync(new OrgId(req.OrgId), ct);
        await using var session = store.QuerySession();
        var targetName = (await session.LoadAsync<Person>(req.TargetPersonId, ct))?.DisplayName ?? "Someone";
        var roomId = new RoomId(req.RoomId);

        foreach (var (connection, person) in joined)
        {
            if (!ApprovalAuthority.CanSeeElicitation(person, req, roomId, org))
                continue;
            var (canAccept, canDecline) = ApprovalAuthority.ForElicitation(person, req, roomId, org);
            var view = McpElicitationView.Of(req, targetName, canAccept, canDecline);
            await hub.Clients.Client(connection).SendAsync(method, view, ct);
        }
    }
}
