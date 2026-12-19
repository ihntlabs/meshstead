using System.Text.Json;
using System.Text.Json.Nodes;
using Marten;
using Meshstead.Artifacts;
using Meshstead.BrowserProfiles;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>browser</c>: built-in Chromium browser tool backed by Playwright MCP running inside the conversation's
/// sandbox workspace on its live virtual desktop (<c>DISPLAY=:99</c>). Every screenshot returned by the browser
/// is attached automatically to the chat, and users can watch or take control of the browser live via the Screen drawer.
/// </summary>
public sealed class BrowserTool : ITool
{
    public const string Name = "browser";
    public const string BuiltInSlug = "builtin_browser";
    public const string WrapperCommand = "/usr/local/bin/meshstead-browser-mcp";

    private static readonly IReadOnlyDictionary<string, string> EmptyEnv = new Dictionary<string, string>(StringComparer.Ordinal);

    public static McpServer BuiltInServer(OrgId org) => ServerFor(org, scope: null);

    public static McpServer ServerFor(OrgId org, BrowserProfileScope? scope) => new()
    {
        Id = Guid.Empty,
        OrgId = org.Value,
        Slug = scope?.ServerSlug ?? BuiltInSlug,
        Name = scope?.ScopeKind switch
        {
            BrowserProfileScopeKind.Personal => "Built-in Browser (Personal Profile)",
            BrowserProfileScopeKind.Job => "Built-in Browser (Job Profile)",
            _ => "Built-in Browser",
        },
        Transport = McpTransportKind.Stdio,
        Command = WrapperCommand,
        Args = [],
        Enabled = true,
    };

    public ToolDefinition Definition { get; } = new(
        Name,
        "Controls the built-in Chromium browser inside your workspace desktop (DISPLAY=:99). Use `navigate` to open a URL, " +
        "`snapshot` to inspect interactive element refs, `click`/`type`/`fill_form`/`press_key`/`select_option` to interact, " +
        "`screenshot` to capture and automatically attach a PNG in chat, `share_screen` to open and share your live desktop screen in chat so the user can watch or take control, " +
        "and `save_profile`/`clear_profile` in private 1:1 chats or private scheduled jobs to persist or wipe an encrypted durable browser session.",
        """
        {
          "type": "object",
          "properties": {
            "action": {
              "type": "string",
              "enum": ["navigate", "snapshot", "screenshot", "share_screen", "click", "type", "fill_form", "press_key", "select_option", "hover", "wait_for", "tabs", "navigate_back", "evaluate", "run_code", "save_profile", "clear_profile", "close"],
              "description": "Browser action to perform."
            },
            "url": { "type": "string", "description": "URL for navigate." },
            "ref": { "type": "string", "description": "Target element ref from snapshot." },
            "element": { "type": "string", "description": "Human-readable element description for click/type/hover/select_option." },
            "text": { "type": "string", "description": "Text to type or wait_for." },
            "submit": { "type": "boolean", "description": "Whether to press Enter after typing." },
            "fields": { "type": "array", "description": "Form fields array for fill_form." },
            "key": { "type": "string", "description": "Key name for press_key (e.g. Enter, Tab, Escape)." },
            "values": { "type": "array", "items": { "type": "string" }, "description": "Option values for select_option." },
            "time": { "type": "number", "description": "Seconds to wait for wait_for." },
            "text_gone": { "type": "string", "description": "Text to wait until gone for wait_for." },
            "full_page": { "type": "boolean", "description": "Capture full scrollable page for screenshot." },
            "code": { "type": "string", "description": "Playwright JS async function for run_code." },
            "function": { "type": "string", "description": "JS function for evaluate." },
            "tab_action": { "type": "string", "enum": ["list", "new", "close", "select"], "description": "Action for tabs." },
            "index": { "type": "integer", "description": "Zero-based tab index for tabs." },
            "title": { "type": "string", "description": "Short label for share_screen (e.g. 'Live Desktop Screen')." },
            "interactive": { "type": "boolean", "description": "For share_screen: set true when asking the user to take control (login/CAPTCHA)." },
            "args": { "type": "object", "description": "Optional raw Playwright MCP arguments object." }
          },
          "required": ["action"]
        }
        """,
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: ToolGroups.Workspace);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var workspace = Workspaces.For(ctx);
        var visibility = Visibility.Of(workspace.Scope);
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
            return ToolResult.Fail("The arguments were not a JSON object.", visibility);

