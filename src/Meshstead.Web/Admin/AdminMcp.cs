using System.Net;
using System.Net.Sockets;
using System.Text;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Meshstead.Web.Connections;
using Meshstead.Web.OAuth;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record McpToolView(
    string RemoteName,
    string ToolName,
    string Description,
    ToolEffect Effect,
    bool Enabled,
    bool ReadOnlyHint = false,
    bool DestructiveHint = false,
    string? UiResourceUri = null,
    bool ModelVisible = true,
    bool AppVisible = false,
    bool DowngradedFromDestructive = false);

public sealed record McpServerHealthView(
    string Status,
    int ConsecutiveTrips,
    int RecentFailures,
    DateTimeOffset? NextRetryAt,
    string? LastError,
    DateTimeOffset? LastSuccessAt)
{
    public static McpServerHealthView From(McpServerHealth h) => new(
        h.Status switch
        {
            McpHealthStatus.Healthy => "healthy",
            McpHealthStatus.Degraded => "degraded",
            McpHealthStatus.Open => "open",
            McpHealthStatus.HalfOpen => "half_open",
            _ => "healthy",
        },
        h.ConsecutiveTrips,
        h.RecentFailures,
        h.NextRetryAt,
        h.LastError,
        h.LastSuccessAt);
}

public sealed record McpEnvEntryView(string Key, string? Value, bool IsSecret);

public sealed record McpOAuthConfigView(
    string? Issuer,
    string? ClientId,
    string? Scopes,
    bool HasClientSecret,
    bool DynamicallyRegistered)
{
    public static McpOAuthConfigView? Of(McpServer s) =>
        s.AuthKind == McpAuthKind.OAuth && s.OAuth is { } o
            ? new McpOAuthConfigView(o.AuthorizationServerIssuer, o.ClientId, o.Scopes, o.HasClientSecret, o.DynamicallyRegistered)
            : null;
}

