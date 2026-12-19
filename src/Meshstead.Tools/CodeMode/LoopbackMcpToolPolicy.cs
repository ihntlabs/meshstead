using System.Collections.Frozen;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Tools.Devices;

namespace Meshstead.Tools.CodeMode;

/// <summary>
/// Strict Wall-1 platform tool allowlist and unconditional denylist for the per-turn ephemeral
/// loopback Meshstead MCP server exposed to bridged external ACP agents.
/// </summary>
public static class LoopbackMcpToolPolicy
{
    /// <summary>
    /// Built-in platform tools permitted over loopback Meshstead MCP (10 read-only + 8 low-risk additive,
    /// non-approval-gated). Intersected with <see cref="ExternalAgentConfig.LoopbackMcpTools"/> when set.
    /// </summary>
    public static readonly FrozenSet<string> AllowedPlatformTools = new[]
    {
        // Read-only platform tools
        "knowledge_search",
        "knowledge_list",
        "knowledge_read",
        "memory_search",
        "session_search",
        "list_read",
        "board_list",
        "artifact_read",
        "current_time",
        "skill_view",

        // Audience-scoped low-risk additive platform tools (non-approval-gated)
        "memory_save",
        "list_add",
        "list_done",
        "card_comment",
        "card_create",
        "card_update",
        "card_move",
        "render_card",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> ExplicitDenylist = new[]
    {
        // Workspace, sandbox, exec, and browser tools
        "terminal",
        "execute_code",
        "process",
        "read_file",
        "write_file",
        "edit_file",
        "list_files",
        "search_files",
        "share_file",
        "browser",
        "workspace_preview",
        "skill_run_script",

        // Delegation and advisor tools
        "delegate_task",
        "ask_advisor",

        // Destructive, scheduling, admin, vault, and skill/memory/list mutation tools
        "vault_fill",
        "request_credentials",
        "ssh_key_generate",
        "job_manage",
        "job_check",
        "card_dispatch",
        "card_assign",
        "list_clear",
        "memory_forget",
        "skill_manage",
        "knowledge_write",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Returns <c>true</c> if <paramref name="toolName"/> is unconditionally forbidden over loopback MCP.
    /// Every <see cref="CodeModeToolPolicy.IsHardBlocked"/> rule applies except <c>render_card</c>, which is
    /// explicitly allowed and rendered through validated <c>UiCardOutput</c> -> <c>TurnPartAdded</c>.
    /// </summary>
    public static bool IsHardBlocked(string? toolName, string? group = null)
    {
        if (string.IsNullOrEmpty(toolName))
            return true;

        if (string.Equals(toolName, RenderCardTool.Name, StringComparison.Ordinal))
            return false;

        if (ExplicitDenylist.Contains(toolName))
            return true;

        if (CodeModeToolPolicy.IsHardBlocked(toolName, group))
            return true;

        if (toolName.StartsWith("admin_", StringComparison.Ordinal)
            || NodeAccess.IsDeviceToolName(toolName)
            || NodeAccess.IsLanBridgeToolName(toolName)
            || DeviceMcpNaming.IsDeviceMcpToolName(toolName)
            || toolName.StartsWith(BridgeMcpDynamicTool.Prefix, StringComparison.Ordinal)
            || toolName.StartsWith("mcp_", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Evaluates whether <paramref name="toolName"/> may be advertised or executed over loopback MCP for
    /// <paramref name="agent"/> and <paramref name="org"/>.
    /// </summary>
    public static bool IsAllowed(
        string? toolName,
        AgentDefinition agent,
        Organization org,
        string? group = null,
        IPluginCatalog? plugins = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(org);

        if (agent.External is { EnableLoopbackMcp: false })
            return false;

        if (IsHardBlocked(toolName, group))
            return false;

        if (!AllowedPlatformTools.Contains(toolName!))
            return false;

        if (agent.External?.LoopbackMcpTools is { Count: > 0 } configured
            && !configured.Contains(toolName!, StringComparer.Ordinal))
        {
            return false;
        }

        if (plugins is not null && !org.IsPluginEnabled(plugins.PluginOfTool(toolName!)))
            return false;

        return true;
    }
}
