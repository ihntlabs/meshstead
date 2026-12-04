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
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Meshstead.Web.Connections;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record McpToolView(string RemoteName, string ToolName, string Description, ToolEffect Effect);

public sealed record McpEnvEntryView(string Key, string? Value, bool IsSecret);

public sealed record McpServerView(
    string Slug,
    string Name,
    string Transport,
    string Url,
    bool Enabled,
    string AuthKind,
    string? AuthHeaderName,
    bool HasSecret,
    string? Command,
    IReadOnlyList<string> Args,
    IReadOnlyList<string> EnvKeys,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError,
    IReadOnlyList<McpToolView> Tools,
    IReadOnlyList<McpEnvEntryView> EnvEntries)
{
    public static McpServerView Of(McpServer s)
    {
        var entries = (s.PlainEnv ?? [])
            .Select(kv => new McpEnvEntryView(kv.Key, kv.Value, IsSecret: false))
            .Concat((s.EnvKeys ?? []).Select(k => new McpEnvEntryView(k, null, IsSecret: true)))
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .ToList();

        return new(
            s.Slug,
            s.Name,
            McpRules.ToWireTransportKind(s.Transport),
            s.Url,
            s.Enabled,
            McpRules.ToWireAuthKind(s.AuthKind),
            s.AuthHeaderName,
            s.SecretBlobId is not null,
            s.Command,
            s.Args ?? [],
            s.EnvKeys ?? [],
            s.LastSyncedAt,
            s.LastSyncError,
            [.. s.Tools.Select(t => new McpToolView(t.RemoteName, t.ToolName, t.Description, t.Effect))],
            entries);
    }
}

