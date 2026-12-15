using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Marten;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Mcp;

public sealed record CallMcpAppToolRequest(
    string ToolName,
    JsonElement? Arguments = null,
    bool Confirmed = false)
{
    public override string ToString() =>
        $"{nameof(CallMcpAppToolRequest)} {{ ToolName = {ToolName}, Confirmed = {Confirmed} }}";
}

public sealed record McpAppContentBlock(
    string Type,
    string? Text = null,
    string? MimeType = null,
    string? Data = null);

public sealed record CallMcpAppToolResponse(
    string Status,
    bool RequiresConfirmation,
    string? ConfirmationReason,
    string ToolEffect,
    bool IsError,
    IReadOnlyList<McpAppContentBlock> Content,
    JsonElement? StructuredContent);

public sealed record CallMcpAppToolScene(
    Room Room,
    McpAppPartData PartData,
    McpServer? Server);

/// <summary>
/// Proxies SEP-1865 MCP App iframe <c>tools/call</c> requests to the owning <see cref="McpServer"/> with thread
/// membership, visibility, <see cref="McpToolSpec.AppVisible"/>, OAuth private-room isolation, Write/Destructive/Untrusted
/// host confirmation gating, and <see cref="IKnownSecrets"/> output scrubbing.
/// Marked <see cref="NonTransactionalAttribute"/> so no Marten transaction is held across remote MCP RPCs.
/// </summary>
public static class CallMcpAppToolEndpoint
{
    private const int MaxArgumentsBytes = 65_536;

    public static async Task<(ProblemDetails, CallMcpAppToolScene?)> LoadAsync(
        Guid threadId,
        string partId,
        [NotBody] Person caller,
        IQuerySession session,
        IOrgSnapshotSource snapshots,
        McpServerStore serverStore,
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
        if (partData is null)
            return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        if (!VisibilityPolicy.CanSee(new PersonId(caller.Id), RecordVisibility.From(matched.Scope), org))
            return (Refusals.NotFound(), null);

        var orgId = new OrgId(caller.OrgId);
        var server = await serverStore.FindBySlugAsync(orgId, partData.ServerSlug, ct);
        if (server is null || server.Id != partData.ServerId || server.OrgId != caller.OrgId)
        {
            var servers = await serverStore.ListAsync(orgId, ct);
            server = servers.FirstOrDefault(s => s.Id == partData.ServerId && s.OrgId == caller.OrgId);
        }

        return (WolverineContinue.NoProblems, new CallMcpAppToolScene(room, partData, server));
    }

