using System.Text.RegularExpressions;

namespace Meshstead.NodeProtocol;

/// <summary>Built-in ACP CLI agent preset identifiers.</summary>
public static class NodeAcpPresetKind
{
    public const string ClaudeCode = "claude-code";
    public const string Hermes = "hermes";
    public const string Codex = "codex";
    public const string GeminiCli = "gemini-cli";
    public const string OpenCode = "opencode";
    public const string Copilot = "copilot";
    public const string Custom = "custom";

    public static bool IsValid(string? kind) => kind is
        ClaudeCode or
        Hermes or
        Codex or
        GeminiCli or
        OpenCode or
        Copilot or
        Custom;
}

/// <summary>Describes a built-in ACP CLI preset (command + default args).</summary>
public sealed record NodeAcpPreset(
    string Kind,
    string DisplayName,
    string? Command,
    IReadOnlyList<string> Args,
    string Description);

/// <summary>Built-in table of supported ACP CLI agent presets.</summary>
public static class NodeAcpPresets
{
    public static readonly IReadOnlyList<NodeAcpPreset> All =
    [
        new(NodeAcpPresetKind.ClaudeCode, "Claude Code", "claude-agent-acp", [], "Anthropic Claude Code ACP adapter (uses local login)."),
        new(NodeAcpPresetKind.Hermes, "Hermes", "hermes", ["acp"], "Nous Research Hermes agent over stdio ACP."),
        new(NodeAcpPresetKind.Codex, "Codex", "codex-acp", [], "OpenAI Codex CLI ACP adapter (uses local login)."),
        new(NodeAcpPresetKind.GeminiCli, "Gemini CLI", "gemini", ["--acp"], "Google Gemini CLI over stdio ACP."),
        new(NodeAcpPresetKind.OpenCode, "OpenCode", "opencode", ["acp"], "OpenCode agent over stdio ACP."),
        new(NodeAcpPresetKind.Copilot, "Copilot", "copilot", ["--acp", "--stdio"], "GitHub Copilot CLI over stdio ACP."),
        new(NodeAcpPresetKind.Custom, "Custom", null, [], "User-configured local ACP CLI command (never accepted over SignalR)."),
    ];

    public static NodeAcpPreset? Find(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return null;

        var trimmed = kind.Trim();
        foreach (var preset in All)
        {
            if (string.Equals(preset.Kind, trimmed, StringComparison.OrdinalIgnoreCase))
                return preset;
        }
        return null;
    }

    /// <summary>
    /// Resolves the executable and arguments for a locally configured ACP agent.
    /// Preset commands come strictly from <see cref="All"/>; <c>custom</c> uses only local <c>policy.json</c> fields.
    /// </summary>
    public static bool TryResolveCommand(
        LocalAcpAgentConfig config,
        out string command,
        out IReadOnlyList<string> args,
        out string? error)
    {
        command = "";
        args = [];
        error = null;

        if (config is null)
        {
            error = "ACP agent configuration is missing.";
            return false;
        }

        var preset = Find(config.Preset);
        if (preset is null)
        {
            error = $"Unknown ACP preset '{config.Preset}'.";
            return false;
        }

        if (string.Equals(preset.Kind, NodeAcpPresetKind.Custom, StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(config.CustomCommand))
            {
                error = $"Custom ACP agent '{config.Slug}' requires a local customCommand in policy.json.";
                return false;
            }
            command = config.CustomCommand.Trim();
            args = config.CustomArgs is { Count: > 0 }
                ? [.. config.CustomArgs]
                : [];
            return true;
        }

        if (string.IsNullOrWhiteSpace(preset.Command))
        {
            error = $"ACP preset '{preset.Kind}' has no default command.";
            return false;
        }

        command = preset.Command;
        args = preset.Args;
        return true;
    }
}

/// <summary>Validates and normalizes ACP agent slugs (<c>^[a-z0-9][a-z0-9-]{0,20}$</c>).</summary>
public static partial class NodeAcpSlug
{
    public const int MaxLength = 21;

    public static bool TryNormalize(string? raw, out string slug)
    {
        slug = "";
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var normalized = raw.Trim().ToLowerInvariant();
        if (!SlugRegex().IsMatch(normalized))
            return false;

        slug = normalized;
        return true;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,20}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();
}