public sealed record McpServerInput(
    string? Name,
    string? Url = null,
    string? AuthKind = null,
    string? AuthHeaderName = null,
    string? Secret = null,
    bool Enabled = true,
    string? Transport = null,
    string? Command = null,
    List<string>? Args = null,
    Dictionary<string, string?>? Env = null,
    Dictionary<string, string>? PlainEnv = null);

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
        IMcpStdioClient stdioClient,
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
        if (!McpRules.TryParseTransportKind(input.Transport, out var transport))
            return (Refusals.BadRequest("Transport must be 'http' or 'stdio'."), null);

        var org = new OrgId(caller.OrgId);
        var existing = await store.FindBySlugAsync(org, normalizedSlug, ct);

        if (transport == McpTransportKind.Stdio)
            return await LoadStdioAsync(normalizedSlug, trimmedName, input, org, existing, store, stdioClient, key, clock, ct);

        if (!McpRules.TryNormalizeUrl(input.Url, out var uri, out var urlError))
            return (Refusals.BadRequest(urlError!), null);
        if (!McpRules.TryParseAuthKind(input.AuthKind, out var authKind))
            return (Refusals.BadRequest("AuthKind must be 'none', 'bearer', or 'header'."), null);

        string? headerName = null;
        if (authKind == McpAuthKind.Header && !McpRules.TryValidateHeaderName(input.AuthHeaderName, out headerName, out var hdrError))
            return (Refusals.BadRequest(hdrError!), null);

        if (!string.IsNullOrEmpty(input.Secret) && Encoding.UTF8.GetByteCount(input.Secret) > McpRules.MaxSecretBytes)
            return (Refusals.BadRequest($"Secret must be at most {McpRules.MaxSecretBytes} bytes."), null);

        var existingUrl = existing;
        string? discoverySecret = null;
        if (authKind != McpAuthKind.None)
        {
            if (!key.Present)
                return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);
            if (!string.IsNullOrEmpty(input.Secret))
            {
                discoverySecret = input.Secret;
            }
            else if (existingUrl is { Transport: McpTransportKind.Http, SecretBlobId: not null })
            {
                discoverySecret = await store.OpenSecretAsync(existingUrl, ct);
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

        if (await destinations.FindAsync(org, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } existingDest)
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
    public static async Task<(McpServerView, IStorageAction<InternalDestination>, IStorageAction<DestinationAudit>)> Put(
        McpServerInput input,
        [NotBody] Plan plan,
        IDocumentSession session,
        IMcpStdioClient stdioClient,
        CancellationToken ct)
    {
        plan.Prepared.Execute(session);
        if (plan.Prepared.Server.Transport == McpTransportKind.Stdio)
            await stdioClient.EvictAsync(new OrgId(plan.Prepared.Server.OrgId), plan.Prepared.Server.Slug, ct);
        return (
            McpServerView.Of(plan.Prepared.Server),
            plan.NewDestination is not null ? Storage.Insert(plan.NewDestination) : Storage.Nothing<InternalDestination>(),
            plan.DestinationAudit is not null ? Storage.Insert(plan.DestinationAudit) : Storage.Nothing<DestinationAudit>());
    }

    private static async Task<(ProblemDetails, Plan?)> LoadStdioAsync(
        string slug,
        string name,
        McpServerInput input,
        OrgId org,
        McpServer? existing,
        McpServerStore store,
        IMcpStdioClient stdioClient,
        SecretKey key,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!McpRules.TryValidateCommand(input.Command, out var command, out var cmdErr))
            return (Refusals.BadRequest(cmdErr!), null);
        if (!McpRules.TryValidateArgs(input.Args, out var args, out var argsErr))
            return (Refusals.BadRequest(argsErr!), null);

        if (!TryValidateEnvUpdates(input.Env, out var envUpdates, out var envErr))
            return (Refusals.BadRequest(envErr!), null);
        if (!TryValidatePlainEnv(input.PlainEnv, envUpdates, out var plainEnv, out var plainErr))
            return (Refusals.BadRequest(plainErr!), null);
        if (envUpdates.Count + plainEnv.Count > McpRules.MaxEnvVars)
            return (Refusals.BadRequest($"At most {McpRules.MaxEnvVars} environment variables are allowed."), null);

        if (envUpdates.Count > 0 && !key.Present)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

        IReadOnlyDictionary<string, string> resolvedEnv;
        try
        {
            resolvedEnv = await store.ResolveStdioEnvForCheckAsync(existing, envUpdates, ct);
        }
        catch (ArgumentException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }

        McpSyncResult syncResult;
        try
        {
            syncResult = await stdioClient.DiscoverToolsAsync(org, slug, command, args, resolvedEnv, ct, plainEnv);
        }
        catch (McpClientException ex)
        {
            return (Refusals.BadRequest($"Could not start or query MCP server: {ex.Message}"), null);
        }

        try
        {
            var prepared = await store.PrepareStdioUpsertAsync(
                org, slug, name, command, args, envUpdates, input.Enabled, syncResult.Tools, clock.GetUtcNow(), ct, plainEnv);
            return (WolverineContinue.NoProblems, new Plan(prepared, null, null));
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

    private static bool TryValidateEnvUpdates(
        IReadOnlyDictionary<string, string?>? raw,
        out Dictionary<string, string?> updates,
        out string? error)
    {
        updates = new Dictionary<string, string?>(StringComparer.Ordinal);
        error = null;
        if (raw is null) return true;
        if (raw.Count > McpRules.MaxEnvVars)
        {
            error = $"At most {McpRules.MaxEnvVars} environment variables are allowed.";
            return false;
        }
        foreach (var (rawKey, rawVal) in raw)
        {
            if (!McpRules.TryValidateEnvKey(rawKey, out var cleanKey, out var keyErr))
            {
                error = keyErr;
                return false;
            }
            if (rawVal is not null && (rawVal.Contains('\0', StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(rawVal) > McpRules.MaxEnvValueBytes))
            {
                error = $"Environment variable \"{cleanKey}\" is invalid or exceeds {McpRules.MaxEnvValueBytes} bytes.";
                return false;
            }
            if (!updates.TryAdd(cleanKey, rawVal))
            {
                error = $"Duplicate environment variable \"{cleanKey}\".";
                return false;
            }
        }
        return true;
    }

    private static bool TryValidatePlainEnv(
        IReadOnlyDictionary<string, string>? raw,
        IReadOnlyDictionary<string, string?> secretUpdates,
        out Dictionary<string, string> plain,
        out string? error)
    {
        plain = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;
        if (raw is null) return true;
        if (raw.Count > McpRules.MaxEnvVars)
        {
            error = $"At most {McpRules.MaxEnvVars} environment variables are allowed.";
            return false;
        }
        foreach (var (rawKey, rawVal) in raw)
        {
            if (!McpRules.TryValidateEnvKey(rawKey, out var cleanKey, out var keyErr))
            {
                error = keyErr;
                return false;
            }
            if (rawVal is null || rawVal.Contains('\0', StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(rawVal) > McpRules.MaxEnvValueBytes)
            {
                error = $"Environment variable \"{cleanKey}\" is invalid or exceeds {McpRules.MaxEnvValueBytes} bytes.";
                return false;
            }
            if (secretUpdates.ContainsKey(cleanKey) || !plain.TryAdd(cleanKey, rawVal))
            {
                error = $"Duplicate environment variable \"{cleanKey}\".";
                return false;
            }
        }
        return true;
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
        IMcpStdioClient stdioClient,
        InternalDestinations destinations,
        IDocumentStore docStore,
        TimeProvider clock,
        CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var server = await store.FindBySlugAsync(org, slug, ct);
        if (server is null) return (Refusals.NotFound(), null);

        if (server.Transport == McpTransportKind.Stdio)
        {
            if (string.IsNullOrWhiteSpace(server.Command))
                return (Refusals.BadRequest("Saved MCP stdio server command is missing."), null);
            IReadOnlyDictionary<string, string> env;
            try
            {
                env = await store.OpenEnvAsync(server, ct);
            }
            catch (InvalidOperationException ex)
            {
                return (Refusals.BadRequest(ex.Message), null);
            }

            try
            {
                var result = await stdioClient.DiscoverToolsAsync(org, server.Slug, server.Command, server.Args ?? [], env, ct, server.PlainEnv);
                var now = clock.GetUtcNow();
                server.Tools = [.. result.Tools];
                server.LastSyncedAt = now;
                server.LastSyncError = null;
                server.UpdatedAt = now;
                return (WolverineContinue.NoProblems, server);
            }
            catch (McpClientException ex)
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

        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var uri)
            || !Origin.TryParse(uri.GetLeftPart(UriPartial.Authority), out var origin))
            return (Refusals.BadRequest("Saved MCP server URL is invalid."), null);

        var listed = new List<ApprovedDestination>();
        if (await destinations.FindAsync(org, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } entry)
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
    public static async Task<(McpServerView, Store<McpServer>)> Post(
        [NotBody] McpServer server,
        IMcpStdioClient stdioClient,
        CancellationToken ct)
    {
        if (server.Transport == McpTransportKind.Stdio)
            await stdioClient.EvictAsync(new OrgId(server.OrgId), server.Slug, ct);
        return (McpServerView.Of(server), Storage.Store(server));
    }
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
    public static async Task<(McpServerView, Store<McpServer>)> Put(
        McpEnabledInput input,
        [NotBody] McpServer server,
        IMcpStdioClient stdioClient,
        TimeProvider clock,
        CancellationToken ct)
    {
        server.Enabled = input.Enabled!.Value;
        server.UpdatedAt = clock.GetUtcNow();
        if (server.Transport == McpTransportKind.Stdio)
            await stdioClient.EvictAsync(new OrgId(server.OrgId), server.Slug, ct);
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
    public static async Task Delete(
        [NotBody] McpServer server,
        IDocumentSession session,
        IMcpStdioClient stdioClient,
        ISandboxClient sandbox,
        CancellationToken ct)
    {
        session.Delete(server);
        if (server.SecretBlobId is { } blobId)
            session.Delete<SecretBlob>(blobId);
        if (server.Transport == McpTransportKind.Stdio)
        {
            await stdioClient.EvictAsync(new OrgId(server.OrgId), server.Slug, ct);
            try
            {
                await sandbox.DeleteWorkspaceAsync(WorkspaceKey.ForMcp(server.OrgId, server.Slug), ct);
            }
            catch (SandboxUnavailableException)
            {
                // Best-effort cleanup of the isolated sandbox microVM; deletion succeeds even if sandbox is down.
            }
        }
    }
}
