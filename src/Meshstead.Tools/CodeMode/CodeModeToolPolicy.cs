using System.Collections.Frozen;
using Meshstead.Devices;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Tools.Devices;

namespace Meshstead.Tools.CodeMode;

/// <summary>
/// Decision returned by <see cref="CodeModeToolPolicy"/> for a candidate built-in or dynamic MCP tool.
/// </summary>
public sealed record CodeModePolicyDecision(bool Allowed, string? ErrorCode, string? Message)
{
    public static readonly CodeModePolicyDecision Ok = new(true, null, null);

    public static CodeModePolicyDecision Deny(string errorCode, string message) =>
        new(false, errorCode, message);
}

/// <summary>
/// Wall 1 dual-gate tool eligibility policy for Code Mode: enforces turn assignment, org plugin enablement,
/// explicit hard-blocked categories (including false-Read side-effect tools, admin/LAN-probing tools, device/bridge
/// tools, and vault/credential tools), an explicit built-in read-only allowlist, and strict Trusted + Read MCP checks.
/// </summary>
public sealed class CodeModeToolPolicy
{
    public const string UnauthorizedTool = "unauthorized_tool";
    public const string BlockedCategory = "blocked_category";
    public const string MutatingTool = "mutating_tool";
    public const string UntrustedMcp = "untrusted_mcp";

    /// <summary>
    /// Tools unconditionally blocked from Code Mode regardless of declared <see cref="ToolEffect"/>.
    /// </summary>
    public static readonly FrozenSet<string> HardBlockedTools = new[]
    {
        // Recursive / exec / process / browser / subagent / workspace write
        "execute_code",
        "terminal",
        "skill_run_script",
        "process",
        "browser",
        "workspace_preview",
        "delegate_task",
        "ask_advisor",
        "share_file",
        "write_file",
        "edit_file",

        // False-Read side-effect built-ins (mutate thread/checklist/UI state or job check)
        "react_to_message",
        "scratchpad",
        "render_card",
        "job_check",

        // Admin & network-probing tools
        "mcp_register_server",
        "mcp_enable_tools",
        "network_allow_endpoints",

        // Vault, secret & inline credential setup tools
        "vault_fill",
        "request_credentials",
        "ssh_key_generate",
        "request_mail_calendar_config",
        "admin_request_config",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Explicit allowlist of built-in and plugin tools permitted inside Code Mode when they also declare
    /// <see cref="ToolEffect.Read"/>, pass <see cref="HardBlockedTools"/>, and are assigned to the current turn.
    /// </summary>
    public static readonly FrozenSet<string> AllowedBuiltInReadTools = new[]
    {
        "read_file",
        "list_files",
        "search_files",
        "artifact_read",
        "current_time",
        "knowledge_search",
        "knowledge_list",
        "knowledge_read",
        "memory_search",
        "session_search",
        "skill_view",
        "tool_search",
        "mcp_search_registry",
        "web_search",
        "web_fetch",
        "board_list",
        "list_read",
        "app_list",
        "app_read_state",
        "app_sql_query",
        "app_get_bundle",
        "jobs_list",
        "mail_list_accounts",
        "mail_search",
        "mail_read",
        "calendar_list_events",
        "ha_list_entities",
        "ha_get_state",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Returns <c>true</c> if <paramref name="toolName"/> is in a hard-blocked category regardless of effect.</summary>
    public static bool IsHardBlocked(string toolName, string? group = null)
    {
        if (string.IsNullOrEmpty(toolName)) return true;
        if (HardBlockedTools.Contains(toolName)) return true;
        if (toolName.StartsWith("admin_", StringComparison.Ordinal)) return true;
        if (NodeAccess.IsDeviceToolName(toolName)) return true;
        if (DeviceMcpNaming.IsDeviceMcpToolName(toolName)) return true;
        if (toolName.StartsWith(BridgeMcpDynamicTool.Prefix, StringComparison.Ordinal)) return true;
        if (string.Equals(group, ToolGroups.Vault, StringComparison.Ordinal)) return true;
        return false;
    }

    public CodeModePolicyDecision EvaluateBuiltIn(
        string toolName,
        ITool tool,
        CodeModeLease lease,
        Organization org,
        IPluginCatalog? plugins = null)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(org);

        // Gate 1: Hard-blocked categories are rejected unconditionally (even if unassigned? Wait: check authorization first per spec!)
        if (!lease.AllowedToolNames.Contains(toolName))
            return CodeModePolicyDecision.Deny(UnauthorizedTool, $"Tool '{toolName}' is not assigned to this turn.");

        if (plugins is not null && !org.IsPluginEnabled(plugins.PluginOfTool(toolName)))
            return CodeModePolicyDecision.Deny(UnauthorizedTool, $"Tool '{toolName}' belongs to a plugin disabled for this organization.");

        // Gate 2: Explicit hard denylist (regardless of declared ToolEffect).
        if (IsHardBlocked(toolName, tool.Definition.Group))
            return CodeModePolicyDecision.Deny(BlockedCategory, $"Tool '{toolName}' is blocked in Code Mode.");

        // Gate 3: Strict read-only verification against both ToolEffect.Read and explicit allowlist.
        if (tool.Definition.Effect != ToolEffect.Read)
            return CodeModePolicyDecision.Deny(MutatingTool, $"Tool '{toolName}' is not read-only and cannot be called from Code Mode.");

        if (!AllowedBuiltInReadTools.Contains(toolName))
            return CodeModePolicyDecision.Deny(BlockedCategory, $"Tool '{toolName}' is not on the Code Mode read-only allowlist.");

        return CodeModePolicyDecision.Ok;
    }

    public CodeModePolicyDecision EvaluateMcp(
        string toolName,
        McpServer server,
        McpToolSpec spec,
        CodeModeLease lease)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(lease);

        if (!lease.AllowedToolNames.Contains(toolName))
            return CodeModePolicyDecision.Deny(UnauthorizedTool, $"Tool '{toolName}' is not assigned to this turn.");

        if (IsHardBlocked(toolName))
            return CodeModePolicyDecision.Deny(BlockedCategory, $"Tool '{toolName}' is blocked in Code Mode.");

        if (!server.Enabled || !server.IsToolEnabled(spec.RemoteName))
            return CodeModePolicyDecision.Deny(UnauthorizedTool, $"MCP tool '{toolName}' is currently disabled.");

        if (server.AuthKind == McpAuthKind.OAuth && !McpRules.IsOwnPrivateTurn(lease.Context))
            return CodeModePolicyDecision.Deny(UnauthorizedTool, $"OAuth MCP tool '{toolName}' is only available in your private chat.");

        if (!spec.ModelVisible)
            return CodeModePolicyDecision.Deny(UntrustedMcp, $"MCP tool '{toolName}' is app-only and not permitted in Code Mode.");

        if (server.Trust != McpTrustLevel.Trusted)
            return CodeModePolicyDecision.Deny(UntrustedMcp, $"MCP server '{server.Name}' is untrusted and not permitted in Code Mode.");

        if (McpRules.EffectiveToolEffect(server, spec) != ToolEffect.Read)
            return CodeModePolicyDecision.Deny(MutatingTool, $"MCP tool '{toolName}' is not read-only and cannot be called from Code Mode.");

        return CodeModePolicyDecision.Ok;
    }
}
