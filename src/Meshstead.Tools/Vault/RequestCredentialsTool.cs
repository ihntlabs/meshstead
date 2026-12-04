using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Vault;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Tools.Vault;

/// <summary>
/// <c>request_credentials</c>: emits an inline pending vault card (<see cref="VaultRequest"/>) into the chat thread
/// for the speaking person so credentials are entered directly into the encrypted <c>UserSecretStore</c> and never
/// pass through the LLM prompt, transcript, or logs.
/// </summary>
public sealed class RequestCredentialsTool : ITool
{
    public const string Name = "request_credentials";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "service_name": { "type": "string", "minLength": 1, "maxLength": 100, "description": "Human-readable name of the service or site requiring credentials (for example, DirectAdmin or GitHub)." },
            "allowed_origins": { "type": "array", "items": { "type": "string", "maxLength": 2048 }, "minItems": 1, "maxItems": 10, "description": "Strict origin allowlist (scheme://host[:port], for example [\"https://panel.example.com:2222\"]). Blind fill will refuse any other origin." },
            "fields": { "type": "array", "items": { "type": "string", "enum": ["username", "password", "token"] }, "description": "Credential fields requested in the inline secure form. Defaults to [\"username\", \"password\"]." },
            "secret_name": { "type": "string", "maxLength": 54, "description": "Optional normalized UserSecret name (for example DIRECTADMIN_LOGIN). Derived from service_name if omitted." },
            "description": { "type": "string", "maxLength": 200, "description": "Optional short trust explanation shown on the inline card." }
          },
          "required": ["service_name", "allowed_origins"]
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Emits an inline secure vault form in the chat thread so the user can submit credentials directly into encrypted storage without pasting secrets into chat.",
        Schema,
        ToolEffect.Write,
        TimeSpan.FromSeconds(15),
        Group: ToolGroups.Vault);

    private sealed record Plan(
        string ServiceName,
        string? Description,
        List<string> AllowedOrigins,
        List<string> Fields,
        string SecretName);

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
            return ToolResult.Fail(error ?? "Could not create vault credential request.", vis);

        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();
        var request = new VaultRequest
        {
            Id = Guid.NewGuid(),
            OrgId = ctx.Org.Value,
            RoomId = ctx.Room.Value,
            ThreadId = ctx.Thread.Value,
            TurnId = ctx.Turn.Value,
            Agent = ctx.Agent.Value,
            TargetPersonId = ctx.Speaker.Value,
            Audience = [.. ctx.Audience.Select(p => p.Value).Order()],
            ServiceName = plan.ServiceName,
            Description = plan.Description,
            AllowedOrigins = plan.AllowedOrigins,
            Fields = plan.Fields,
            SecretName = plan.SecretName,
            Status = VaultRequestStatus.Pending,
            CreatedAt = now,
        };

        var store = services.GetRequiredService<IDocumentStore>();
        var notice = new VaultRequestCreated(request.Id, request.ThreadId);

        var committed = false;
        if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
        {
            await using var outboxScope = scopeFactory.CreateAsyncScope();
            if (outboxScope.ServiceProvider.GetService<IMartenOutbox>() is { } outbox)
            {
                await using var session = store.LightweightSession();
                outbox.Enroll(session);
                VaultRequestStore.StageInsert(session, request);
                await outbox.PublishAsync(notice);
                await session.SaveChangesAsync(ct);
                committed = true;
            }
        }
        if (!committed)
        {
            await using var session = store.LightweightSession();
            VaultRequestStore.StageInsert(session, request);
            await session.SaveChangesAsync(ct);
            if (services.GetService<IMessageBus>() is { } bus)
                await bus.PublishAsync(notice);
        }

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            vault_request_id = request.Id,
            vault_ref = request.Id.ToString("D"),
            secret_name = request.SecretName,
            service_name = request.ServiceName,
            allowed_origins = request.AllowedOrigins,
            fields = request.Fields,
            status = VaultRequestRules.ToWireStatus(request.Status),
            message = "Inline vault form presented in chat. Explain that the credentials are encrypted directly into the user's vault so you never see them, and wait for the user to submit.",
        }, JsonOptions), vis);
    }

    private static async Task<(Plan? Plan, string? Error)> ValidateAndPlanAsync(
        string argumentsJson,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        if (ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Job))
            return (null, "Scheduled jobs cannot prompt for interactive vault credentials.");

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

        var rawServiceName = root.TryGetProperty("service_name", out var snEl) && snEl.ValueKind == JsonValueKind.String
            ? snEl.GetString()
            : null;
        if (!VaultRequestRules.TryNormalizeServiceName(rawServiceName, out var serviceName, out var snError))
            return (null, snError);

        string? description = null;
        if (root.TryGetProperty("description", out var descEl) && descEl.ValueKind != JsonValueKind.Null)
        {
            if (descEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"description\" must be a string.");
            var trimmed = descEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                if (trimmed.Length > VaultRequestRules.MaxDescriptionLength)
                    return (null, $"Parameter \"description\" must be at most {VaultRequestRules.MaxDescriptionLength} characters.");
                description = trimmed;
            }
        }

        if (!root.TryGetProperty("allowed_origins", out var originsEl) || originsEl.ValueKind != JsonValueKind.Array)
            return (null, "Parameter \"allowed_origins\" must be a non-empty array of origin strings.");

        var origins = new List<string>();
        var seenOrigins = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in originsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return (null, "Every entry in \"allowed_origins\" must be a string.");
            if (!VaultOrigin.TryParseAllowedOrigin(item.GetString(), out var canonical, out var originErr))
                return (null, originErr);
            if (seenOrigins.Add(canonical))
                origins.Add(canonical);
        }

        if (origins.Count == 0)
            return (null, "Provide at least one allowed origin in \"allowed_origins\".");
        if (origins.Count > VaultRequestRules.MaxAllowedOrigins)
            return (null, $"At most {VaultRequestRules.MaxAllowedOrigins} allowed origins may be specified.");

        List<string>? rawFields = null;
        if (root.TryGetProperty("fields", out var fieldsEl) && fieldsEl.ValueKind != JsonValueKind.Null)
        {
            if (fieldsEl.ValueKind != JsonValueKind.Array)
                return (null, "Parameter \"fields\" must be an array of field names.");
            rawFields = [];
            foreach (var item in fieldsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    return (null, "Every entry in \"fields\" must be a string.");
                rawFields.Add(item.GetString()!);
            }
        }
        if (!VaultRequestRules.TryNormalizeFields(rawFields, out var fields, out var fieldError))
            return (null, fieldError);

        string? rawSecretName = null;
        if (root.TryGetProperty("secret_name", out var secEl) && secEl.ValueKind != JsonValueKind.Null)
        {
            if (secEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"secret_name\" must be a string.");
            rawSecretName = secEl.GetString();
        }
        if (!VaultRequestRules.TryResolveSecretName(rawSecretName, serviceName, out var secretName, out var secError))
            return (null, secError);

        var vaultStore = services.GetRequiredService<VaultRequestStore>();
        var pendingCount = await vaultStore.CountPendingForThreadAsync(ctx.Thread.Value, ct);
        if (pendingCount >= VaultRequestRules.MaxPendingPerThread)
            return (null, $"At most {VaultRequestRules.MaxPendingPerThread} pending vault requests are allowed per thread.");

        return (new Plan(serviceName, description, origins, fields, secretName), null);
    }
}