        var action = root.TryGetProperty("action", out var actEl) && actEl.ValueKind == JsonValueKind.String
            ? actEl.GetString()?.Trim()
            : null;

        if (string.Equals(action, "share_screen", StringComparison.Ordinal))
        {
            return await ShareScreenAsync(root, ctx, workspace, services, visibility, ct);
        }

        var profileScope = await ResolveProfileScopeIfAvailableAsync(ctx, services, ct);
        var sessionManager = services.GetService<BrowserProfileSessionManager>();
        var profileStore = services.GetService<BrowserProfileStore>();

        if (string.Equals(action, "save_profile", StringComparison.Ordinal))
        {
            return await SaveProfileAsync(profileScope, ctx, workspace, services, sessionManager, profileStore, visibility, ct);
        }

        if (string.Equals(action, "clear_profile", StringComparison.Ordinal))
        {
            return await ClearProfileAsync(profileScope, ctx, workspace, sessionManager, profileStore, visibility, ct);
        }

        if (!TryMapAction(root, out var remoteTool, out var mappedArgsJson, out var error))
            return ToolResult.Fail(error!, visibility);

        var stdio = services.GetRequiredService<IMcpStdioClient>();
        var server = ServerFor(ctx.Org, profileScope);
        try
        {
            if (profileScope is not null && sessionManager is not null && !string.Equals(action, "close", StringComparison.Ordinal))
            {
                await sessionManager.EnsureHydratedAsync(profileScope, ctx.Room, workspace.Key, ct);
            }

            var result = await CallWithRunCodeFallbackAsync(
                stdio, ctx, server, remoteTool!, mappedArgsJson!, workspace.Key, ct);
            return await McpImageAttacher.ToToolResultAsync(result, remoteTool!, ctx, services, visibility, ct);
        }
        catch (McpClientException ex)
        {
            return ToolResult.Fail(ex.Message, visibility);
        }
    }

    private static async Task<BrowserProfileScope?> ResolveProfileScopeIfAvailableAsync(
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        var store = services.GetService<IDocumentStore>();
        if (store is null) return null;
        await using var q = store.QuerySession();
        return await BrowserProfileSessionManager.ResolveScopeAsync(q, ctx, ct);
    }

    private static async Task<ToolResult> SaveProfileAsync(
        BrowserProfileScope? profileScope,
        TurnContext ctx,
        Workspace workspace,
        IServiceProvider services,
        BrowserProfileSessionManager? sessionManager,
        BrowserProfileStore? profileStore,
        Visibility visibility,
        CancellationToken ct)
    {
        if (profileScope is null)
        {
            return ToolResult.Fail(
                "Durable browser profiles are only allowed in private 1:1 chats or single-owner private scheduled jobs (shared rooms, direct chats, and shared-room jobs are denied).",
                visibility);
        }

        var key = services.GetService<SecretKey>();
        if (key is null || !key.Present)
            return ToolResult.Fail("Secrets encryption key is not configured on this server.", visibility);

        if (sessionManager is null || profileStore is null)
            return ToolResult.Fail("Browser profile storage is not configured on this server.", visibility);

        var snapshot = await sessionManager.SnapshotAndPrepareUpsertAsync(profileScope, ctx.Room, workspace.Key, ct);
        if (!snapshot.Succeeded || snapshot.Prepared is null)
            return ToolResult.Fail(snapshot.Error ?? "Could not snapshot the live browser session.", visibility);

        try
        {
            var saved = await profileStore.SavePreparedAsync(snapshot.Prepared, ct);
            return ToolResult.Ok(JsonSerializer.Serialize(new
            {
                ok = true,
                scope = saved.ScopeKind == BrowserProfileScopeKind.Job ? "job" : "personal",
                domains = saved.Domains,
                cookie_count = saved.CookieCount,
                origin_count = saved.OriginCount,
            }), visibility);
        }
        catch (BrowserProfileRaceException ex)
        {
            return ToolResult.Fail(ex.Message, visibility);
        }
    }

    private static async Task<ToolResult> ClearProfileAsync(
        BrowserProfileScope? profileScope,
        TurnContext ctx,
        Workspace workspace,
        BrowserProfileSessionManager? sessionManager,
        BrowserProfileStore? profileStore,
        Visibility visibility,
        CancellationToken ct)
    {
        if (profileScope is null)
        {
            return ToolResult.Fail(
                "Durable browser profiles are only allowed in private 1:1 chats or single-owner private scheduled jobs (shared rooms, direct chats, and shared-room jobs are denied).",
                visibility);
        }

        if (profileStore is null)
            return ToolResult.Fail("Browser profile storage is not configured on this server.", visibility);

        var deleted = await profileStore.DeleteByScopeAsync(profileScope, ct);
        if (sessionManager is not null)
            await sessionManager.ClearContextAsync(profileScope, ctx.Room, workspace.Key, ct);

        return ToolResult.Ok(
            deleted is not null
                ? "Saved browser profile deleted and live browser session cleared."
                : "No saved browser profile existed for this scope; live browser session cleared.",
            visibility);
    }

    private static async Task<McpCallResult> CallWithRunCodeFallbackAsync(
        IMcpStdioClient stdio,
        TurnContext ctx,
        McpServer server,
        string remoteTool,
        string mappedArgsJson,
        string workspaceKey,
        CancellationToken ct)
    {
        try
        {
            var result = await stdio.CallToolAsync(
                ctx.Org,
                ctx.Room,
                server,
                EmptyEnv,
                remoteTool,
                mappedArgsJson,
                ct,
                plainEnv: null,
                workspaceKeyOverride: workspaceKey);
            if (!result.IsError
                || !string.Equals(remoteTool, Vault.McpVaultFillBridge.RunCodeUnsafeTool, StringComparison.Ordinal)
                || !Vault.McpVaultFillBridge.IsToolNotFoundError(result.Content))
            {
                return result;
            }
        }
        catch (McpClientException ex) when (
            string.Equals(remoteTool, Vault.McpVaultFillBridge.RunCodeUnsafeTool, StringComparison.Ordinal)
            && Vault.McpVaultFillBridge.IsToolNotFoundError(ex.Message))
        {
            // Fall back to legacy @playwright/mcp (<0.0.72) tool name.
        }

        return await stdio.CallToolAsync(
            ctx.Org,
            ctx.Room,
            server,
            EmptyEnv,
            Vault.McpVaultFillBridge.RunCodeTool,
            mappedArgsJson,
            ct,
            plainEnv: null,
            workspaceKeyOverride: workspaceKey);
    }

    private static async Task<ToolResult> ShareScreenAsync(
        JsonElement root,
        TurnContext ctx,
        Workspace workspace,
        IServiceProvider services,
        Visibility visibility,
        CancellationToken ct)
    {
        var interactive = root.TryGetProperty("interactive", out var intEl) && intEl.ValueKind == JsonValueKind.True;
        var rawTitle = root.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
            ? titleEl.GetString()?.Trim()
            : null;
        var title = string.IsNullOrWhiteSpace(rawTitle) ? "Live Desktop Screen" : PreviewPartData.CleanTitle(rawTitle, 6080);

        var sandbox = services.GetRequiredService<ISandboxClient>();
        try
        {
            var run = await sandbox.RunAsync(
                workspace.Key,
                new RunRequest("/usr/local/bin/meshstead-screen ensure", null, 15, CommandSeconds: 15),
                ct);
            if (run.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(run.Stderr) ? $"exit {run.ExitCode}" : run.Stderr.Trim();
                return ToolResult.Fail($"Could not start the live desktop screen ({detail}).", visibility);
            }
        }
        catch (SandboxUnavailableException ex)
        {
            return ToolResult.Fail(ex.Message, visibility);
        }

        var path = $"/vnc.html?autoconnect=1&resize=scale&view_only={(interactive ? "0" : "1")}";
        var screenAgent = WorkspaceKey.AgentOf(workspace.Key) ?? ctx.Agent.Value;
        return ToolResult.Ok(
                "Live desktop screen shared in chat — the user's Screen drawer opens automatically with a View / Take control card.",
                visibility)
            with { Outputs = [new PreviewOutput(6080, path, title, screenAgent)] };
    }

    internal static bool TryMapAction(JsonElement root, out string? remoteTool, out string? argsJson, out string? error)
    {
        remoteTool = null;
        argsJson = null;
        error = null;

        if (!root.TryGetProperty("action", out var actEl) || actEl.ValueKind != JsonValueKind.String)
        {
            error = "Missing required string parameter \"action\".";
            return false;
        }

        var action = actEl.GetString()!.Trim();
        var mapped = new JsonObject();
        if (root.TryGetProperty("args", out var rawArgs) && rawArgs.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in rawArgs.EnumerateObject())
                mapped[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
        }

        void Copy(string from, string? to = null)
        {
            if (root.TryGetProperty(from, out var val) && val.ValueKind != JsonValueKind.Null && !mapped.ContainsKey(to ?? from))
                mapped[to ?? from] = JsonNode.Parse(val.GetRawText());
        }

        switch (action)
        {
            case "navigate":
                remoteTool = "browser_navigate";
                Copy("url");
                break;
            case "snapshot":
                remoteTool = "browser_snapshot";
                break;
            case "screenshot":
                remoteTool = "browser_take_screenshot";
                if (!mapped.ContainsKey("type")) mapped["type"] = "png";
                Copy("full_page", "fullPage");
                break;
            case "click":
                remoteTool = "browser_click";
                Copy("ref");
                Copy("element");
                break;
            case "type":
                remoteTool = "browser_type";
                Copy("ref");
                Copy("element");
                Copy("text");
                Copy("submit");
                break;
            case "fill_form":
                remoteTool = "browser_fill_form";
                Copy("fields");
                break;
            case "press_key":
                remoteTool = "browser_press_key";
                Copy("key");
                break;
            case "select_option":
                remoteTool = "browser_select_option";
                Copy("ref");
                Copy("element");
                Copy("values");
                break;
            case "hover":
                remoteTool = "browser_hover";
                Copy("ref");
                Copy("element");
                break;
            case "wait_for":
                remoteTool = "browser_wait_for";
                Copy("time");
                Copy("text");
                Copy("text_gone", "textGone");
                break;
            case "tabs":
                remoteTool = "browser_tabs";
                Copy("tab_action", "action");
                Copy("index");
                break;
            case "navigate_back":
                remoteTool = "browser_navigate_back";
                break;
            case "evaluate":
                remoteTool = "browser_evaluate";
                Copy("function");
                Copy("ref");
                Copy("element");
                break;
            case "run_code":
                remoteTool = Vault.McpVaultFillBridge.RunCodeUnsafeTool;
                Copy("code");
                break;
            case "close":
                remoteTool = "browser_close";
                break;
            default:
                error = $"Unknown browser action \"{action}\".";
                return false;
        }

        argsJson = mapped.ToJsonString();
        return true;
    }
}
