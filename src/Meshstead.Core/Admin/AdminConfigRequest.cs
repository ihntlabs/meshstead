using System.Diagnostics.CodeAnalysis;
using Marten.Schema;
using Meshstead.Providers;

namespace Meshstead.Config;

/// <summary>Stored status numbers never change (persisted in Marten JSONB).</summary>
public enum AdminConfigRequestStatus
{
    Pending = 0,
    Submitted = 1,
    Cancelled = 2,
}

/// <summary>Stored target numbers never change (persisted in Marten JSONB).</summary>
public enum AdminConfigTarget
{
    Provider = 0,
    Search = 1,
    Voice = 2,
    ImageGen = 3,
    Channel = 4,
    McpServer = 5,
}

/// <summary>
/// Metadata for an inline admin configuration card emitted into a private 1:1 admin chat thread.
/// NEVER stores plaintext API keys, bot tokens, app tokens, or secret env values — secrets are encrypted
/// directly into their target Marten documents (<c>StoredProvider</c>, <c>SearchSetting</c>, <c>VoiceSettings</c>,
/// <c>ImageGenSetting</c>, <c>ChannelConfig</c>, or <c>SecretBlob</c>) upon browser submission.
/// </summary>
public sealed class AdminConfigRequest
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid RoomId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid TurnId { get; set; }
    public string Agent { get; set; } = "";
    public Guid TargetPersonId { get; set; }
    public List<Guid> Audience { get; set; } = [];

    public AdminConfigTarget Target { get; set; }

    /// <summary>Server-authored card heading synthesized strictly from target/preset/origin — never free-form LLM text.</summary>
    public string Title { get; set; } = "";

    /// <summary>Short optional explanation of why the agent is requesting this configuration.</summary>
    public string? Description { get; set; }

    /// <summary>Canonical preset or mode id (e.g. anthropic, openai, ollama, chatgpt, custom, brave, searxng, elevenlabs, telegram, http, stdio).</summary>
    public string? PresetId { get; set; }

    /// <summary>Provider slug (target name for <c>provider</c>, or reused OpenAI-compatible provider slug for <c>voice</c>/<c>image_gen</c>).</summary>
    public string? ProviderName { get; set; }

    /// <summary>Provider kind (<c>openai-compatible</c>, <c>anthropic</c>, <c>chatgpt-account</c>).</summary>
    public string? ProviderKind { get; set; }

    /// <summary>Server-pinned canonical URL when <see cref="IsPinnedPreset"/> is true, or validated custom URL otherwise.</summary>
    public string? EndpointUrl { get; set; }

    /// <summary>True when <see cref="EndpointUrl"/> is locked to a server-side canonical preset table entry.</summary>
    public bool IsPinnedPreset { get; set; }

    /// <summary>True when submitting without a secret is valid (keyless local Ollama/LM Studio, SearXNG, browser/edge voice, HTTP MCP none/oauth, stdio).</summary>
    public bool AllowKeyless { get; set; }

    /// <summary>Optional suggested model id for provider, voice, or image generation.</summary>
    public string? SuggestedModel { get; set; }

    /// <summary>Optional agent id to offer switching to the newly configured provider/model on submit.</summary>
    public string? SwitchAgentId { get; set; }

    /// <summary>For <c>voice</c>: <c>stt</c>, <c>tts</c>, or <c>both</c>.</summary>
    public string? VoiceCapability { get; set; }

    /// <summary>For <c>voice</c>: optional TTS voice identifier.</summary>
    public string? VoiceId { get; set; }

    /// <summary>For <c>channel</c>: <c>telegram</c>, <c>discord</c>, or <c>slack</c>.</summary>
    public string? ChannelId { get; set; }

    /// <summary>For <c>channel</c>: null for org-wide bot, or agent id for a dedicated per-agent bot.</summary>
    public string? ChannelAgentId { get; set; }

    /// <summary>For <c>mcp_server</c>: target slug, display name, transport, auth kind, header name, and trust.</summary>
    public string? McpSlug { get; set; }
    public string? McpName { get; set; }
    public string? McpTransport { get; set; }
    public string? McpAuthKind { get; set; }
    public string? McpAuthHeaderName { get; set; }
    public string? McpTrust { get; set; }
    public string? McpCommand { get; set; }
    public List<string> McpArgs { get; set; } = [];
    public Dictionary<string, string> McpPlainEnv { get; set; } = [];
    public List<string> McpSecretEnvKeys { get; set; } = [];
    public bool McpAutoEnableTools { get; set; } = true;

    public AdminConfigRequestStatus Status { get; set; } = AdminConfigRequestStatus.Pending;

    /// <summary>Secret-free summary recorded on submit (e.g. "Connected Telegram bot @mybot").</summary>
    public string? OutcomeSummary { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public Guid? DecidedBy { get; set; }

    /// <summary>Marten optimistic concurrency version so concurrent submit and cancel calls cannot both win.</summary>
    [Version]
    public Guid Version { get; set; }
}

/// <summary>Validation, normalization, and server-authored title rules for <see cref="AdminConfigRequest"/>.</summary>
public static class AdminConfigRequestRules
{
    public const int MaxPendingPerThread = 10;
    public const int MaxDescriptionLength = 200;

