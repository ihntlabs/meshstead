using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>ssh_key_generate</c>: generates a fresh Ed25519 SSH keypair for the speaker in a private chat,
/// sealing the private key in <see cref="UserSecretStore"/> and returning ONLY the public key line and
/// an <c>authorized_keys</c> setup command so the agent can guide the user through host onboarding.
/// Private key material never enters the workspace or chat.
/// </summary>
public sealed class SshKeyGenerateTool : ITool
{
    public const string Name = "ssh_key_generate";
    public const string JobRefusal = "Scheduled jobs cannot generate or rotate SSH keys.";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Generates a new Ed25519 SSH keypair saved in the user's Settings → Secrets (private chat only). "
        + "The private key stays sealed on the server and never enters the workspace or chat; returns only the public key line "
        + "and an authorized_keys command for the user to paste on the target host.",
        """{"type":"object","properties":{"name":{"type":"string","description":"Saved secret name (e.g. HOMELAB_SSH or PROXMOX_SSH; must match ^[A-Z][A-Z0-9_]{1,53}$ and not start with SSH_)."},"username":{"type":"string","description":"Optional default SSH username for this key (e.g. root or jeff)."},"description":{"type":"string","description":"Optional short description shown in Settings → Secrets (e.g. Homelab Proxmox & Linux servers)."},"rotate":{"type":"boolean","description":"Set true to replace an existing secret of the same name. Defaults to false."}},"required":["name"]}""",
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: ToolGroups.Workspace);

    private sealed record Asked(string Name, string? Username, string Description, bool Rotate);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (asked, failure, exists) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        var userText = string.IsNullOrWhiteSpace(asked!.Username) ? "" : $" (default user: {asked.Username})";
        var reason = exists
            ? $"Rotate (replace) existing SSH key secret \"{asked.Name}\"{userText} with a fresh Ed25519 keypair in Settings → Secrets. The old key will be overwritten."
            : $"Generate a new Ed25519 SSH key secret \"{asked.Name}\"{userText} in Settings → Secrets. The private key stays sealed on the server; only the public key will be returned in chat.";

        if (exists || asked.Rotate)
            return new ApprovalNeed(reason, Scope.Person(ctx.Speaker));

        return new ApprovalNeed(reason, Scope.Person(ctx.Speaker))
        {
            TurnKey = "ssh-keygen:create",
            TurnLabel = "Generate new sealed SSH keypairs in this reply",
        };
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Workspaces.For(ctx).Scope);
        var (asked, failure, _) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ToolResult.Fail(failure, vis);

        var store = services.GetRequiredService<UserSecretStore>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var saved = await store.GenerateSshKeyAsync(
            ctx.Org, ctx.Speaker, asked!.Name, asked.Description, asked.Username, now, ct);

        var pub = saved.PublicKey ?? "";
        var installHint = string.IsNullOrEmpty(pub)
            ? null
            : $"mkdir -p ~/.ssh && chmod 700 ~/.ssh && echo '{pub}' >> ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys";

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            name = saved.Name,
            username = saved.Username,
            description = saved.Description,
            public_key = pub,
            install_hint = installHint,
        }), vis);
    }

    private static async Task<(Asked? Asked, string? Failure, bool Exists)> ValidateAsync(
        string argumentsJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (Initiators.ByJob(ctx.InitiatedBy))
            return (null, JobRefusal, false);

        var workspace = Workspaces.For(ctx);
        var own = workspace.Scope.Kind == ScopeKind.Person && ctx.Audience.Count == 1 && ctx.Audience.Contains(ctx.Speaker);
        if (!own)
            return (null, CommandRun.SharedRoomSecretsRefusal, false);

        var keyPresent = services.GetRequiredService<SecretKey>().Present;
        if (!keyPresent)
            return (null, "Secrets are not configured on this server.", false);

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (null, "Tool arguments must be a JSON object.", false);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return (null, "Tool arguments were not valid JSON.", false);
        }

        if (!root.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
            return (null, "Parameter \"name\" is required (for example, HOMELAB_SSH).", false);
        if (!UserSecretRules.TryNormalizeName(nameEl.GetString(), out var normalized, out var nameError))
            return (null, nameError, false);

        string? username = null;
        if (root.TryGetProperty("username", out var userEl) && userEl.ValueKind != JsonValueKind.Null)
        {
            if (userEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"username\" must be a string.", false);
            var trimmedUser = userEl.GetString()?.Trim();
            if (!string.IsNullOrEmpty(trimmedUser))
            {
                if (trimmedUser.Length > UserSecretRules.MaxUsernameLength)
                    return (null, $"Username must be at most {UserSecretRules.MaxUsernameLength} characters.", false);
                username = trimmedUser;
            }
        }

        var description = "";
        if (root.TryGetProperty("description", out var descEl) && descEl.ValueKind != JsonValueKind.Null)
        {
            if (descEl.ValueKind != JsonValueKind.String)
                return (null, "Parameter \"description\" must be a string.", false);
            var trimmedDesc = descEl.GetString()?.Trim() ?? "";
            if (trimmedDesc.Length > UserSecretRules.MaxDescriptionLength)
                return (null, $"Description must be at most {UserSecretRules.MaxDescriptionLength} characters.", false);
            description = trimmedDesc;
        }

        var rotate = false;
        if (root.TryGetProperty("rotate", out var rotEl) && rotEl.ValueKind != JsonValueKind.Null)
        {
            if (rotEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return (null, "Parameter \"rotate\" must be true or false.", false);
            rotate = rotEl.GetBoolean();
        }

        var store = services.GetRequiredService<UserSecretStore>();
        var existing = await store.FindAsync(ctx.Org, ctx.Speaker, normalized, ct);
        if (existing is not null && !rotate)
        {
            return (null,
                $"A saved secret named \"{normalized}\" already exists. Use \"{normalized}\" directly, or pass rotate: true to replace it.",
                true);
        }

        return (new Asked(normalized, username, description, rotate), null, existing is not null);
    }
}