/// <summary>Local ACP agent entry stored in <c>policy.json</c> (<see cref="NodePolicyConfig.AcpAgents"/>).</summary>
public sealed record LocalAcpAgentConfig(
    string Slug,
    string Preset,
    string DisplayName,
    string? DefaultRootAlias = null,
    string? CustomCommand = null,
    List<string>? CustomArgs = null);

/// <summary>
/// Privacy-preserving ACP agent advertisement sent in <see cref="NodeHello"/>.
/// Never carries raw host filesystem paths, <c>customCommand</c>, or <c>customArgs</c>.
/// </summary>
public sealed record NodeAdvertisedAgent(
    string Slug,
    string Preset,
    string DisplayName,
    string? DefaultRootAlias = null);

/// <summary>Constants for <see cref="NodeAcpStreamEvent.Kind"/>.</summary>
public static class NodeAcpEventKinds
{
    public const string TextDelta = "text_delta";
    public const string ThoughtDelta = "thought_delta";
    public const string Plan = "plan";
    public const string ToolStarted = "tool_started";
    public const string ToolUpdated = "tool_updated";
    public const string PermissionRequest = "permission_request";
    public const string PermissionResolvedLocally = "permission_resolved_locally";
}

/// <summary>Descriptor of a Meshstead platform tool exposed over the per-turn ephemeral loopback MCP server.</summary>
public sealed record NodeAcpLoopbackToolSpec(
    string Name,
    string Description,
    string InputSchemaJson);

/// <summary>Request sent Client -> Server via <c>InvokeAcpLoopbackTool</c> when an ACP agent calls a loopback MCP tool.</summary>
public sealed record NodeAcpLoopbackToolCallRequest(
    string CallKey,
    string RequestId,
    string ToolName,
    string ArgumentsJson);

/// <summary>Result sent Server -> Client via <c>DeliverAcpLoopbackToolResult</c> for one loopback MCP tool call.</summary>
public sealed record NodeAcpLoopbackToolCallResult(
    string CallKey,
    string RequestId,
    bool Ok,
    string Content,
    bool IsError);

/// <summary>Arguments sent inside <c>ExecuteTool("acp_turn", ...)</c> to start a bridged ACP turn.</summary>
public sealed record AcpTurnStartArgs(
    Guid TurnId,
    Guid ThreadId,
    string AgentSlug,
    string? ExistingSessionId,
    string PromptText,
    string? FallbackHistorySummary,
    string? BoundRootAlias = null,
    WsTargetMode BoundMode = WsTargetMode.Direct,
    string? WorktreeBranch = null,
    string? WorkspaceKey = null,
    bool AutoApproveAll = false,
    IReadOnlyList<NodeAcpLoopbackToolSpec>? LoopbackTools = null);

/// <summary>Terminal JSON reply returned inside <see cref="NodeToolResponse.Content"/> for <c>acp_turn</c>.</summary>
public sealed record AcpTurnReply(
    string SessionId,
    string FinalText,
    string StopReason,
    bool ReCreatedSession);

/// <summary>Structured plan item streamed from an ACP agent (<c>pending | in_progress | completed</c>).</summary>
public sealed record NodeAcpPlanItem(
    string Content,
    string Status);

/// <summary>Selectable permission option offered by an ACP agent (<c>allow_once | allow_always | reject_once | reject_always</c>).</summary>
public sealed record NodeAcpPermissionOption(
    string OptionId,
    string Name,
    string Kind);

/// <summary>Permission prompt emitted over SignalR when an ACP agent sends <c>session/request_permission</c>.</summary>
public sealed record NodeAcpPermissionPrompt(
    string PermissionId,
    string ToolTitle,
    string Kind,
    IReadOnlyList<NodeAcpPermissionOption> Options);

/// <summary>Incremental event streamed Client -> Server via <c>ReportAcpEvent</c>.</summary>
public sealed record NodeAcpStreamEvent(
    string CallKey,
    int Seq,
    string Kind,
    string? Text = null,
    string? ToolCallId = null,
    string? ToolTitle = null,
    string? ToolStatus = null,
    IReadOnlyList<NodeAcpPlanItem>? Plan = null,
    NodeAcpPermissionPrompt? Permission = null,
    bool? LocallyGranted = null,
    string? LocalMode = null);

/// <summary>Permission decision sent Server -> Client via <c>DeliverAcpPermissionDecision</c> (<c>Mode: once | turn | deny</c>).</summary>
public sealed record NodeAcpPermissionDecision(
    string CallKey,
    string PermissionId,
    bool Granted,
    string Mode);