    public static readonly IReadOnlySet<string> ForbiddenSecretKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "api_key", "apikey", "secret", "token", "bot_token", "app_token",
        "password", "protected_key", "encrypted_api_key", "client_secret",
        "secret_env_values", "env", "access_token", "refresh_token",
    };

    public static string ToWireStatus(AdminConfigRequestStatus status) => status switch
    {
        AdminConfigRequestStatus.Pending => "pending",
        AdminConfigRequestStatus.Submitted => "submitted",
        AdminConfigRequestStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static string ToWireTarget(AdminConfigTarget target) => target switch
    {
        AdminConfigTarget.Provider => "provider",
        AdminConfigTarget.Search => "search",
        AdminConfigTarget.Voice => "voice",
        AdminConfigTarget.ImageGen => "image_gen",
        AdminConfigTarget.Channel => "channel",
        AdminConfigTarget.McpServer => "mcp_server",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, null),
    };

    public static bool TryParseTarget(string? raw, out AdminConfigTarget target)
    {
        target = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "provider":
                target = AdminConfigTarget.Provider;
                return true;
            case "search":
                target = AdminConfigTarget.Search;
                return true;
            case "voice":
                target = AdminConfigTarget.Voice;
                return true;
            case "image_gen" or "imagegen":
                target = AdminConfigTarget.ImageGen;
                return true;
            case "channel":
                target = AdminConfigTarget.Channel;
                return true;
            case "mcp_server" or "mcp":
                target = AdminConfigTarget.McpServer;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Synthesizes a server-authored heading strictly from validated enums and canonical preset/host metadata
    /// so an untrusted prompt injection can never spoof a phishing title on the card.
    /// </summary>
    public static string BuildServerTitle(
        AdminConfigTarget target,
        string? presetId,
        string? endpointUrl,
        string? channelId,
        string? channelAgentId,
        string? mcpName,
        string? mcpSlug)
    {
        return target switch
        {
            AdminConfigTarget.Provider => presetId?.ToLowerInvariant() switch
            {
                { } id when ProviderPresets.TryGetLlmProvider(id, out var preset) => $"Connect {preset.DisplayName}",
                "ollama" => "Connect Ollama (Local)",
                "lmstudio" => "Connect LM Studio (Local)",
                "chatgpt" => "Connect ChatGPT Account",
                _ => string.IsNullOrWhiteSpace(endpointUrl)
                    ? "Connect Custom Model Provider"
                    : $"Connect Custom Provider ({ProviderPresets.ExtractHostDisplay(endpointUrl)})",
            },
            AdminConfigTarget.Search => presetId?.ToLowerInvariant() switch
            {
                "brave" => "Configure Brave Web Search",
                "searxng" => string.IsNullOrWhiteSpace(endpointUrl)
                    ? "Configure SearXNG Web Search"
                    : $"Configure SearXNG ({ProviderPresets.ExtractHostDisplay(endpointUrl)})",
                _ => "Configure Web Search",
            },
            AdminConfigTarget.Voice => presetId?.ToLowerInvariant() switch
            {
                "elevenlabs" => "Configure ElevenLabs Voice",
                "openai-custom" => string.IsNullOrWhiteSpace(endpointUrl)
                    ? "Configure Custom Voice Endpoint"
                    : $"Configure Custom Voice ({ProviderPresets.ExtractHostDisplay(endpointUrl)})",
                "provider" => "Configure Voice via Model Provider",
                "edge" => "Configure Edge Text-to-Speech",
                "browser" => "Configure Browser Speech-to-Text",
                _ => "Configure Voice",
            },
            AdminConfigTarget.ImageGen => presetId?.ToLowerInvariant() switch
            {
                "openai" => "Configure OpenAI Image Generation",
                "gemini" => "Configure Google Gemini Image Generation",
                "openai-custom" => string.IsNullOrWhiteSpace(endpointUrl)
                    ? "Configure Custom Image Generation"
                    : $"Configure Custom Image Gen ({ProviderPresets.ExtractHostDisplay(endpointUrl)})",
                "provider" => "Configure Image Gen via Model Provider",
                "chatgpt-account" => "Configure ChatGPT Image Generation",
                _ => "Configure Image Generation",
            },
            AdminConfigTarget.Channel => BuildChannelTitle(channelId, channelAgentId),
            AdminConfigTarget.McpServer => string.IsNullOrWhiteSpace(mcpName)
                ? $"Connect MCP Server ({mcpSlug ?? "server"})"
                : $"Connect MCP Server: {mcpName}",
            _ => "Admin Configuration",
        };
    }

    private static string BuildChannelTitle(string? channelId, string? agentId)
    {
        var name = channelId?.ToLowerInvariant() switch
        {
            "telegram" => "Telegram",
            "discord" => "Discord",
            "slack" => "Slack",
            _ => "Messaging Channel",
        };
        return string.IsNullOrWhiteSpace(agentId)
            ? $"Connect {name} Bot"
            : $"Connect {name} Bot for @{agentId}";
    }

    public static bool TryNormalizeDescription(string? raw, out string? description, [NotNullWhen(false)] out string? error)
    {
        description = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var trimmed = raw.Trim();
        if (trimmed.Length > MaxDescriptionLength)
        {
            error = $"Parameter \"description\" must be at most {MaxDescriptionLength} characters.";
            return false;
        }
        description = trimmed;
        return true;
    }
}