    public static ProblemDetails Validate(
        CallMcpAppToolRequest? req,
        [NotBody] Person caller,
        [NotBody] CallMcpAppToolScene scene)
    {
        if (scene.Room.Archived)
            return Refusals.Conflict(RoomAccess.ArchivedTitle);

        if (req is null || string.IsNullOrWhiteSpace(req.ToolName))
            return Refusals.BadRequest("Tool name is required.");

        if (req.Arguments is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) })
            return Refusals.BadRequest("Tool arguments must be a JSON object.");

        if (req.Arguments is { ValueKind: JsonValueKind.Object } argsEl
            && Encoding.UTF8.GetByteCount(argsEl.GetRawText()) > MaxArgumentsBytes)
        {
            return Refusals.BadRequest("Tool arguments exceed the maximum allowed size.");
        }

        if (scene.Server is null || scene.Server.Id != scene.PartData.ServerId || scene.Server.OrgId != caller.OrgId)
            return Refusals.NotFound();

        if (!scene.Server.Enabled)
            return Refusals.BadRequest($"MCP server \"{scene.Server.Name}\" is currently disabled.");

        var toolName = req.ToolName.Trim();
        var targetSpec = scene.Server.Tools?.FirstOrDefault(t => string.Equals(t.RemoteName, toolName, StringComparison.Ordinal));
        if (targetSpec is null)
            return Refusals.BadRequest($"Tool \"{toolName}\" is not available on MCP server \"{scene.Server.Name}\".");

        if (!scene.Server.IsToolEnabled(targetSpec.RemoteName))
            return Refusals.BadRequest($"MCP tool \"{targetSpec.RemoteName}\" on \"{scene.Server.Name}\" is currently disabled.");

        if (!targetSpec.AppVisible)
        {
            return new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = $"Tool \"{targetSpec.RemoteName}\" is not permitted for MCP App calls.",
            };
        }

        if (scene.Server.AuthKind == McpAuthKind.OAuth
            && !(scene.Room.Kind == RoomKind.Private
                && scene.Room.People.Count == 1
                && scene.Room.People.Contains(caller.Id)))
        {
            return new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = $"OAuth MCP server \"{scene.Server.Name}\" can only be used in your private chat.",
            };
        }

        return WolverineContinue.NoProblems;
    }

    [NonTransactional]
    [WolverinePost("/api/threads/{threadId}/mcp-apps/{partId}/call")]
    public static async Task<Results<Ok<CallMcpAppToolResponse>, ProblemHttpResult>> Post(
        CallMcpAppToolRequest req,
        [NotBody] Person caller,
        [NotBody] CallMcpAppToolScene scene,
        McpServerStore serverStore,
        IMcpClient mcpClient,
        IMcpStdioClient stdioClient,
        InternalDestinations destinationsStore,
        McpOAuthTokenManager oauthTokens,
        IEnumerable<IKnownSecrets> knownSecrets,
        ILogger logger,
        CancellationToken ct)
    {
        var server = scene.Server!;
        var targetSpec = server.Tools.First(t => string.Equals(t.RemoteName, req.ToolName.Trim(), StringComparison.Ordinal));
        var effectiveEffect = McpRules.EffectiveToolEffect(server, targetSpec);

        if ((effectiveEffect != ToolEffect.Read || server.Trust == McpTrustLevel.Untrusted) && !req.Confirmed)
        {
            return TypedResults.Ok(new CallMcpAppToolResponse(
                Status: "confirmation_required",
                RequiresConfirmation: true,
                ConfirmationReason: $"Allow {server.Name} to run {targetSpec.RemoteName}?",
                ToolEffect: effectiveEffect.ToString(),
                IsError: false,
                Content: [],
                StructuredContent: null));
        }

        var (heldSecrets, secretsFailed) = await LoadHeldSecretsAsync(knownSecrets, logger);
        if (secretsFailed)
        {
            return TypedResults.Problem(new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Tool result could not be checked for secrets.",
            });
        }

        string Scrub(string value) => AnswerText.Clean(value, heldSecrets, out _, out _);

        var argumentsJson = req.Arguments is { ValueKind: JsonValueKind.Object } argsEl
            ? argsEl.GetRawText()
            : "{}";
        var org = new OrgId(caller.OrgId);

        McpCallResult callResult;
        if (server.Transport == McpTransportKind.Stdio)
        {
            IReadOnlyDictionary<string, string> env;
            try
            {
                env = await serverStore.OpenEnvAsync(server, ct);
            }
            catch (InvalidOperationException ex)
            {
                return TypedResults.Problem(Refusals.BadRequest(Scrub(ex.Message)));
            }

            try
            {
                callResult = await stdioClient.CallToolAsync(
                    org,
                    new RoomId(scene.Room.Id),
                    server,
                    env,
                    targetSpec.RemoteName,
                    argumentsJson,
                    ct,
                    server.PlainEnv);
            }
            catch (McpClientException ex)
            {
                return TypedResults.Ok(ErrorResponse(effectiveEffect, Scrub(ex.Message)));
            }
        }
        else
        {
            if (!McpRules.TryNormalizeUrl(server.Url, out var endpoint, out var urlError))
                return TypedResults.Problem(Refusals.BadRequest(urlError!));

            IReadOnlyList<ApprovedDestination> destinations = [];
            if (await destinationsStore.FindAsync(org, endpoint.Host, endpoint.Port, ct) is { Addresses.Count: > 0 } approved)
                destinations = [ApprovedDestination.Of(approved)];

            if (server.AuthKind == McpAuthKind.OAuth)
            {
                var person = new PersonId(caller.Id);
                var resolved = await oauthTokens.GetAccessTokenAsync(org, person, server, forceRefresh: false, ct);
                if (resolved.AccessToken is null)
                {
                    return TypedResults.Problem(Refusals.BadRequest(
                        resolved.Failure ?? $"You haven't connected your account to MCP server \"{server.Name}\"."));
                }

                try
                {
                    callResult = await mcpClient.CallToolAsync(
                        server,
                        resolved.AccessToken,
                        destinations,
                        targetSpec.RemoteName,
                        argumentsJson,
                        ct);
                }
                catch (McpClientException ex) when (ex.StatusCode == 401)
                {
                    var refreshed = await oauthTokens.GetAccessTokenAsync(org, person, server, forceRefresh: true, ct);
                    if (refreshed.AccessToken is null)
                        return TypedResults.Ok(ErrorResponse(effectiveEffect, Scrub(refreshed.Failure ?? ex.Message)));

                    try
                    {
                        callResult = await mcpClient.CallToolAsync(
                            server,
                            refreshed.AccessToken,
                            destinations,
                            targetSpec.RemoteName,
                            argumentsJson,
                            ct);
                    }
                    catch (McpClientException retryEx)
                    {
                        return TypedResults.Ok(ErrorResponse(effectiveEffect, Scrub(retryEx.Message)));
                    }
                }
                catch (McpClientException ex)
                {
                    return TypedResults.Ok(ErrorResponse(effectiveEffect, Scrub(ex.Message)));
                }
            }
            else
            {
                var secret = await serverStore.OpenSecretAsync(server, ct);
                if (server.AuthKind != McpAuthKind.None && secret is null)
                {
                    return TypedResults.Problem(Refusals.BadRequest(
                        $"The auth secret for MCP server \"{server.Name}\" could not be read."));
                }

                try
                {
                    callResult = await mcpClient.CallToolAsync(
                        server,
                        secret,
                        destinations,
                        targetSpec.RemoteName,
                        argumentsJson,
                        ct);
                }
                catch (McpClientException ex)
                {
                    return TypedResults.Ok(ErrorResponse(effectiveEffect, Scrub(ex.Message)));
                }
            }
        }

        var blocks = new List<McpAppContentBlock>();
        if (!string.IsNullOrEmpty(callResult.Content))
        {
            blocks.Add(new McpAppContentBlock("text", Text: Scrub(callResult.Content)));
        }

        if (callResult.Images is { Count: > 0 })
        {
            foreach (var img in callResult.Images)
            {
                blocks.Add(new McpAppContentBlock("image", MimeType: img.MimeType, Data: img.Base64Data));
            }
        }

        var structured = ScrubStructuredContent(callResult.StructuredContentJson, Scrub);

        return TypedResults.Ok(new CallMcpAppToolResponse(
            Status: "completed",
            RequiresConfirmation: false,
            ConfirmationReason: null,
            ToolEffect: effectiveEffect.ToString(),
            IsError: callResult.IsError,
            Content: blocks,
            StructuredContent: structured));
    }

    private static CallMcpAppToolResponse ErrorResponse(ToolEffect effectiveEffect, string message) =>
        new(
            Status: "completed",
            RequiresConfirmation: false,
            ConfirmationReason: null,
            ToolEffect: effectiveEffect.ToString(),
            IsError: true,
            Content: [new McpAppContentBlock("text", Text: message)],
            StructuredContent: null);

    private static async Task<(HeldSecrets? Held, bool Failed)> LoadHeldSecretsAsync(
        IEnumerable<IKnownSecrets> knownSecrets,
        ILogger logger)
    {
        try
        {
            var listed = new List<string>();
            foreach (var source in knownSecrets)
                listed.AddRange(source.ForContent(await source.ListAsync(CancellationToken.None)));
            return (HeldSecrets.Of(listed), false);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Held secrets could not be listed for MCP app tool call ({Error}); refusing unscrubbed output", ex.GetType().Name);
            return (null, true);
        }
    }

    private static JsonElement? ScrubStructuredContent(string? rawJson, Func<string, string> scrub)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            var node = JsonNode.Parse(rawJson);
            if (node is not JsonObject)
                return null;

            var scrubbed = ScrubJsonNode(node, scrub);
            if (scrubbed is null)
                return null;

            using var doc = JsonDocument.Parse(scrubbed.ToJsonString());
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonNode? ScrubJsonNode(JsonNode? node, Func<string, string> scrub)
    {
        switch (node)
        {
            case JsonObject obj:
                var nextObj = new JsonObject();
                foreach (var (key, val) in obj)
                {
                    var scrubbedKey = McpTextSanitizer.Sanitize(scrub(key));
                    if (!nextObj.ContainsKey(scrubbedKey))
                        nextObj[scrubbedKey] = ScrubJsonNode(val, scrub);
                }
                return nextObj;

            case JsonArray arr:
                var nextArr = new JsonArray();
                foreach (var item in arr)
                    nextArr.Add(ScrubJsonNode(item, scrub));
                return nextArr;

            case JsonValue val when val.TryGetValue<string>(out var str):
                return JsonValue.Create(McpTextSanitizer.Sanitize(scrub(str)));

            default:
                return node?.DeepClone();
        }
    }
}
