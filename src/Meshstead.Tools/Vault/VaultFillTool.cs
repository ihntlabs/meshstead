using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.BrowserProfiles;
using Meshstead.Connections;
using Meshstead.Jobs;
using Meshstead.Mcp;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.Tools.Mcp;
using Meshstead.Vault;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Vault;

/// <summary>
/// <c>vault_fill</c>: origin-bound blind-fill tool. Verifies strict <c>scheme+host+port</c> match against
/// <see cref="VaultRequest.AllowedOrigins"/>, resolves the decrypted <see cref="UserSecret"/> strictly inside
/// the execution boundary, fills browser inputs via <see cref="IVaultBrowserBridge"/>, and scrubs all outputs
/// with <see cref="McpSecretScrubber"/> so plaintext secrets never enter the LLM prompt, transcript, or logs.
/// </summary>
public sealed class VaultFillTool : ITool
{
    public const string Name = "vault_fill";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "vault_ref": { "type": "string", "minLength": 1, "maxLength": 100, "description": "Opaque vault request id (UUID) or secret name returned by request_credentials." },
            "selectors": {
              "type": "object",
              "description": "Map of credential field name (username, password, token) to target CSS or Playwright selector.",
              "additionalProperties": { "type": "string", "minLength": 1, "maxLength": 500 }
            },
            "url": { "type": "string", "maxLength": 4096, "description": "Optional current or expected page URL to verify against allowed_origins before filling." },
            "submit_selector": { "type": "string", "maxLength": 500, "description": "Optional selector of a submit button to click after filling." },
            "mcp_server": { "type": "string", "maxLength": 20, "description": "Optional Playwright stdio MCP server slug (defaults to playwright)." }
          },
          "required": ["vault_ref", "selectors"]
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Origin-bound blind-fill: resolves a submitted vault credential strictly inside the execution boundary, verifies scheme+host+port against allowed origins, fills form inputs without exposing secrets to the LLM, and scrubs outputs.",
        Schema,
        ToolEffect.Write,
        TimeSpan.FromSeconds(45),
        Group: ToolGroups.Vault);

    private sealed record Plan(
        string VaultRef,
        string SecretName,
        string ServiceName,
        IReadOnlyList<string> AllowedOrigins,
        IReadOnlyDictionary<string, string> Selectors,
        string? Url,
        string? SubmitSelector,
        string? McpServerSlug,
        McpServer? BuiltInServerOverride);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await ValidateAndPlanAsync(call.ArgumentsJson, ctx, services, ct);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Scope.Room(ctx.Room));
        var (plan, error) = await ValidateAndPlanAsync(call.ArgumentsJson, ctx, services, ct);
        if (error is not null || plan is null)
            return ToolResult.Fail(error ?? "Vault blind fill validation failed.", vis);

        var secretStore = services.GetRequiredService<UserSecretStore>();
        var secret = await secretStore.FindAsync(ctx.Org, ctx.Speaker, plan.SecretName, ct);
        if (secret is null)
            return ToolResult.Fail($"Saved secret \"{plan.SecretName}\" was not found in your vault.", vis);

        var (plainValue, missingReason) = await secretStore.TryOpenSecretValueAsync(ctx.Org, ctx.Speaker, plan.SecretName, ct);
        if (plainValue is null)
            return ToolResult.Fail(missingReason ?? $"Saved secret \"{plan.SecretName}\" could not be opened.", vis);

        var scrubber = new McpSecretScrubber(null, plainValue);
        var fields = new List<VaultFillField>(plan.Selectors.Count);
        foreach (var (field, selector) in plan.Selectors)
        {
            switch (field)
            {
                case VaultRequestRules.FieldUsername:
                    if (string.IsNullOrEmpty(secret.Username))
                        return ToolResult.Fail($"Saved secret \"{plan.SecretName}\" has no username.", vis);
                    fields.Add(new VaultFillField(field, selector, secret.Username, IsSecret: false));
                    break;
                case VaultRequestRules.FieldPassword:
                case VaultRequestRules.FieldToken:
                    fields.Add(new VaultFillField(field, selector, plainValue, IsSecret: true));
                    break;
            }
        }

        var bridge = services.GetRequiredService<IVaultBrowserBridge>();
        var execResult = await bridge.FillAsync(
            new VaultFillExecutionRequest(
                ctx.Org,
                ctx.Room,
                plan.McpServerSlug,
                plan.AllowedOrigins,
                fields,
                plan.SubmitSelector,
                plan.Url,
                Workspaces.For(ctx).Key,
                plan.BuiltInServerOverride),
            ct);

        var cleanDetail = KeyShapes.Mask(scrubber.Scrub(execResult.Content), out _);
        if (!execResult.Succeeded)
            return ToolResult.Fail(cleanDetail, vis);

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            ok = true,
            vault_ref = plan.VaultRef,
            secret_name = plan.SecretName,
            service_name = plan.ServiceName,
            filled_fields = fields.Select(f => f.FieldName).ToArray(),
            detail = cleanDetail,
        }, JsonOptions), vis);
    }

    internal static (bool Allowed, IReadOnlyList<string> DerivedOrigins, string? Error) EvaluateSavedSecretPolicy(
        Room? room,
        TurnContext ctx,
        Job? job,
        UserSecret secret,
        string? requestedUrl)
    {
        if (ctx.Audience.Count != 1 || !ctx.Audience.Contains(ctx.Speaker))
            return (false, [], "Direct saved-secret blind fill is only allowed in single-audience private chats or private jobs.");

        if (room is null || room.ArchivedAt is not null || room.Gone || room.OrgId != ctx.Org.Value || room.Kind != RoomKind.Private)
            return (false, [], "Direct saved-secret blind fill is only allowed in an active private 1:1 room.");

        if (Initiators.ByJob(ctx.InitiatedBy))
        {
            if (job is null || job.TargetRoomId is not null)
                return (false, [], "Shared-room scheduled jobs cannot use saved-secret blind fill.");

            if (!string.Equals(job.Agent, ctx.Agent.Value, StringComparison.Ordinal))
                return (false, [], "Scheduled job agent mismatch for saved-secret blind fill.");

            if (!job.Secrets.Contains(secret.Name, StringComparer.Ordinal))
                return (false, [], $"Saved secret \"{secret.Name}\" is not pre-authorized for this scheduled job.");
        }

        if (secret.Kind is not (UserSecretKind.Login or UserSecretKind.Token))
            return (false, [], $"Saved secret \"{secret.Name}\" is not a login or token credential.");

        var derivedOrigins = VaultOrigin.DeriveAllowedOriginsFromPinnedHosts(secret.AllowedHosts, requestedUrl);
        if (derivedOrigins.Count == 0)
            return (false, [], $"Saved secret \"{secret.Name}\" has no exact pinned AllowedHosts (wildcards are rejected for browser blind fill).");

        if (requestedUrl is not null && !VaultOrigin.IsOriginAllowed(requestedUrl, derivedOrigins))
            return (false, [], "Origin mismatch: the specified URL does not match any pinned host for this saved secret.");

        return (true, derivedOrigins, null);
    }

    private static async Task<(Plan? Plan, string? Error)> ValidateAndPlanAsync(
        string argumentsJson,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        var key = services.GetRequiredService<SecretKey>();
        if (!key.Present)
            return (null, "Secrets encryption key is not configured on this server.");

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (null, "Tool arguments must be a JSON object.");
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return (null, "Tool arguments were not valid JSON.");
        }

        var vaultRef = root.TryGetProperty("vault_ref", out var refEl) && refEl.ValueKind == JsonValueKind.String
            ? refEl.GetString()?.Trim()
            : null;
        if (string.IsNullOrWhiteSpace(vaultRef))
            return (null, "Parameter \"vault_ref\" is required.");

        if (!TryReadSelectors(root, out var selectors, out var selError))
            return (null, selError);

        string? url = null;
        if (root.TryGetProperty("url", out var urlEl) && urlEl.ValueKind != JsonValueKind.Null)
        {
            if (urlEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"url\" must be a string.");
            var trimmed = urlEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(trimmed)) url = trimmed;
        }

        string? submitSelector = null;
        if (root.TryGetProperty("submit_selector", out var subEl) && subEl.ValueKind != JsonValueKind.Null)
        {
            if (subEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"submit_selector\" must be a string.");
            var trimmed = subEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(trimmed)) submitSelector = trimmed;
        }

        string? mcpServer = null;
        if (root.TryGetProperty("mcp_server", out var mcpEl) && mcpEl.ValueKind != JsonValueKind.Null)
        {
            if (mcpEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"mcp_server\" must be a string.");
            var trimmed = mcpEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(trimmed)) mcpServer = trimmed;
        }

        var isJob = Initiators.ByJob(ctx.InitiatedBy);
        var secretStore = services.GetRequiredService<UserSecretStore>();
        var docStore = services.GetService<IDocumentStore>();

        // Path 1: Inline current-thread VaultRequest (interactive turns only).
        if (!isJob)
        {
            var vaultStore = services.GetRequiredService<VaultRequestStore>();
            var req = await vaultStore.FindSubmittedAsync(ctx.Org.Value, ctx.Room.Value, ctx.Thread.Value, ctx.Speaker.Value, vaultRef, ct);
            if (req is not null)
            {
                if (url is not null && !VaultOrigin.IsOriginAllowed(url, req.AllowedOrigins))
                    return (null, "Origin mismatch: the specified URL does not match any allowed origin for this vault credential.");

                var inlineSecret = await secretStore.FindAsync(ctx.Org, ctx.Speaker, req.SecretName, ct);
                if (inlineSecret is null)
                    return (null, $"Saved secret \"{req.SecretName}\" was not found in your vault.");

                McpServer? scopedServer = null;
                if (docStore is not null)
                {
                    await using var qScope = docStore.QuerySession();
                    var profileScope = await BrowserProfileSessionManager.ResolveScopeAsync(qScope, ctx, ct);
                    if (profileScope is not null)
                        scopedServer = BrowserTool.ServerFor(ctx.Org, profileScope);
                }

                return (new Plan(
                    req.Id.ToString("D"),
                    req.SecretName,
                    req.ServiceName,
                    req.AllowedOrigins,
                    selectors,
                    url,
                    submitSelector,
                    mcpServer,
                    scopedServer), null);
            }
        }

        // Path 2: Direct saved UserSecret blind fill (requires private room + single audience + exact pinned AllowedHosts,
        // and for scheduled jobs, private job + explicit job.Secrets pre-authorization).
        var savedSecret = await secretStore.FindAsync(ctx.Org, ctx.Speaker, vaultRef, ct);
        if (savedSecret is null)
        {
            return (null, isJob
                ? $"Scheduled job cannot fill \"{vaultRef}\": no matching saved secret was found in your vault."
                : $"No submitted vault credential or saved secret found for \"{vaultRef}\".");
        }

        if (docStore is null)
            return (null, "Cannot verify room and job policy for saved-secret blind fill.");

        await using var q = docStore.QuerySession();
        var room = await q.LoadAsync<Room>(ctx.Room.Value, ct);
        Job? job = null;
        if (isJob)
        {
            if (Initiators.JobOf(ctx.InitiatedBy) is not { } jobId)
                return (null, "Scheduled jobs with an invalid job identifier cannot use vault blind fill.");
            job = await JobStore.OwnedAsync(q, jobId, ctx.Speaker.Value, ctx.Org.Value, ct);
        }

        var (allowed, derivedOrigins, policyError) = EvaluateSavedSecretPolicy(room, ctx, job, savedSecret, url);
        if (!allowed)
            return (null, policyError ?? "Direct saved-secret blind fill is not permitted in this scope.");

        var scope = await BrowserProfileSessionManager.ResolveScopeAsync(q, ctx, ct);
        var serverOverride = scope is not null ? BrowserTool.ServerFor(ctx.Org, scope) : null;

        return (new Plan(
            savedSecret.Id.ToString("D"),
            savedSecret.Name,
            string.IsNullOrWhiteSpace(savedSecret.Description) ? savedSecret.Name : savedSecret.Description,
            derivedOrigins,
            selectors,
            url,
            submitSelector,
            mcpServer,
            serverOverride), null);
    }

    private static bool TryReadSelectors(JsonElement root, out Dictionary<string, string> selectors, out string? error)
    {
        selectors = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;

        JsonElement selEl;
        if (root.TryGetProperty("selectors", out var s) && s.ValueKind != JsonValueKind.Null)
            selEl = s;
        else if (root.TryGetProperty("fields", out var f) && f.ValueKind != JsonValueKind.Null)
            selEl = f;
        else
        {
            error = "Parameter \"selectors\" must be a non-empty object mapping field names to selectors.";
            return false;
        }

        if (selEl.ValueKind != JsonValueKind.Object)
        {
            error = "Parameter \"selectors\" must be a JSON object.";
            return false;
        }

        foreach (var prop in selEl.EnumerateObject())
        {
            var field = prop.Name.Trim().ToLowerInvariant();
            if (!VaultRequestRules.AllowedFields.Contains(field))
            {
                error = $"Unsupported selector field \"{prop.Name}\". Supported fields are username, password, and token.";
                return false;
            }
            if (prop.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prop.Value.GetString()))
            {
                error = $"Selector for \"{prop.Name}\" must be a non-empty string.";
                return false;
            }
            selectors[field] = prop.Value.GetString()!.Trim();
        }

        if (selectors.Count == 0)
        {
            error = "Provide at least one field selector in \"selectors\".";
            return false;
        }

        return true;
    }
}
