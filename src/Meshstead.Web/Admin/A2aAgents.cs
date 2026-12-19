using Marten;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Tools.A2a;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Admin;

public sealed record DiscoverA2aAgentRequest(
    string Url,
    bool AllowInternalNetwork = false,
    bool AllowSelfHost = false,
    string? AuthScheme = null,
    string? AuthHeaderName = null,
    string? AuthToken = null);

public sealed record A2aDiscoveredCardView(
    string BaseUrl,
    string RpcEndpointUrl,
    string AgentCardUrl,
    string Name,
    string? Description,
    string? ProtocolVersion,
    bool StreamingSupported,
    bool IsInternalHost,
    IReadOnlyList<string> ResolvedAddresses,
    IReadOnlyList<A2aSkillView> Skills)
{
    public static A2aDiscoveredCardView From(A2aDiscoveredCard c) =>
        new(
            c.BaseUrl,
            c.RpcEndpointUrl,
            c.AgentCardUrl,
            c.Name,
            c.Description,
            c.ProtocolVersion,
            c.StreamingSupported,
            c.IsInternalHost,
            c.ResolvedAddresses,
            [.. c.Skills.Select(s => new A2aSkillView(s.Id, s.Name, s.Description))]);
}

public sealed record CreateA2aAgentRequest(
    string Id,
    string? DisplayName = null,
    string? Soul = null,
    string? Role = null,
    string Url = "",
    bool AllowInternalNetwork = false,
    bool AllowSelfHost = false,
    string? AuthScheme = null,
    string? AuthHeaderName = null,
    string? AuthToken = null,
    List<Guid>? GroupIds = null);

public sealed record UpdateA2aAgentRequest(
    string DisplayName,
    string? Soul = null,
    string? Role = null,
    string Url = "",
    bool AllowInternalNetwork = false,
    bool AllowSelfHost = false,
    string? AuthScheme = null,
    string? AuthHeaderName = null,
    string? AuthToken = null,
    bool ClearAuthToken = false,
    List<Guid>? GroupIds = null);

internal static class A2aAgentHelpers
{
    public static bool TryBuildCredentials(
        string? rawScheme,
        string? rawHeaderName,
        string? rawToken,
        out string scheme,
        out string? headerName,
        out A2aAuthCredentials? creds,
        out string? error)
    {
        scheme = A2aAuthSchemes.None;
        headerName = null;
        creds = null;
        error = null;

        try
        {
            scheme = A2aAuthSchemes.Normalize(rawScheme);
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }

        if (scheme == A2aAuthSchemes.None)
            return true;

        if (scheme == A2aAuthSchemes.ApiKey)
        {
            headerName = string.IsNullOrWhiteSpace(rawHeaderName)
                ? A2aAuthSchemes.DefaultApiKeyHeader
                : rawHeaderName.Trim();
            if (headerName.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == ':'))
            {
                error = "API key header name must be a valid HTTP header token.";
                return false;
            }
        }

        var token = string.IsNullOrWhiteSpace(rawToken) ? null : rawToken.Trim();
        creds = token is not null ? new A2aAuthCredentials(scheme, headerName, token) : null;
        return true;
    }

    public static A2aAgentConfig BuildConfig(
        A2aDiscoveredCard card,
        bool allowInternalNetwork,
        bool allowSelfHost,
        Guid? secretBlobId,
        string scheme,
        string? headerName,
        DateTimeOffset now) =>
        new(
            BaseUrl: card.BaseUrl,
            RpcEndpointUrl: card.RpcEndpointUrl,
            AgentCardUrl: card.AgentCardUrl,
            AllowInternalNetwork: allowInternalNetwork,
            AllowSelfHost: allowSelfHost,
            PinnedAddresses: [.. card.ResolvedAddresses],
            SecretBlobId: secretBlobId,
            AuthScheme: scheme,
            AuthHeaderName: headerName,
            CachedCardName: card.Name,
            CachedCardDescription: card.Description,
            CachedProtocolVersion: card.ProtocolVersion,
            CachedStreamingSupported: card.StreamingSupported,
            CachedSkills: [.. card.Skills],
            LastDiscoveredAt: now);
}

