using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Marten;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Mcp;

internal static partial class McpManagementHelpers
{
    public const string Group = "MCP Management";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string[] ForbiddenRawSecretProperties =
    [
        "secret",
        "token",
        "api_key",
        "apiKey",
        "password",
        "env",
    ];

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    public static Visibility ResultVisibility(TurnContext ctx) => Visibility.Of(Workspaces.For(ctx).Scope);

    public static async Task<string?> AuthorizeAdminAsync(TurnContext ctx, IDocumentStore store, CancellationToken ct)
    {
        if (ctx.InitiatedBy.Any(i => i.Kind == InitiatorKind.Job))
            return "Scheduled jobs cannot manage or enable MCP servers.";

        await using var q = store.QuerySession();
        var person = await q.LoadAsync<Person>(ctx.Speaker.Value, ct);
        if (person is null || person.OrgId != ctx.Org.Value || person.Role != OrgRole.Admin)
            return "Only an org admin can perform this action.";

        return null;
    }

    public static bool TryParseObject(string rawJson, out JsonElement root, out string? error)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                root = default;
                error = "Tool arguments must be a JSON object.";
                return false;
            }
            root = doc.RootElement.Clone();
            error = null;
            return true;
        }
        catch (JsonException)
        {
            root = default;
            error = "Tool arguments were not valid JSON.";
            return false;
        }
    }

    public static string? FindForbiddenRawSecretProperty(JsonElement root)
    {
        foreach (var prop in ForbiddenRawSecretProperties)
        {
            if (root.TryGetProperty(prop, out var val) && val.ValueKind != JsonValueKind.Null)
                return prop;
        }
        return null;
    }

    public static bool TryGetOptionalString(JsonElement root, string name, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.String)
        {
            error = $"Parameter \"{name}\" must be a string.";
            return false;
        }
        var trimmed = el.GetString()?.Trim();
        value = string.IsNullOrEmpty(trimmed) ? null : trimmed;
        return true;
    }

    public static bool TryGetOptionalBool(JsonElement root, string name, bool defaultValue, out bool value, out string? error)
    {
        value = defaultValue;
        error = null;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"Parameter \"{name}\" must be a boolean.";
            return false;
        }
        value = el.GetBoolean();
        return true;
    }

    public static bool TryGetOptionalInt(JsonElement root, string name, int defaultValue, int min, int max, out int value, out string? error)
    {
        value = defaultValue;
        error = null;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var parsed))
        {
            error = $"Parameter \"{name}\" must be an integer.";
            return false;
        }
        value = Math.Clamp(parsed, min, max);
        return true;
    }

    public static bool TryGetOptionalStringList(JsonElement root, string name, out List<string> values, out string? error)
    {
        values = [];
        error = null;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.Array)
        {
            error = $"Parameter \"{name}\" must be an array of strings.";
            return false;
        }
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                error = $"Every item in \"{name}\" must be a string.";
                return false;
            }
            var s = item.GetString();
            if (s is not null)
                values.Add(s);
        }
        return true;
    }

    public static bool TryGetOptionalStringMap(
        JsonElement root,
        string name,
        out Dictionary<string, string> values,
        out string? error,
        bool allowEmpty = false)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return true;
        if (el.ValueKind != JsonValueKind.Object)
        {
            error = $"Parameter \"{name}\" must be a JSON object mapping strings to strings.";
            return false;
        }
        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String
                || (!allowEmpty && string.IsNullOrWhiteSpace(prop.Value.GetString())))
            {
                error = allowEmpty
                    ? $"Entry \"{prop.Name}\" in \"{name}\" must be a string."
                    : $"Entry \"{prop.Name}\" in \"{name}\" must name a saved secret in Settings → Secrets.";
                return false;
            }
            var raw = prop.Value.GetString()!;
            values[prop.Name] = allowEmpty ? raw : raw.Trim();
        }
        return true;
    }

    public static bool TryResolveSlug(string? rawSlug, string name, out string slug, out string? error)
    {
        if (!string.IsNullOrWhiteSpace(rawSlug))
            return McpRules.TryNormalizeSlug(rawSlug, out slug!, out error);

        var cleaned = NonSlugChars().Replace(name.Trim().ToLowerInvariant(), "_").Trim('_');
        if (cleaned.Length > McpRules.MaxSlugLength)
            cleaned = cleaned[..McpRules.MaxSlugLength].TrimEnd('_');
        if (cleaned.Length == 0 || !char.IsAsciiLetterLower(cleaned[0]))
            cleaned = $"mcp_{cleaned}";
        if (cleaned.Length > McpRules.MaxSlugLength)
            cleaned = cleaned[..McpRules.MaxSlugLength].TrimEnd('_');

        return McpRules.TryNormalizeSlug(cleaned, out slug!, out error);
    }

    [GeneratedRegex(@"[^a-z0-9_]+")]
    private static partial Regex NonSlugChars();
}

