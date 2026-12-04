using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Connections;
using Meshstead.Secrets;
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
        VaultRequest Request,
        IReadOnlyDictionary<string, string> Selectors,
        string? Url,
        string? SubmitSelector,
        string? McpServerSlug);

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
        var secret = await secretStore.FindAsync(ctx.Org, ctx.Speaker, plan.Request.SecretName, ct);
        if (secret is null)
            return ToolResult.Fail($"Saved secret \"{plan.Request.SecretName}\" was not found in your vault.", vis);

        var (plainValue, missingReason) = await secretStore.TryOpenSecretValueAsync(ctx.Org, ctx.Speaker, plan.Request.SecretName, ct);
        if (plainValue is null)
            return ToolResult.Fail(missingReason ?? $"Saved secret \"{plan.Request.SecretName}\" could not be opened.", vis);

        var scrubber = new McpSecretScrubber(null, plainValue);
        var fields = new List<VaultFillField>(plan.Selectors.Count);
        foreach (var (field, selector) in plan.Selectors)
        {
            switch (field)
            {
                case VaultRequestRules.FieldUsername:
                    if (string.IsNullOrEmpty(secret.Username))
                        return ToolResult.Fail($"Saved secret \"{plan.Request.SecretName}\" has no username.", vis);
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
                plan.Request.AllowedOrigins,
                fields,
                plan.SubmitSelector,
                plan.Url,
                Workspaces.For(ctx).Key),
            ct);

        var cleanDetail = KeyShapes.Mask(scrubber.Scrub(execResult.Content), out _);
        if (!execResult.Succeeded)
            return ToolResult.Fail(cleanDetail, vis);

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            ok = true,
            vault_ref = plan.Request.Id.ToString("D"),
            secret_name = plan.Request.SecretName,
            service_name = plan.Request.ServiceName,
            filled_fields = fields.Select(f => f.FieldName).ToArray(),
            detail = cleanDetail,
        }, JsonOptions), vis);
    }

    private static async Task<(Plan? Plan, string? Error)> ValidateAndPlanAsync(
        string argumentsJson,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        if (ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Job))
            return (null, "Scheduled jobs cannot run interactive vault blind-fill.");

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

        var vaultStore = services.GetRequiredService<VaultRequestStore>();
        var req = await vaultStore.FindSubmittedAsync(ctx.Org.Value, ctx.Room.Value, ctx.Thread.Value, ctx.Speaker.Value, vaultRef, ct);
        if (req is null)
            return (null, $"No submitted vault credential found for \"{vaultRef}\" in this thread.");

        if (url is not null && !VaultOrigin.IsOriginAllowed(url, req.AllowedOrigins))
            return (null, "Origin mismatch: the specified URL does not match any allowed origin for this vault credential.");

        var secret = await services.GetRequiredService<UserSecretStore>().FindAsync(ctx.Org, ctx.Speaker, req.SecretName, ct);
        if (secret is null)
            return (null, $"Saved secret \"{req.SecretName}\" was not found in your vault.");

        return (new Plan(req, selectors, url, submitSelector, mcpServer), null);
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