public static class DiscoverA2aAgentEndpoint
{
    public static ProblemDetails Validate(DiscoverA2aAgentRequest? cmd)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Url))
            return Refusals.BadRequest("Agent URL is required.");
        if (!A2aAgentHelpers.TryBuildCredentials(cmd.AuthScheme, cmd.AuthHeaderName, cmd.AuthToken, out _, out _, out _, out var credErr))
            return Refusals.BadRequest(credErr!);
        return WolverineContinue.NoProblems;
    }

    public static async Task<(ProblemDetails, A2aDiscoveredCardView?)> BeforeAsync(
        DiscoverA2aAgentRequest cmd,
        IA2aAgentClient client,
        CancellationToken ct)
    {
        A2aAgentHelpers.TryBuildCredentials(cmd.AuthScheme, cmd.AuthHeaderName, cmd.AuthToken, out _, out _, out var creds, out _);
        try
        {
            var card = await client.DiscoverAsync(
                new A2aDiscoveryRequest(cmd.Url, cmd.AllowInternalNetwork, cmd.AllowSelfHost, creds),
                ct);
            return (WolverineContinue.NoProblems, A2aDiscoveredCardView.From(card));
        }
        catch (A2aDiscoveryException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
        catch (ArgumentException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/a2a-agents/discover")]
    public static A2aDiscoveredCardView Post(DiscoverA2aAgentRequest cmd, [NotBody] A2aDiscoveredCardView view) => view;
}

public static class CreateA2aAgentEndpoint
{
    public sealed record Discovered(
        A2aDiscoveredCard Card,
        string Scheme,
        string? HeaderName,
        string? Token);

    public static async Task<ProblemDetails> ValidateAsync(
        CreateA2aAgentRequest? cmd,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (cmd is null)
            return Refusals.BadRequest("A2A agent payload is required.");
        if (!AgentId.IsValid(cmd.Id))
            return Refusals.BadRequest("An agent id is a lowercase slug: a letter, then 1-31 letters, digits or dashes.");
        if (string.IsNullOrWhiteSpace(cmd.Url))
            return Refusals.BadRequest("Agent URL is required.");
        if (cmd.DisplayName is { } dn && dn.Trim().Length > AgentDefinition.MaxNameLength)
            return Refusals.BadRequest($"Agent name must be at most {AgentDefinition.MaxNameLength} characters.");
        if (cmd.Role is { } role && role.Trim().Length > AgentDefinition.MaxRoleLength)
            return Refusals.BadRequest($"Role must be at most {AgentDefinition.MaxRoleLength} characters.");
        if (!A2aAgentHelpers.TryBuildCredentials(cmd.AuthScheme, cmd.AuthHeaderName, cmd.AuthToken, out var scheme, out _, out var creds, out var credErr))
            return Refusals.BadRequest(credErr!);
        if (scheme != A2aAuthSchemes.None && creds?.Token is null)
            return Refusals.BadRequest("Provide an authentication token when authScheme is Bearer or ApiKey.");
        if (await session.LoadAsync<AgentDefinition>(cmd.Id, ct) is not null)
            return Refusals.Conflict($"An agent '{cmd.Id}' already exists.");
        if (cmd.GroupIds is { Count: > 0 } groupIds && await RoomRules.CheckGroupsAsync(session, caller.OrgId, groupIds, ct) is { } groupProblem)
            return Refusals.BadRequest(groupProblem);
        return WolverineContinue.NoProblems;
    }

    public static async Task<(ProblemDetails, Discovered?)> BeforeAsync(
        CreateA2aAgentRequest cmd,
        IA2aAgentClient client,
        CancellationToken ct)
    {
        A2aAgentHelpers.TryBuildCredentials(cmd.AuthScheme, cmd.AuthHeaderName, cmd.AuthToken, out var scheme, out var headerName, out var creds, out _);
        try
        {
            var card = await client.DiscoverAsync(
                new A2aDiscoveryRequest(cmd.Url, cmd.AllowInternalNetwork, cmd.AllowSelfHost, creds),
                ct);
            return (WolverineContinue.NoProblems, new Discovered(card, scheme, headerName, creds?.Token));
        }
        catch (A2aDiscoveryException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
        catch (ArgumentException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/a2a-agents")]
    public static async Task<(AgentCreated, IMartenOp)> Post(
        CreateA2aAgentRequest cmd,
        [NotBody] Person caller,
        [NotBody] Discovered discovered,
        A2aAgentSecretStore secrets,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        Guid? secretBlobId = null;
        if (discovered.Scheme != A2aAuthSchemes.None && !string.IsNullOrEmpty(discovered.Token))
        {
            secretBlobId = await secrets.SaveAuthTokenAsync(
                caller.OrgId,
                cmd.Id,
                discovered.Card.BaseUrl,
                discovered.Token,
                existingBlobId: null,
                now,
                ct);
        }

        var displayName = string.IsNullOrWhiteSpace(cmd.DisplayName)
            ? discovered.Card.Name.Trim()
            : cmd.DisplayName.Trim();
        if (displayName.Length > AgentDefinition.MaxNameLength)
            displayName = displayName[..AgentDefinition.MaxNameLength];

        var agent = new AgentDefinition
        {
            Id = cmd.Id,
            OrgId = caller.OrgId,
            OwnerPersonId = null,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? cmd.Id : displayName,
            Soul = cmd.Soul ?? "",
            Role = cmd.Role?.Trim() ?? "",
            Provider = "a2a",
            Model = "external",
            Tools = [],
            SkillReviewOff = true,
            MemoryLearningOff = true,
            GroupIds = (cmd.GroupIds ?? []).Distinct().ToList(),
            Runtime = AgentRuntimeKind.ExternalA2a,
            A2a = A2aAgentHelpers.BuildConfig(
                discovered.Card,
                cmd.AllowInternalNetwork,
                cmd.AllowSelfHost,
                secretBlobId,
                discovered.Scheme,
                discovered.HeaderName,
                now),
        };

        return (new AgentCreated(agent.Id), MartenOps.Insert(agent));
    }
}

public static class UpdateA2aAgentEndpoint
{
    public sealed record Discovered(
        A2aDiscoveredCard Card,
        string Scheme,
        string? HeaderName,
        string? NewToken);

    public static async Task<(ProblemDetails, AgentDefinition?)> LoadAsync(
        string id,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var agent = await session.LoadAsync<AgentDefinition>(id, ct);
        if (agent is null || agent.OrgId != caller.OrgId || agent.Runtime != AgentRuntimeKind.ExternalA2a || agent.A2a is null)
            return (Refusals.NotFound(), null);
        return (WolverineContinue.NoProblems, agent);
    }

    public static async Task<ProblemDetails> ValidateAsync(
        UpdateA2aAgentRequest? cmd,
        [NotBody] AgentDefinition agent,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        if (cmd is null)
            return Refusals.BadRequest("A2A agent payload is required.");
        if (string.IsNullOrWhiteSpace(cmd.DisplayName) || cmd.DisplayName.Trim().Length > AgentDefinition.MaxNameLength)
            return Refusals.BadRequest($"Agent name is required (up to {AgentDefinition.MaxNameLength} characters).");
        if (cmd.Role is { } role && role.Trim().Length > AgentDefinition.MaxRoleLength)
            return Refusals.BadRequest($"Role must be at most {AgentDefinition.MaxRoleLength} characters.");
        if (string.IsNullOrWhiteSpace(cmd.Url))
            return Refusals.BadRequest("Agent URL is required.");
        if (!A2aAgentHelpers.TryBuildCredentials(cmd.AuthScheme, cmd.AuthHeaderName, cmd.AuthToken, out var scheme, out _, out var creds, out var credErr))
            return Refusals.BadRequest(credErr!);

        var hasExistingToken = agent.A2a?.SecretBlobId is not null && !cmd.ClearAuthToken;
        if (scheme != A2aAuthSchemes.None && creds?.Token is null && !hasExistingToken)
            return Refusals.BadRequest("Provide an authentication token when authScheme is Bearer or ApiKey.");

        if (cmd.GroupIds is { Count: > 0 } groupIds && await RoomRules.CheckGroupsAsync(session, caller.OrgId, groupIds, ct) is { } groupProblem)
            return Refusals.BadRequest(groupProblem);
        return WolverineContinue.NoProblems;
    }

    public static async Task<(ProblemDetails, Discovered?)> BeforeAsync(
        UpdateA2aAgentRequest cmd,
        [NotBody] AgentDefinition agent,
        IA2aAgentClient client,
        A2aAgentSecretStore secrets,
        CancellationToken ct)
    {
        A2aAgentHelpers.TryBuildCredentials(cmd.AuthScheme, cmd.AuthHeaderName, cmd.AuthToken, out var scheme, out var headerName, out var providedCreds, out _);

        // Reuse the existing sealed token for discovery only when the origin stays identical and it is not being cleared/replaced.
        A2aAuthCredentials? discoveryCreds = providedCreds;
        if (scheme != A2aAuthSchemes.None && discoveryCreds is null && !cmd.ClearAuthToken && agent.A2a?.SecretBlobId is not null)
        {
            string? oldOrigin = null;
            string? newOrigin = null;
            try
            {
                oldOrigin = A2aAgentSecretStore.CanonicalOrigin(agent.A2a.BaseUrl);
                newOrigin = A2aAgentSecretStore.CanonicalOrigin(cmd.Url);
            }
            catch (ArgumentException)
            {
                return (Refusals.BadRequest("Agent URL must be an absolute http or https URL."), null);
            }

            if (!string.Equals(oldOrigin, newOrigin, StringComparison.Ordinal))
                return (Refusals.BadRequest("Re-enter the auth token when changing the A2A peer origin."), null);

            var existingToken = await secrets.OpenAuthTokenAsync(agent, ct);
            if (!string.IsNullOrEmpty(existingToken))
                discoveryCreds = new A2aAuthCredentials(scheme, headerName, existingToken);
        }

        try
        {
            var card = await client.DiscoverAsync(
                new A2aDiscoveryRequest(cmd.Url, cmd.AllowInternalNetwork, cmd.AllowSelfHost, discoveryCreds),
                ct);
            return (WolverineContinue.NoProblems, new Discovered(card, scheme, headerName, providedCreds?.Token));
        }
        catch (A2aDiscoveryException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
        catch (ArgumentException ex)
        {
            return (Refusals.BadRequest(ex.Message), null);
        }
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/a2a-agents/{id}"), EmptyResponse]
    public static async Task<IEnumerable<IMartenOp>> Put(
        UpdateA2aAgentRequest cmd,
        [NotBody] AgentDefinition agent,
        [NotBody] Person caller,
        [NotBody] Discovered discovered,
        A2aAgentSecretStore secrets,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var oldBlobId = agent.A2a?.SecretBlobId;
        Guid? nextBlobId = oldBlobId;
        List<IMartenOp> ops = [];

        if (discovered.Scheme == A2aAuthSchemes.None || cmd.ClearAuthToken)
        {
            if (oldBlobId is { } removeId && removeId != Guid.Empty)
                ops.Add(MartenOps.Delete<SecretBlob>(removeId));
            nextBlobId = null;
        }
        else if (!string.IsNullOrEmpty(discovered.NewToken))
        {
            nextBlobId = await secrets.SaveAuthTokenAsync(
                caller.OrgId,
                agent.Id,
                discovered.Card.BaseUrl,
                discovered.NewToken,
                existingBlobId: oldBlobId,
                now,
                ct);
        }

        agent.DisplayName = cmd.DisplayName.Trim();
        agent.Soul = cmd.Soul ?? "";
        agent.Role = cmd.Role?.Trim() ?? "";
        if (cmd.GroupIds is not null)
            agent.GroupIds = cmd.GroupIds.Distinct().ToList();
        agent.A2a = A2aAgentHelpers.BuildConfig(
            discovered.Card,
            cmd.AllowInternalNetwork,
            cmd.AllowSelfHost,
            nextBlobId,
            discovered.Scheme,
            discovered.HeaderName,
            now);

        ops.Add(MartenOps.Update(agent));
        return ops;
    }
}