/// <summary>
/// <c>mcp_search_registry</c>: searches built-in curated entries and the official MCP Registry for candidate MCP servers.
/// </summary>
public sealed class McpSearchRegistryTool : ITool
{
    public const string Name = "mcp_search_registry";

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "query": {
              "type": "string",
              "description": "Keywords or server name to search for (leave empty to browse featured entries)."
            },
            "limit": {
              "type": "integer",
              "minimum": 1,
              "maximum": 25,
              "description": "Maximum number of results to return (1–25, default 10)."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Search the built-in MCP catalog and official MCP Registry for servers you can register with mcp_register_server.",
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(15),
        Group: McpManagementHelpers.Group);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = McpManagementHelpers.ResultVisibility(ctx);
        if (!McpManagementHelpers.TryParseObject(call.ArgumentsJson, out var root, out var parseErr))
            return ToolResult.Fail(parseErr!, vis);
        if (!McpManagementHelpers.TryGetOptionalString(root, "query", out var query, out var qErr))
            return ToolResult.Fail(qErr!, vis);
        if (!McpManagementHelpers.TryGetOptionalInt(root, "limit", 10, 1, 25, out var limit, out var limitErr))
            return ToolResult.Fail(limitErr!, vis);

        var client = services.GetRequiredService<IMcpRegistryClient>();
        var result = await client.SearchAsync(query, limit, ct);
        return ToolResult.Ok(McpManagementHelpers.Serialize(result), vis);
    }
}

/// <summary>
/// <c>mcp_register_server</c>: registers or updates an org-level MCP server (HTTP or sandboxed stdio) using only saved
/// Settings → Secrets names for credentials, always requiring a single-call admin approval.
/// </summary>
public sealed class McpRegisterServerTool : ITool
{
    public const string Name = "mcp_register_server";

