using System.Net;
using System.Net.Sockets;
using System.Text;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Meshstead.Web.Connections;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record McpToolView(string RemoteName, string ToolName, string Description, ToolEffect Effect);

public sealed record McpServerView(
    string Slug,
    string Name,
    string Url,
    bool Enabled,
    string AuthKind,
    string? AuthHeaderName,
    bool HasSecret,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError,
    IReadOnlyList<McpToolView> Tools)
{
    public static McpServerView Of(McpServer s) => new(
        s.Slug,
        s.Name,
        s.Url,
        s.Enabled,
        McpRules.ToWireAuthKind(s.AuthKind),
        s.AuthHeaderName,
        s.SecretBlobId is not null,
        s.LastSyncedAt,
        s.LastSyncError,
        [.. s.Tools.Select(t => new McpToolView(t.RemoteName, t.ToolName, t.Description, t.Effect))]);
}

public sealed record McpServerInput(
    string? Name,
    string? Url,
    string? AuthKind = null,
    string? AuthHeaderName = null,
    string? Secret = null,
    bool Enabled = true);

public sealed record McpEnabledInput(bool? Enabled);

public static class AdminListMcpEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/mcp")]
    public static async Task<IReadOnlyList<McpServerView>> Get(
        [NotBody] Person caller,
        McpServerStore store,
        CancellationToken ct) =>
        (await store.ListAsync(new OrgId(caller.OrgId), ct))
        .Select(McpServerView.Of)
        .ToList();
}

public static class AdminPutMcpEndpoint
{
    public sealed record Plan(
        McpServerStore.PreparedUpsert Prepared,
        InternalDestination? NewDestination,
        DestinationAudit? DestinationAudit);

    public static async Task<(ProblemDetails, Plan?)> LoadAsync(
        string slug,
        McpServerInput input,
        [NotBody] Person caller,
        McpServerStore store,
        IMcpClient mcpClient,
        SecretKey key,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!McpRules.TryNormalizeSlug(slug, out var normalizedSlug, out var slugError))
            return (Refusals.BadRequest(slugError!), null);
        if (input is null || string.IsNullOrWhiteSpace(input.Name))
            return (Refusals.BadRequest("Enter a display name for this MCP server."), null);
        var trimmedName = input.Name.Trim();
        if (trimmedName.Length > McpRules.MaxNameLength)
            return (Refusals.BadRequest($"Name must be at most {McpRules.MaxNameLength} characters."), null);

        if (!McpRules.TryNormalizeUrl(input.Url, out var uri, out var urlError))
            return (Refusals.BadRequest(urlError!), null);
        if (!McpRules.TryParseAuthKind(input.AuthKind, out var authKind))
            return (Refusals.BadRequest("AuthKind must be 'none', 'bearer', or 'header'."), null);

        string? headerName = null;
        if (authKind == McpAuthKind.Header && !McpRules.TryValidateHeaderName(input.AuthHeaderName, out headerName, out var hdrError))
            return (Refusals.BadRequest(hdrError!), null);

        if (!string.IsNullOrEmpty(input.Secret) && Encoding.UTF8.GetByteCount(input.Secret) > McpRules.MaxSecretBytes)
            return (Refusals.BadRequest($"Secret must be at most {McpRules.MaxSecretBytes} bytes."), null);

        var org = new OrgId(caller.OrgId);
        var existing = await store.FindBySlugAsync(org, normalizedSlug, ct);