public sealed record McpServerView(
    string Slug,
    string Name,
    string Transport,
    string Url,
    bool Enabled,
    string Trust,
    string AuthKind,
    string? AuthHeaderName,
    bool HasSecret,
    string? Command,
    IReadOnlyList<string> Args,
    IReadOnlyList<string> EnvKeys,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError,
    IReadOnlyList<McpToolView> Tools,
    IReadOnlyList<McpEnvEntryView> EnvEntries,
    McpServerHealthView Health,
    McpOAuthConfigView? OAuth = null)
{
    public static McpServerView Of(McpServer s, McpServerHealth? health = null)
    {
        var entries = (s.PlainEnv ?? [])
            .Select(kv => new McpEnvEntryView(kv.Key, kv.Value, IsSecret: false))
            .Concat((s.EnvKeys ?? []).Select(k => new McpEnvEntryView(k, null, IsSecret: true)))
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .ToList();
        var disabled = (s.DisabledTools ?? []).ToHashSet(StringComparer.Ordinal);

        return new(
            s.Slug,
            s.Name,
            McpRules.ToWireTransportKind(s.Transport),
            s.Url,
            s.Enabled,
            McpRules.ToWireTrustLevel(s.Trust),
            McpRules.ToWireAuthKind(s.AuthKind),
            s.AuthHeaderName,
            s.SecretBlobId is not null,
            s.Command,
            s.Args ?? [],
            s.EnvKeys ?? [],
            s.LastSyncedAt,
            s.LastSyncError,
            [.. (s.Tools ?? []).Select(t => new McpToolView(
                t.RemoteName,
                t.ToolName,
                t.Description,
                McpRules.EffectiveToolEffect(s, t),
                !disabled.Contains(t.RemoteName),
                t.ReadOnlyHint,
                t.DestructiveHint,
                t.UiResourceUri,
                t.ModelVisible,
                t.AppVisible,
                McpRules.IsDowngradedDestructive(s, t)))],
            entries,
            McpServerHealthView.From(health ?? McpServerHealth.Healthy),
            McpOAuthConfigView.Of(s));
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
    Dictionary<string, string>? PlainEnv = null,
    string? Trust = null,
    string? OAuthClientId = null,
    string? OAuthScopes = null);

public sealed record McpEnabledInput(bool? Enabled);

public sealed record McpToolToggleInput(string? RemoteName = null, bool? Enabled = null, bool All = false);

public static class AdminListMcpEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/mcp")]
    public static async Task<IReadOnlyList<McpServerView>> Get(
        [NotBody] Person caller,
        McpServerStore store,
        IMcpHealthTracker health,
        CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        return (await store.ListAsync(org, ct))
            .Select(s => McpServerView.Of(s, health.GetServerHealth(org, s.Slug)))
            .ToList();
    }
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
        IMcpOAuthClient oauthClient,
        SecretKey key,
        PublicUrl publicUrl,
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

        McpTrustLevel? trust = null;
        if (input.Trust is not null)
        {
            if (!McpRules.TryParseTrustLevel(input.Trust, out var parsedTrust))
                return (Refusals.BadRequest("Trust must be 'trusted' or 'untrusted'."), null);
            trust = parsedTrust;
        }

        if (!McpRules.TryParseAuthKind(input.AuthKind, out var authKind))
            return (Refusals.BadRequest("AuthKind must be 'none', 'bearer', 'header', or 'oauth'."), null);
        if (transport == McpTransportKind.Stdio && authKind == McpAuthKind.OAuth)
            return (Refusals.BadRequest("OAuth 2.1 authentication is only supported for remote HTTP MCP servers."), null);

        var org = new OrgId(caller.OrgId);
        var existing = await store.FindBySlugAsync(org, normalizedSlug, ct);
        if (existing is null && trust is null)
            return (Refusals.BadRequest("Select a trust level ('trusted' or 'untrusted') when adding an MCP server."), null);

        if (transport == McpTransportKind.Stdio)
            return await LoadStdioAsync(normalizedSlug, trimmedName, input, org, existing, trust, store, stdioClient, key, clock, ct);

        if (!McpRules.TryNormalizeUrl(input.Url, out var uri, out var urlError))
            return (Refusals.BadRequest(urlError!), null);

        string? headerName = null;
        if (authKind == McpAuthKind.Header && !McpRules.TryValidateHeaderName(input.AuthHeaderName, out headerName, out var hdrError))
            return (Refusals.BadRequest(hdrError!), null);

        if (!string.IsNullOrEmpty(input.Secret) && Encoding.UTF8.GetByteCount(input.Secret) > McpRules.MaxSecretBytes)
            return (Refusals.BadRequest($"Secret must be at most {McpRules.MaxSecretBytes} bytes."), null);

        if (authKind != McpAuthKind.None && !key.Present)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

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

        if (authKind == McpAuthKind.OAuth)
        {
            return await LoadOAuthHttpAsync(
                org, normalizedSlug, trimmedName, uri, input, existing, trust,
                listed, newDest, audit, store, oauthClient, destinations, publicUrl, clock, ct);
        }

        string? discoverySecret = null;
        if (authKind != McpAuthKind.None)
        {
            if (!string.IsNullOrEmpty(input.Secret))
            {
                discoverySecret = input.Secret;
            }
            else if (existing is { Transport: McpTransportKind.Http, SecretBlobId: not null } && existing.AuthKind != McpAuthKind.OAuth)
            {
                if (!string.Equals(
                    Meshstead.Providers.ProviderPresets.NormalizeUrlForCompare(existing.Url),
                    Meshstead.Providers.ProviderPresets.NormalizeUrlForCompare(uri.ToString()),
                    StringComparison.Ordinal))
                {
                    return (Refusals.BadRequest("Cannot reuse a stored MCP auth secret when the server URL has changed. Re-enter the token."), null);
                }
                discoverySecret = await store.OpenSecretAsync(existing, ct);
                if (discoverySecret is null)
                    return (Refusals.BadRequest("The existing auth secret could not be read; enter a new token."), null);
            }
            else
            {
                return (Refusals.BadRequest("Enter a token or secret for the selected authentication type."), null);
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
                input.Secret, input.Enabled, syncResult.Tools, clock.GetUtcNow(), ct, trust);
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

    private static async Task<(ProblemDetails, Plan?)> LoadOAuthHttpAsync(
        OrgId org,
        string normalizedSlug,
        string trimmedName,
        Uri uri,
        McpServerInput input,
        McpServer? existing,
        McpTrustLevel? trust,
        IReadOnlyList<ApprovedDestination> mcpDestinations,
        InternalDestination? newDest,
        DestinationAudit? audit,
        McpServerStore store,
        IMcpOAuthClient oauthClient,
        InternalDestinations destinations,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        McpOAuthDiscoveryResult discovered;
        try
        {
            discovered = await oauthClient.DiscoverAsync(uri, mcpDestinations, ct);
        }
        catch (McpOAuthDiscoveryException ex)
        {
            return (Refusals.BadRequest($"OAuth 2.1 discovery failed: {ex.Message}"), null);
        }

        var callbackUri = new Uri(publicUrl.Value, McpOAuthCallbackEndpoint.CallbackPath);
        var callbackStr = callbackUri.ToString();
        var manualClientId = string.IsNullOrWhiteSpace(input.OAuthClientId) ? null : input.OAuthClientId.Trim();
        var manualScopes = string.IsNullOrWhiteSpace(input.OAuthScopes) ? null : input.OAuthScopes.Trim();

        string? clientId = manualClientId;
        string? clientSecret = string.IsNullOrEmpty(input.Secret) ? null : input.Secret;
        var dynamicallyRegistered = false;

        if (clientId is null
            && existing?.OAuth is { ClientId: { } prevClientId } prev
            && string.Equals(prev.AuthorizationServerIssuer, discovered.AuthorizationServerIssuer, StringComparison.Ordinal)
            && string.Equals(prev.RegisteredCallbackUrl, callbackStr, StringComparison.Ordinal))
        {
            clientId = prevClientId;
            dynamicallyRegistered = prev.DynamicallyRegistered;
        }
        else if (clientId is null && !string.IsNullOrWhiteSpace(discovered.RegistrationEndpoint))
        {
            if (!Uri.TryCreate(discovered.RegistrationEndpoint, UriKind.Absolute, out var regUri))
                return (Refusals.BadRequest("Discovered OAuth registration_endpoint is invalid."), null);

            IReadOnlyList<ApprovedDestination> regDests = [];
            if (await destinations.FindAsync(org, regUri.Host, regUri.Port, ct) is { Addresses.Count: > 0 } regDest)
                regDests = [ApprovedDestination.Of(regDest)];

            try
            {
                var reg = await oauthClient.RegisterClientAsync(regUri, callbackUri, regDests, ct);
                clientId = reg.ClientId;
                if (clientSecret is null && !string.IsNullOrEmpty(reg.ClientSecret))
                    clientSecret = reg.ClientSecret;
                dynamicallyRegistered = true;
            }
            catch (McpOAuthDiscoveryException ex)
            {
                return (Refusals.BadRequest($"OAuth 2.1 Dynamic Client Registration failed: {ex.Message}"), null);
            }
        }

        var oauthConfig = new McpOAuthConfig
        {
            ResourceMetadataUrl = discovered.ResourceMetadataUrl,
            AuthorizationServerIssuer = discovered.AuthorizationServerIssuer,
            AuthorizationEndpoint = discovered.AuthorizationEndpoint,
            TokenEndpoint = discovered.TokenEndpoint,
            RegistrationEndpoint = discovered.RegistrationEndpoint,
            RevocationEndpoint = discovered.RevocationEndpoint,
            ClientId = clientId,
            Scopes = manualScopes ?? discovered.DefaultScopes,
            DynamicallyRegistered = dynamicallyRegistered,
            RegisteredCallbackUrl = callbackStr,
            MetadataDiscoveredAt = clock.GetUtcNow(),
        };

        var preservedTools = existing is not null && string.Equals(existing.Url, uri.ToString(), StringComparison.Ordinal)
            ? existing.Tools
            : [];

        try
        {
            var prepared = await store.PrepareOAuthUpsertAsync(
                org, normalizedSlug, trimmedName, uri.ToString(), oauthConfig, clientSecret,
                input.Enabled, preservedTools, clock.GetUtcNow(), ct, trust);
            return (WolverineContinue.NoProblems, new Plan(prepared, newDest, audit));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/mcp/{slug}")]
    public static async Task<(McpServerView, IStorageAction<InternalDestination>, IStorageAction<DestinationAudit>, OutgoingMessages)> Put(
        McpServerInput input,
        [NotBody] Plan plan,
        IDocumentSession session,
        IMcpStdioClient stdioClient,
        IMcpHealthTracker health,
        McpServerStore serverStore,
        McpOAuthTokenStore tokenStore,
        OAuthRevocationStore revocations,
        TimeProvider clock,
        CancellationToken ct)
    {
        var org = new OrgId(plan.Prepared.Server.OrgId);
        var outgoing = new OutgoingMessages();
        if (plan.Prepared.InvalidateUserTokens)
        {
            if (plan.Prepared.Existing is { } previousServer)
            {
                var revMsgs = await McpServerDeletion.StageTokenRevocationsAndDeleteAsync(
                    session, tokenStore, serverStore, revocations, previousServer, clock.GetUtcNow(), ct);
                foreach (var msg in revMsgs)
                    outgoing.Add(msg);
            }
            else
            {
                await tokenStore.StageDeleteForServerAsync(session, org, plan.Prepared.Server.Id, ct);
            }
        }

        plan.Prepared.Execute(session);
        health.ResetServer(org, plan.Prepared.Server.Slug);
        if (plan.Prepared.Server.Transport == McpTransportKind.Stdio)
            await stdioClient.EvictAsync(org, plan.Prepared.Server.Slug, ct);
        return (
            McpServerView.Of(plan.Prepared.Server, health.GetServerHealth(org, plan.Prepared.Server.Slug)),
            plan.NewDestination is not null ? Storage.Insert(plan.NewDestination) : Storage.Nothing<InternalDestination>(),
            plan.DestinationAudit is not null ? Storage.Insert(plan.DestinationAudit) : Storage.Nothing<DestinationAudit>(),
            outgoing);
    }

    private static async Task<(ProblemDetails, Plan?)> LoadStdioAsync(
        string slug,
        string name,
        McpServerInput input,
        OrgId org,
        McpServer? existing,
        McpTrustLevel? trust,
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
                org, slug, name, command, args, envUpdates, input.Enabled, syncResult.Tools, clock.GetUtcNow(), ct, plainEnv, trust);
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
        McpOAuthTokenManager oauthTokens,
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
        if (server.AuthKind == McpAuthKind.OAuth)
        {
            var resolved = await oauthTokens.GetAccessTokenAsync(org, new PersonId(caller.Id), server, forceRefresh: false, ct);
            if (resolved.AccessToken is null)
                return (Refusals.BadRequest(resolved.Failure ?? $"Connect your account to \"{server.Name}\" in Settings → Integrations → Connections before syncing tools."), null);
            secret = resolved.AccessToken;
        }
        else if (server.AuthKind != McpAuthKind.None)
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
        IMcpHealthTracker health,
        CancellationToken ct)
    {
        var org = new OrgId(server.OrgId);
        health.ResetServer(org, server.Slug);
        if (server.Transport == McpTransportKind.Stdio)
            await stdioClient.EvictAsync(org, server.Slug, ct);
        return (McpServerView.Of(server, health.GetServerHealth(org, server.Slug)), Storage.Store(server));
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
        IMcpHealthTracker health,
        TimeProvider clock,
        CancellationToken ct)
    {
        var org = new OrgId(server.OrgId);
        server.Enabled = input.Enabled!.Value;
        server.UpdatedAt = clock.GetUtcNow();
        health.ResetServer(org, server.Slug);
        if (server.Transport == McpTransportKind.Stdio)
            await stdioClient.EvictAsync(org, server.Slug, ct);
        return (McpServerView.Of(server, health.GetServerHealth(org, server.Slug)), Storage.Store(server));
    }
}

public static class AdminToggleMcpToolEndpoint
{
    public static async Task<(ProblemDetails, McpServer?)> LoadAsync(
        string slug,
        McpToolToggleInput input,
        [NotBody] Person caller,
        McpServerStore store,
        CancellationToken ct)
    {
        if (input?.Enabled is null)
            return (Refusals.BadRequest("Say whether the MCP tool is enabled."), null);
        var server = await store.FindBySlugAsync(new OrgId(caller.OrgId), slug, ct);
        if (server is null)
            return (Refusals.NotFound(), null);

        if (!input.All)
        {
            var remoteName = input.RemoteName?.Trim();
            if (string.IsNullOrWhiteSpace(remoteName))
                return (Refusals.BadRequest("Specify the remoteName of the MCP tool to toggle."), null);
            if (!(server.Tools ?? []).Any(t => string.Equals(t.RemoteName, remoteName, StringComparison.Ordinal)))
                return (Refusals.BadRequest($"Unknown MCP tool \"{remoteName}\" on server \"{server.Slug}\"."), null);
        }

        return (WolverineContinue.NoProblems, server);
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/mcp/{slug}/tools/enabled")]
    public static (McpServerView, Store<McpServer>) Put(
        McpToolToggleInput input,
        [NotBody] McpServer server,
        IMcpHealthTracker health,
        TimeProvider clock)
    {
        var enabled = input.Enabled!.Value;
        if (input.All)
        {
            server.DisabledTools = enabled
                ? []
                : [.. (server.Tools ?? []).Select(t => t.RemoteName).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal)];
        }
        else
        {
            var remoteName = input.RemoteName!.Trim();
            var set = (server.DisabledTools ?? []).ToHashSet(StringComparer.Ordinal);
            if (enabled)
                set.Remove(remoteName);
            else
                set.Add(remoteName);
            server.DisabledTools = [.. set.OrderBy(n => n, StringComparer.Ordinal)];
        }

        server.UpdatedAt = clock.GetUtcNow();
        var view = McpServerView.Of(server, health.GetServerHealth(new OrgId(server.OrgId), server.Slug));
        return (view, Storage.Store(server));
    }
}

public static class AdminReconnectMcpEndpoint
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
    [WolverinePost("/api/admin/mcp/{slug}/reconnect")]
    public static async Task<McpServerView> Post(
        [NotBody] McpServer server,
        IMcpHealthTracker health,
        IMcpStdioClient stdioClient,
        CancellationToken ct)
    {
        var org = new OrgId(server.OrgId);
        health.ResetServer(org, server.Slug);
        if (server.Transport == McpTransportKind.Stdio)
            await stdioClient.EvictAsync(org, server.Slug, ct);
        return McpServerView.Of(server, health.GetServerHealth(org, server.Slug));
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
    public static async Task<OutgoingMessages> Delete(
        [NotBody] McpServer server,
        IDocumentSession session,
        IMcpStdioClient stdioClient,
        IMcpHealthTracker health,
        McpServerStore serverStore,
        McpOAuthTokenStore tokenStore,
        OAuthRevocationStore revocations,
        TimeProvider clock,
        CancellationToken ct)
    {
        var org = new OrgId(server.OrgId);
        var deletion = await McpServerDeletion.StageAsync(
            session, tokenStore, serverStore, revocations, server, clock.GetUtcNow(), ct);
        health.ResetServer(org, server.Slug);

        var outgoing = new OutgoingMessages();
        foreach (var msg in deletion.RevocationMessages)
            outgoing.Add(msg);
        if (server.Transport == McpTransportKind.Stdio)
        {
            await stdioClient.EvictAsync(org, server.Slug, ct);
            outgoing.Add(new RemoveWorkspace(WorkspaceKey.ForMcp(server.OrgId, server.Slug)));
        }

        return outgoing;
    }
}