    private const string Schema = """
        {
          "type": "object",
          "required": ["name"],
          "properties": {
            "name": {
              "type": "string",
              "description": "Display name for the MCP server."
            },
            "slug": {
              "type": "string",
              "description": "Optional short tool-prefix identifier (2–20 lowercase letters, digits, underscores). Derived from name if omitted."
            },
            "transport": {
              "type": "string",
              "enum": ["http", "stdio"],
              "description": "Transport type: http (remote MCP URL) or stdio (command run inside an isolated sandbox). Defaults to http."
            },
            "trust": {
              "type": "string",
              "enum": ["trusted", "untrusted"],
              "description": "Trust policy: trusted (follow tool read/write hints) or untrusted (require per-call human approval for every tool, including reads). Defaults to trusted."
            },
            "url": {
              "type": "string",
              "description": "HTTP/HTTPS endpoint URL (required when transport is http)."
            },
            "auth_kind": {
              "type": "string",
              "enum": ["none", "bearer", "header"],
              "description": "HTTP auth mode (default none)."
            },
            "auth_header_name": {
              "type": "string",
              "description": "Custom HTTP header name when auth_kind is header."
            },
            "secret_name": {
              "type": "string",
              "description": "Name of an existing secret saved in Settings → Secrets for bearer/header auth. Never pass raw tokens."
            },
            "command": {
              "type": "string",
              "description": "Command executable inside the sandbox, e.g. npx or uvx (required when transport is stdio)."
            },
            "args": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Command arguments for stdio transport."
            },
            "plain_env": {
              "type": "object",
              "additionalProperties": { "type": "string" },
              "description": "Non-secret config env vars for stdio transport (e.g. SQLITE_PATH, PORT). Never pass tokens or passwords here."
            },
            "env_secret_map": {
              "type": "object",
              "additionalProperties": { "type": "string" },
              "description": "Map of uppercase ENV_VAR_NAME to an existing secret name in Settings → Secrets for stdio transport. Never pass raw tokens."
            },
            "enabled": {
              "type": "boolean",
              "description": "Whether the server is enabled after registration (default true)."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Register or update an org MCP server (http or sandboxed stdio) and discover its tools. Admin approval required; pass saved secret names only, never raw tokens.",
        Schema,
        ToolEffect.Destructive,
        ToolLimits.Ordinary,
        Group: McpManagementHelpers.Group);

    private sealed record ValidatedRegistration(
        string Name,
        string Slug,
        McpTransportKind Transport,
        bool Enabled,
        McpTrustLevel? Trust,
        Uri? Url,
        McpAuthKind AuthKind,
        string? AuthHeaderName,
        string? SecretName,
        string? HttpSecretValue,
        string? Command,
        List<string> Args,
        Dictionary<string, string> PlainEnv,
        Dictionary<string, string> EnvSecretNames,
        Dictionary<string, string?> EnvUpdates,
        McpServer? Existing);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        var detail = plan!.Transport == McpTransportKind.Http
            ? $"URL: {plan.Url}" + (plan.AuthKind == McpAuthKind.None
                ? "\nAuth: none"
                : plan.SecretName is not null
                    ? $"\nAuth: {plan.AuthKind} using saved secret \"{plan.SecretName}\""
                    : $"\nAuth: {plan.AuthKind} (reusing existing server secret)")
            : $"Command: {plan.Command} {string.Join(' ', plan.Args)}".TrimEnd()
                + (plan.PlainEnv.Count > 0
                    ? "\nPlain env: " + string.Join(", ", plan.PlainEnv.Select(kv => $"{kv.Key}={kv.Value}"))
                    : "")
                + (plan.EnvSecretNames.Count > 0
                    ? "\nEnv secrets: " + string.Join(", ", plan.EnvSecretNames.Select(kv => $"{kv.Key} ← \"{kv.Value}\""))
                    : "");

        var action = plan.Existing is null ? "Register" : "Update";
        var reason = $"{action} MCP server \"{plan.Name}\" (slug: {plan.Slug}, transport: {McpRules.ToWireTransportKind(plan.Transport)}, enabled: {(plan.Enabled ? "yes" : "no")})\n{detail}";
        return new ApprovalNeed(reason, Scope.Org(ctx.Org));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = McpManagementHelpers.ResultVisibility(ctx);
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ToolResult.Fail(failure, vis);

        var store = services.GetRequiredService<McpServerStore>();
        var db = services.GetRequiredService<IDocumentStore>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();

        if (plan!.Transport == McpTransportKind.Stdio)
            return await RegisterStdioAsync(plan, ctx, store, db, services, now, vis, ct);

        return await RegisterHttpAsync(plan, ctx, store, db, services, now, vis, ct);
    }

    private static async Task<ToolResult> RegisterHttpAsync(
        ValidatedRegistration plan,
        TurnContext ctx,
        McpServerStore store,
        IDocumentStore db,
        IServiceProvider services,
        DateTimeOffset now,
        Visibility vis,
        CancellationToken ct)
    {
        var uri = plan.Url!;
        if (!Origin.TryParse(uri.GetLeftPart(UriPartial.Authority), out var origin))
            return ToolResult.Fail("Enter a valid http or https URL.", vis);

        var destinations = services.GetRequiredService<InternalDestinations>();
        var resolver = services.GetRequiredService<IHostResolver>();
        var floor = services.GetRequiredService<GuardFloor>();
        var mcpClient = services.GetRequiredService<IMcpClient>();

        var listed = new List<ApprovedDestination>();
        InternalDestination? newDest = null;
        DestinationAudit? audit = null;

        if (await destinations.FindAsync(ctx.Org, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } existingDest)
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
                    return ToolResult.Fail(Reach.Says(refused.Why, origin.Host, origin.Port), vis);
                case ReachVerdict.Internal internalReach:
                    newDest = InternalDestination.Of(ctx.Org.Value, origin.Host, origin.Port, internalReach, ctx.Speaker.Value, now);
                    audit = DestinationAudit.Of(ctx.Org.Value, DestinationAuditKind.Allowed, ctx.Speaker.Value, newDest.Host, newDest.Port, now);
                    listed.Add(ApprovedDestination.Of(newDest));
                    break;
            }
        }

        McpSyncResult syncResult;
        try
        {
            syncResult = await mcpClient.DiscoverToolsAsync(
                plan.Slug, plan.Name, uri, plan.AuthKind, plan.AuthHeaderName, plan.HttpSecretValue, listed, ct);
        }
        catch (Exception ex) when (ex is McpClientException or HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return ToolResult.Fail($"Could not connect to MCP server: {ex.Message}", vis);
        }

        McpServerStore.PreparedUpsert prepared;
        try
        {
            prepared = await store.PrepareUpsertAsync(
                ctx.Org, plan.Slug, plan.Name, uri.ToString(), plan.AuthKind, plan.AuthHeaderName,
                plan.HttpSecretValue, plan.Enabled, syncResult.Tools, now, ct, plan.Trust);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return ToolResult.Fail(ex.Message, vis);
        }

        await using var session = db.LightweightSession();
        prepared.Execute(session);
        if (newDest is not null) session.Insert(newDest);
        if (audit is not null) session.Insert(audit);
        await session.SaveChangesAsync(ct);

        return ToolResult.Ok(FormatRegisteredSummary(prepared.Server), vis);
    }

    private static async Task<ToolResult> RegisterStdioAsync(
        ValidatedRegistration plan,
        TurnContext ctx,
        McpServerStore store,
        IDocumentStore db,
        IServiceProvider services,
        DateTimeOffset now,
        Visibility vis,
        CancellationToken ct)
    {
        var stdioClient = services.GetRequiredService<IMcpStdioClient>();
        IReadOnlyDictionary<string, string> resolvedEnv;
        try
        {
            resolvedEnv = await store.ResolveStdioEnvForCheckAsync(plan.Existing, plan.EnvUpdates, ct);
        }
        catch (ArgumentException ex)
        {
            return ToolResult.Fail(ex.Message, vis);
        }

        McpSyncResult syncResult;
        try
        {
            syncResult = await stdioClient.DiscoverToolsAsync(ctx.Org, plan.Slug, plan.Command!, plan.Args, resolvedEnv, ct, plan.PlainEnv);
        }
        catch (McpClientException ex)
        {
            return ToolResult.Fail($"Could not start or query MCP server: {ex.Message}", vis);
        }

        McpServerStore.PreparedUpsert prepared;
        try
        {
            prepared = await store.PrepareStdioUpsertAsync(
                ctx.Org, plan.Slug, plan.Name, plan.Command!, plan.Args, plan.EnvUpdates, plan.Enabled, syncResult.Tools, now, ct, plan.PlainEnv, plan.Trust);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return ToolResult.Fail(ex.Message, vis);
        }

        await using var session = db.LightweightSession();
        prepared.Execute(session);
        await session.SaveChangesAsync(ct);
        await stdioClient.EvictAsync(ctx.Org, plan.Slug, ct);

        return ToolResult.Ok(FormatRegisteredSummary(prepared.Server), vis);
    }

    private static string FormatRegisteredSummary(McpServer server) =>
        McpManagementHelpers.Serialize(new
        {
            slug = server.Slug,
            name = server.Name,
            transport = McpRules.ToWireTransportKind(server.Transport),
            enabled = server.Enabled,
            toolCount = server.Tools.Count,
            tools = server.Tools.Select(t => new
            {
                toolName = t.ToolName,
                remoteName = t.RemoteName,
                effect = t.Effect.ToString(),
                description = t.Description,
            }).ToList(),
        });

    private static async Task<(ValidatedRegistration? Plan, string? Error)> ValidateAsync(
        string argsJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<IDocumentStore>();
        if (await McpManagementHelpers.AuthorizeAdminAsync(ctx, db, ct) is { } authErr)
            return (null, authErr);

        if (!McpManagementHelpers.TryParseObject(argsJson, out var root, out var parseErr))
            return (null, parseErr);

        if (McpManagementHelpers.FindForbiddenRawSecretProperty(root) is { } badProp)
            return (null, $"Never pass raw secret values via \"{badProp}\". Ask an admin to save credentials in Settings → Secrets and pass secret_name or env_secret_map instead.");

        if (!McpManagementHelpers.TryGetOptionalString(root, "name", out var rawName, out var nameErr) || rawName is null)
            return (null, nameErr ?? "Parameter \"name\" is required.");
        if (rawName.Length > McpRules.MaxNameLength)
            return (null, $"Name must be at most {McpRules.MaxNameLength} characters.");

        if (!McpManagementHelpers.TryGetOptionalString(root, "slug", out var rawSlug, out var slugArgErr))
            return (null, slugArgErr);
        if (!McpManagementHelpers.TryResolveSlug(rawSlug, rawName, out var slug, out var slugErr))
            return (null, slugErr);

        if (!McpManagementHelpers.TryGetOptionalString(root, "transport", out var rawTransport, out var trErr))
            return (null, trErr);
        if (!McpRules.TryParseTransportKind(rawTransport, out var transport))
            return (null, "Transport must be \"http\" or \"stdio\".");

        if (!McpManagementHelpers.TryGetOptionalBool(root, "enabled", true, out var enabled, out var enErr))
            return (null, enErr);

        McpTrustLevel? trust = null;
        if (root.TryGetProperty("trust", out var trustProp) && trustProp.ValueKind != JsonValueKind.Null)
        {
            if (trustProp.ValueKind != JsonValueKind.String || !McpRules.TryParseTrustLevel(trustProp.GetString(), out var parsedTrust))
                return (null, "Trust must be \"trusted\" or \"untrusted\".");
            trust = parsedTrust;
        }

        var mcpStore = services.GetRequiredService<McpServerStore>();
        var secretStore = services.GetRequiredService<UserSecretStore>();
        var existing = await mcpStore.FindBySlugAsync(ctx.Org, slug, ct);

        if (transport == McpTransportKind.Http)
        {
            if (!McpManagementHelpers.TryGetOptionalString(root, "url", out var rawUrl, out var urlArgErr))
                return (null, urlArgErr);
            if (!McpRules.TryNormalizeUrl(rawUrl, out var uri, out var urlErr))
                return (null, urlErr);

            if (!McpManagementHelpers.TryGetOptionalString(root, "auth_kind", out var rawAuth, out var authKindErr))
                return (null, authKindErr);
            if (!McpRules.TryParseAuthKind(rawAuth, out var authKind))
                return (null, "auth_kind must be \"none\", \"bearer\", or \"header\".");

            string? headerName = null;
            if (authKind == McpAuthKind.Header)
            {
                if (!McpManagementHelpers.TryGetOptionalString(root, "auth_header_name", out var rawHdr, out var hdrArgErr))
                    return (null, hdrArgErr);
                if (!McpRules.TryValidateHeaderName(rawHdr, out headerName, out var hdrErr))
                    return (null, hdrErr);
            }

            if (!McpManagementHelpers.TryGetOptionalString(root, "secret_name", out var secretName, out var secArgErr))
                return (null, secArgErr);

            string? secretValue = null;
            if (authKind != McpAuthKind.None)
            {
                if (secretName is not null)
                {
                    var (opened, missingReason) = await secretStore.TryOpenSecretValueAsync(ctx.Org, ctx.Speaker, secretName, ct);
                    if (opened is null)
                        return (null, missingReason ?? $"Saved secret \"{secretName}\" could not be opened.");
                    secretValue = opened;
                }
                else if (existing is { Transport: McpTransportKind.Http, SecretBlobId: not null })
                {
                    secretValue = await mcpStore.OpenSecretAsync(existing, ct);
                    if (secretValue is null)
                        return (null, "The existing server auth secret could not be read; pass secret_name referencing a saved secret.");
                }
                else
                {
                    return (null, $"Server auth \"{authKind}\" requires secret_name referencing a saved secret in Settings → Secrets.");
                }
            }

            return (new ValidatedRegistration(
                rawName, slug, McpTransportKind.Http, enabled, trust, uri, authKind, headerName, secretName, secretValue,
                null, [], [], [], [], existing), null);
        }

        if (!McpManagementHelpers.TryGetOptionalString(root, "command", out var rawCmd, out var cmdArgErr))
            return (null, cmdArgErr);
        if (!McpRules.TryValidateCommand(rawCmd, out var command, out var cmdErr))
            return (null, cmdErr);

        if (!McpManagementHelpers.TryGetOptionalStringList(root, "args", out var rawArgs, out var argsArgErr))
            return (null, argsArgErr);
        if (!McpRules.TryValidateArgs(rawArgs, out var args, out var argsErr))
            return (null, argsErr);

        if (!McpManagementHelpers.TryGetOptionalStringMap(root, "plain_env", out var rawPlainEnv, out var plainMapErr, allowEmpty: true))
            return (null, plainMapErr);

        if (!McpManagementHelpers.TryGetOptionalStringMap(root, "env_secret_map", out var envSecretMap, out var envMapErr))
            return (null, envMapErr);

        var envUpdates = new Dictionary<string, string?>(StringComparer.Ordinal);
        var cleanSecretNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawKey, secretRef) in envSecretMap)
        {
            if (!McpRules.TryValidateEnvKey(rawKey, out var cleanKey, out var keyErr))
                return (null, keyErr);
            var (opened, missingReason) = await secretStore.TryOpenSecretValueAsync(ctx.Org, ctx.Speaker, secretRef, ct);
            if (opened is null)
                return (null, missingReason ?? $"Saved secret \"{secretRef}\" for {cleanKey} could not be opened.");
            if (!envUpdates.TryAdd(cleanKey, opened))
                return (null, $"Duplicate environment variable \"{cleanKey}\".");
            cleanSecretNames[cleanKey] = secretRef;
        }

        var plainEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawKey, rawVal) in rawPlainEnv)
        {
            if (!McpRules.TryValidateEnvKey(rawKey, out var cleanKey, out var keyErr))
                return (null, keyErr);
            if (McpRules.LooksLikeSecretEnvKey(cleanKey))
                return (null, $"Environment variable \"{cleanKey}\" looks like a secret. Pass it in env_secret_map referencing Settings → Secrets instead of plain_env.");
            if (rawVal.Contains('\0', StringComparison.Ordinal) || System.Text.Encoding.UTF8.GetByteCount(rawVal) > McpRules.MaxEnvValueBytes)
                return (null, $"Environment variable \"{cleanKey}\" is invalid or exceeds {McpRules.MaxEnvValueBytes} bytes.");
            if (envUpdates.ContainsKey(cleanKey) || !plainEnv.TryAdd(cleanKey, rawVal))
                return (null, $"Duplicate environment variable \"{cleanKey}\".");
        }

        if (envUpdates.Count + plainEnv.Count > McpRules.MaxEnvVars)
            return (null, $"At most {McpRules.MaxEnvVars} environment variables are allowed.");

        return (new ValidatedRegistration(
            rawName, slug, McpTransportKind.Stdio, enabled, trust, null, McpAuthKind.None, null, null, null,
            command, args, plainEnv, cleanSecretNames, envUpdates, existing), null);
    }

    private static async Task<IPAddress[]> ResolveAddressesAsync(IHostResolver resolver, string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return [literal];
        try { return await resolver.ResolveAsync(host, ct); }
        catch (SocketException) { return []; }
    }
}

/// <summary>
/// <c>mcp_enable_tools</c>: enables tools from an existing org MCP server on the calling agent (or a named agent),
/// always requiring single-call admin approval.
/// </summary>
public sealed class McpEnableToolsTool : ITool
{
    public const string Name = "mcp_enable_tools";

    private const string Schema = """
        {
          "type": "object",
          "required": ["server_slug"],
          "properties": {
            "server_slug": {
              "type": "string",
              "description": "Slug of the registered MCP server whose tools should be enabled."
            },
            "tool_names": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Optional list of specific tool names (either full mcp_<slug>_<tool> names or remote tool names). Omit or leave empty to enable all discovered tools from the server."
            },
            "agent_id": {
              "type": "string",
              "description": "Optional agent ID to grant the tools to; defaults to the current agent."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Enable tools from a registered MCP server on this agent (or another org agent) so they are available on the next step. Admin approval required.",
        Schema,
        ToolEffect.Destructive,
        TimeSpan.FromSeconds(30),
        Group: McpManagementHelpers.Group);

    private sealed record ValidatedEnable(
        McpServer Server,
        AgentDefinition Agent,
        List<string> ResolvedToolNames,
        List<string> ToolsToAdd);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        var targetNames = plan!.ToolsToAdd.Count > 0 ? plan.ToolsToAdd : plan.ResolvedToolNames;
        var summary = targetNames.Count == 0 ? "(none)" : string.Join(", ", targetNames);
        var reason = $"Enable {plan.ResolvedToolNames.Count} tool(s) from MCP server \"{plan.Server.Name}\" ({plan.Server.Slug}) for agent {plan.Agent.DisplayName} ({plan.Agent.Id}):\n{summary}";
        return new ApprovalNeed(reason, Scope.Org(ctx.Org));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = McpManagementHelpers.ResultVisibility(ctx);
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ToolResult.Fail(failure, vis);

        var db = services.GetRequiredService<IDocumentStore>();
        await using var session = db.LightweightSession();
        var agent = await session.LoadAsync<AgentDefinition>(plan!.Agent.Id, ct);
        if (agent is null || agent.OrgId != ctx.Org.Value)
            return ToolResult.Fail($"Agent \"{plan.Agent.Id}\" was not found in this org.", vis);

        var existing = agent.Tools.ToHashSet(StringComparer.Ordinal);
        var added = plan.ResolvedToolNames.Where(t => !existing.Contains(t)).ToList();
        var alreadyEnabled = plan.ResolvedToolNames.Where(t => existing.Contains(t)).ToList();

        if (added.Count > 0)
        {
            agent.Tools = [.. agent.Tools.Concat(added).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal)];
            session.Store(agent);
            await session.SaveChangesAsync(ct);
        }