        string? discoverySecret = null;
        if (authKind != McpAuthKind.None)
        {
            if (!key.Present)
                return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);
            if (!string.IsNullOrEmpty(input.Secret))
            {
                discoverySecret = input.Secret;
            }
            else if (existing is not null && existing.SecretBlobId is not null)
            {
                discoverySecret = await store.OpenSecretAsync(existing, ct);
                if (discoverySecret is null)
                    return (Refusals.BadRequest("The existing auth secret could not be read; enter a new token."), null);
            }
            else
            {
                return (Refusals.BadRequest("Enter a token or secret for the selected authentication type."), null);
            }
        }

        if (!Origin.TryParse(uri.GetLeftPart(UriPartial.Authority), out var origin))
            return (Refusals.BadRequest("Enter a valid http or https URL."), null);

        var listed = new List<ApprovedDestination>();
        InternalDestination? newDest = null;
        DestinationAudit? audit = null;

        if (await destinations.FindAsync(org, origin.Host, origin.Port, ct) is { } existingDest)
        {
            listed.Add(ApprovedDestination.Of(existingDest));
        }
        else
        {
            var addresses = await ResolveAddressesAsync(resolver, origin.Host, ct);
            switch (Reach.Classify(origin.IsHttps, addresses, floor))
            {
                case ReachVerdict.Public:
                    break;
                case ReachVerdict.Refused refused:
                    return (Refusals.BadRequest(Reach.Says(refused.Why, origin.Host, origin.Port)), null);
                case ReachVerdict.Internal internalReach:
                    var now = clock.GetUtcNow();
                    newDest = InternalDestination.Of(caller.OrgId, origin.Host, origin.Port, internalReach, caller.Id, now);
                    audit = DestinationAudit.Of(caller.OrgId, DestinationAuditKind.Allowed, caller.Id, newDest.Host, newDest.Port, now);
                    listed.Add(ApprovedDestination.Of(newDest));
                    break;
            }
        }

        McpSyncResult syncResult;
        try
        {
            syncResult = await mcpClient.DiscoverToolsAsync(
                normalizedSlug, trimmedName, uri, authKind, headerName, discoverySecret, listed, ct);
        }
        catch (Exception ex) when (ex is McpClientException or HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (Refusals.BadRequest($"Could not connect to MCP server: {ex.Message}"), null);
        }

        try
        {
            var prepared = await store.PrepareUpsertAsync(
                org, normalizedSlug, trimmedName, uri.ToString(), authKind, headerName,
                input.Secret, input.Enabled, syncResult.Tools, clock.GetUtcNow(), ct);
            return (WolverineContinue.NoProblems, new Plan(prepared, newDest, audit));
        }
        catch (ArgumentException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
        catch (InvalidOperationException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/mcp/{slug}")]
    public static (McpServerView, IStorageAction<InternalDestination>, IStorageAction<DestinationAudit>) Put(
        McpServerInput input,
        [NotBody] Plan plan,
        IDocumentSession session)
    {
        plan.Prepared.Execute(session);
        return (
            McpServerView.Of(plan.Prepared.Server),
            plan.NewDestination is not null ? Storage.Insert(plan.NewDestination) : Storage.Nothing<InternalDestination>(),
            plan.DestinationAudit is not null ? Storage.Insert(plan.DestinationAudit) : Storage.Nothing<DestinationAudit>());
    }

    private static async Task<IPAddress[]> ResolveAddressesAsync(IHostResolver resolver, string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return [literal];
        try { return await resolver.ResolveAsync(host, ct); }
        catch (SocketException) { return []; }
    }
}

public static class AdminSyncMcpEndpoint
{
    public static async Task<(ProblemDetails, McpServer?)> LoadAsync(
        string slug,
        [NotBody] Person caller,
        McpServerStore store,
        IMcpClient mcpClient,
        InternalDestinations destinations,
        IDocumentStore docStore,
        TimeProvider clock,
        CancellationToken ct)
    {
        var server = await store.FindBySlugAsync(new OrgId(caller.OrgId), slug, ct);
        if (server is null) return (Refusals.NotFound(), null);

        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var uri)
            || !Origin.TryParse(uri.GetLeftPart(UriPartial.Authority), out var origin))
            return (Refusals.BadRequest("Saved MCP server URL is invalid."), null);

        var listed = new List<ApprovedDestination>();
        if (await destinations.FindAsync(new OrgId(caller.OrgId), origin.Host, origin.Port, ct) is { } entry)
            listed.Add(ApprovedDestination.Of(entry));

        string? secret = null;
        if (server.AuthKind != McpAuthKind.None)
        {
            secret = await store.OpenSecretAsync(server, ct);
            if (secret is null)
                return (Refusals.BadRequest("The saved auth secret could not be opened; edit the server and re-enter it."), null);
        }

        try
        {
            var result = await mcpClient.DiscoverToolsAsync(
                server.Slug, server.Name, uri, server.AuthKind, server.AuthHeaderName, secret, listed, ct);
            var now = clock.GetUtcNow();
            server.Tools = [.. result.Tools];
            server.LastSyncedAt = now;
            server.LastSyncError = null;
            server.UpdatedAt = now;
            return (WolverineContinue.NoProblems, server);
        }
        catch (Exception ex) when (ex is McpClientException or HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            var err = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            server.LastSyncError = err;
            server.UpdatedAt = clock.GetUtcNow();
            await using var errSession = docStore.LightweightSession();
            errSession.Store(server);
            await errSession.SaveChangesAsync(ct);
            return (Refusals.BadRequest($"Could not sync MCP server: {err}"), null);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/mcp/{slug}/sync")]
    public static (McpServerView, Store<McpServer>) Post([NotBody] McpServer server) =>
        (McpServerView.Of(server), Storage.Store(server));
}

public static class AdminToggleMcpEndpoint
{
    public static async Task<(ProblemDetails, McpServer?)> LoadAsync(
        string slug,
        McpEnabledInput input,
        [NotBody] Person caller,
        McpServerStore store,
        CancellationToken ct)
    {
        if (input?.Enabled is null)
            return (Refusals.BadRequest("Say whether the MCP server is enabled."), null);
        var server = await store.FindBySlugAsync(new OrgId(caller.OrgId), slug, ct);
        return server is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, server);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/mcp/{slug}/enabled")]
    public static (McpServerView, Store<McpServer>) Put(
        McpEnabledInput input,
        [NotBody] McpServer server,
        TimeProvider clock)
    {
        server.Enabled = input.Enabled!.Value;
        server.UpdatedAt = clock.GetUtcNow();
        return (McpServerView.Of(server), Storage.Store(server));
    }
}

public static class AdminDeleteMcpEndpoint
{
    public static async Task<(ProblemDetails, McpServer?)> LoadAsync(
        string slug,
        [NotBody] Person caller,
        McpServerStore store,
        CancellationToken ct)
    {
        var server = await store.FindBySlugAsync(new OrgId(caller.OrgId), slug, ct);
        return server is null ? (Refusals.NotFound(), null) : (WolverineContinue.NoProblems, server);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/mcp/{slug}"), EmptyResponse]
    public static void Delete([NotBody] McpServer server, IDocumentSession session)
    {
        session.Delete(server);
        if (server.SecretBlobId is { } blobId)
            session.Delete<SecretBlob>(blobId);
    }
}