        return ToolResult.Ok(McpManagementHelpers.Serialize(new
        {
            agentId = agent.Id,
            serverSlug = plan.Server.Slug,
            added,
            alreadyEnabled,
            totalTools = agent.Tools.Count,
        }), vis);
    }

    private static async Task<(ValidatedEnable? Plan, string? Error)> ValidateAsync(
        string argsJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<IDocumentStore>();
        if (await McpManagementHelpers.AuthorizeAdminAsync(ctx, db, ct) is { } authErr)
            return (null, authErr);

        if (!McpManagementHelpers.TryParseObject(argsJson, out var root, out var parseErr))
            return (null, parseErr);

        if (!McpManagementHelpers.TryGetOptionalString(root, "server_slug", out var rawSlug, out var slugArgErr) || rawSlug is null)
            return (null, slugArgErr ?? "Parameter \"server_slug\" is required.");
        if (!McpRules.TryNormalizeSlug(rawSlug, out var slug, out var slugErr))
            return (null, slugErr);

        if (!McpManagementHelpers.TryGetOptionalStringList(root, "tool_names", out var requestedNames, out var namesErr))
            return (null, namesErr);

        if (!McpManagementHelpers.TryGetOptionalString(root, "agent_id", out var rawAgentId, out var agentArgErr))
            return (null, agentArgErr);
        var targetAgentId = rawAgentId ?? ctx.Agent.Value;

        var mcpStore = services.GetRequiredService<McpServerStore>();
        var server = await mcpStore.FindBySlugAsync(ctx.Org, slug, ct);
        if (server is null)
            return (null, $"No MCP server with slug \"{slug}\" is registered.");
        if (!server.Enabled)
            return (null, $"MCP server \"{server.Name}\" ({slug}) is currently disabled.");
        if (server.Tools.Count == 0)
            return (null, $"MCP server \"{server.Name}\" ({slug}) has no discovered tools.");

        await using var q = db.QuerySession();
        var agent = await q.LoadAsync<AgentDefinition>(targetAgentId, ct);
        if (agent is null || agent.OrgId != ctx.Org.Value)
            return (null, $"Agent \"{targetAgentId}\" was not found in this org.");

        List<string> resolved;
        if (requestedNames.Count == 0)
        {
            resolved = [.. server.EnabledModelTools().Select(t => t.ToolName).Distinct(StringComparer.Ordinal)];
            if (resolved.Count == 0)
                return (null, $"All model-callable tools on MCP server \"{server.Name}\" ({slug}) are currently disabled. Enable at least one in Admin → Integrations first.");
        }
        else
        {
            var resolvedSet = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var req in requestedNames)
            {
                var trimmed = req.Trim();
                var spec = server.Tools.FirstOrDefault(t =>
                    string.Equals(t.ToolName, trimmed, StringComparison.Ordinal)
                    || string.Equals(t.RemoteName, trimmed, StringComparison.Ordinal));
                if (spec is null)
                    return (null, $"Tool \"{trimmed}\" is not offered by MCP server \"{server.Slug}\".");
                if (!server.IsToolEnabled(spec.RemoteName))
                    return (null, $"MCP tool \"{spec.RemoteName}\" is currently disabled on server \"{server.Slug}\". Enable it in Admin → Integrations first.");
                if (!spec.ModelVisible)
                    return (null, $"MCP tool \"{spec.RemoteName}\" on server \"{server.Slug}\" is restricted to interactive app requests and cannot be assigned to an agent.");
                if (seen.Add(spec.ToolName))
                    resolvedSet.Add(spec.ToolName);
            }
            resolved = resolvedSet;
        }

        var existingTools = agent.Tools.ToHashSet(StringComparer.Ordinal);
        var toAdd = resolved.Where(t => !existingTools.Contains(t)).ToList();
        return (new ValidatedEnable(server, agent, resolved, toAdd), null);
    }
}
