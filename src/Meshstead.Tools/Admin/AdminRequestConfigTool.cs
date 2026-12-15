using System.Text.Json;
using System.Text.RegularExpressions;
using Marten;
using Meshstead.Config;
using Meshstead.Agents;
using Meshstead.Connections;
using Meshstead.ImageGen;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Voice;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_request_config</c>: emits an inline encrypted <see cref="AdminConfigRequest"/> card into a private 1:1
/// admin thread so API keys, bot tokens, and MCP secrets go directly from the browser into Meshstead's sealed stores
/// and NEVER pass through chat transcripts or LLM context.
/// Strictly requires: private 1:1 room + active <see cref="OrgRole.Admin"/> + interactive speaker turn.
/// </summary>
public sealed partial class AdminRequestConfigTool : ITool
{
    public const string Name = "admin_request_config";
    public const string Group = AdminManageAgentTool.Group;

    [GeneratedRegex("^[a-z][a-z0-9-]{1,31}$")]
    private static partial Regex ValidProviderSlug();

    private const string Schema = """
        {
          "type": "object",
          "required": ["target"],
          "properties": {
            "target": {
              "type": "string",
              "enum": ["provider", "search", "voice", "image_gen", "channel", "mcp_server"],
              "description": "Configuration target for the inline secure admin card."
            },
            "preset": {
              "type": "string",
              "description": "Preset or mode: provider (anthropic, openai, openrouter, gemini, deepseek, groq, mistral, xai, ollama, lmstudio, chatgpt, custom), search (brave, searxng), voice (elevenlabs, openai-custom, provider, edge, browser), image_gen (openai, gemini, openai-custom, provider, chatgpt-account), channel (telegram, discord, slack), mcp_server (http, stdio)."
            },
            "description": {
              "type": "string",
              "maxLength": 200,
              "description": "Optional short note shown on the card explaining what will be configured."
            },
            "provider_name": {
              "type": "string",
              "description": "Slug for a model provider (e.g. anthropic, openai, ollama, my-vllm) or existing provider to reuse for voice/image_gen."
            },
            "provider_kind": {
              "type": "string",
              "enum": ["openai-compatible", "anthropic", "gemini", "chatgpt-account"],
              "description": "Provider kind when preset is custom."
            },
            "base_url": {
              "type": "string",
              "description": "Endpoint URL for custom providers, local Ollama/LM Studio, SearXNG, custom voice/image endpoints, or HTTP MCP servers. Never pass custom base_url for known hosted presets."
            },
            "suggested_model": {
              "type": "string",
              "description": "Optional suggested model id."
            },
            "switch_agent_id": {
              "type": "string",
              "description": "For provider: optional agent id to offer switching to this provider and suggested_model."
            },
            "voice_capability": {
              "type": "string",
              "enum": ["stt", "tts", "both"],
              "description": "For voice: whether to configure speech-to-text, text-to-speech, or both (default both)."
            },
            "voice_id": {
              "type": "string",
              "description": "For voice: optional TTS voice id."
            },
            "channel_id": {
              "type": "string",
              "enum": ["telegram", "discord", "slack"],
              "description": "For channel: messaging platform."
            },
            "agent_id": {
              "type": "string",
              "description": "For channel: optional agent id for a dedicated per-agent bot (omit for org-wide bot)."
            },
            "mcp_slug": {
              "type": "string",
              "description": "For mcp_server: short slug (2–20 lowercase letters, digits, underscores)."
            },
            "mcp_name": {
              "type": "string",
              "description": "For mcp_server: display name."
            },
            "transport": {
              "type": "string",
              "enum": ["http", "stdio"],
              "description": "For mcp_server: http or stdio."
            },
            "auth_kind": {
              "type": "string",
              "enum": ["none", "bearer", "header", "oauth"],
              "description": "For HTTP mcp_server: authentication mode."
            },
            "auth_header_name": {
              "type": "string",
              "description": "For HTTP mcp_server with auth_kind=header: HTTP header name."
            },
            "trust": {
              "type": "string",
              "enum": ["trusted", "untrusted"],
              "description": "For mcp_server: trusted or untrusted (default trusted)."
            },
            "command": {
              "type": "string",
              "description": "For stdio mcp_server: command executable inside sandbox (e.g. npx, uvx)."
            },
            "args": {
              "type": "array",
              "items": { "type": "string" },
              "description": "For stdio mcp_server: command arguments."
            },
            "plain_env": {
              "type": "object",
              "additionalProperties": { "type": "string" },
              "description": "For stdio mcp_server: non-secret environment variables."
            },
            "secret_env_keys": {
              "type": "array",
              "items": { "type": "string" },
              "description": "For stdio mcp_server: uppercase secret env var names (e.g. LINEAR_API_KEY) that the browser card will prompt for securely."
            },
            "auto_enable_tools": {
              "type": "boolean",
              "description": "For mcp_server: whether to pre-check enabling discovered tools on this agent (default true)."
            }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Present an inline encrypted admin configuration card in a private 1:1 admin chat so the admin can enter API keys, bot tokens, or MCP secrets directly into Meshstead's sealed store without pasting secrets into chat.",
        Schema,
        ToolEffect.Write,
        TimeSpan.FromSeconds(20),
        Group: Group);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await ValidateAndBuildAsync(call.ArgumentsJson, ctx, services, ct);
        return error is not null ? ApprovalNeed.Fails(error) : null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Scope.Person(ctx.Speaker));
        var (request, error) = await ValidateAndBuildAsync(call.ArgumentsJson, ctx, services, ct);
        if (error is not null || request is null)
            return ToolResult.Fail(error ?? "Could not create admin configuration request.", vis);

        var db = services.GetRequiredService<IDocumentStore>();
        var notice = new AdminConfigRequestCreated(request.Id, request.ThreadId);

        var committed = false;
        if (services.GetService<IServiceScopeFactory>() is { } scopeFactory)
        {
            await using var outboxScope = scopeFactory.CreateAsyncScope();
            if (outboxScope.ServiceProvider.GetService<IMartenOutbox>() is { } outbox)
            {
                await using var session = db.LightweightSession();
                outbox.Enroll(session);
                AdminConfigRequestStore.StageInsert(session, request);
                await outbox.PublishAsync(notice);
                await session.SaveChangesAsync(ct);
                committed = true;
            }
        }
        if (!committed)
        {
            await using var session = db.LightweightSession();
            AdminConfigRequestStore.StageInsert(session, request);
            await session.SaveChangesAsync(ct);
            if (services.GetService<IMessageBus>() is { } bus)
                await bus.PublishAsync(notice);
        }

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            config_request_id = request.Id,
            target = AdminConfigRequestRules.ToWireTarget(request.Target),
            title = request.Title,
            preset = request.PresetId,
            is_pinned_preset = request.IsPinnedPreset,
            endpoint_url = request.EndpointUrl,
            status = AdminConfigRequestRules.ToWireStatus(request.Status),
            message = "Inline encrypted admin configuration card presented in chat. Explain that secrets entered in the card are encrypted directly on the server so you never see them, and wait for the admin to submit. The inline card runs a live connection test before saving and automatically posts a secret-free confirmation message back into this thread once submitted.",
        }, AdminToolHelpers.JsonOptions), vis);
    }

    private static async Task<(AdminConfigRequest? Request, string? Error)> ValidateAndBuildAsync(
        string rawJson,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        // Strict Wall: interactive speaker turn ONLY (never jobs, webhooks, board cards, subagents, or listening turns).
        if (!Initiators.BySpeaker(ctx.InitiatedBy, ctx.Speaker))
            return (null, "Inline admin configuration cards can only be shown during an interactive turn initiated by an admin.");

        // Strict Wall: private 1:1 room with sole audience == speaker ONLY (never shared rooms!).
        if (ctx.Room.Value != Room.PrivateRoomId(ctx.Speaker, ctx.Agent)
            || ctx.Audience.Count != 1
            || !ctx.Audience.Contains(ctx.Speaker))
        {
            return (null, "Inline admin configuration cards can only be presented in a private 1:1 chat with an admin, never in shared rooms.");
        }

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        // Live active OrgRole.Admin check
        var person = await q.LoadAsync<Person>(ctx.Speaker.Value, ct);
        if (person is null || person.OrgId != ctx.Org.Value || person.Role != OrgRole.Admin || person.DisabledAt is not null)
            return (null, "Only an active org admin can open inline admin configuration cards.");

        if (!AdminToolHelpers.TryParseObject(rawJson, out var root, out var parseErr))
            return (null, parseErr);

        foreach (var prop in root.EnumerateObject())
        {
            if (AdminConfigRequestRules.ForbiddenSecretKeys.Contains(prop.Name))
                return (null, $"Never pass raw secret parameter \"{prop.Name}\" to admin_request_config. The admin will enter secrets directly in the encrypted browser card.");
        }

        if (!AdminToolHelpers.TryGetRequiredString(root, "target", out var rawTarget, out var targetErr))
            return (null, targetErr);
        if (!AdminConfigRequestRules.TryParseTarget(rawTarget, out var target))
            return (null, "Parameter \"target\" must be one of: provider, search, voice, image_gen, channel, mcp_server.");

        if (!AdminToolHelpers.TryGetOptionalString(root, "description", out _, out var rawDesc, out var descArgErr))
            return (null, descArgErr);
        if (!AdminConfigRequestRules.TryNormalizeDescription(rawDesc, out var description, out var descErr))
            return (null, descErr);

        var configStore = services.GetRequiredService<AdminConfigRequestStore>();
        var pendingCount = await configStore.CountPendingForThreadAsync(ctx.Thread.Value, ct);
        if (pendingCount >= AdminConfigRequestRules.MaxPendingPerThread)
            return (null, $"At most {AdminConfigRequestRules.MaxPendingPerThread} pending admin configuration requests are allowed per thread.");

        var resolver = services.GetRequiredService<IHostResolver>();
        var floor = services.GetRequiredService<GuardFloor>();
        var clock = services.GetRequiredService<TimeProvider>();

        var req = new AdminConfigRequest
        {
            Id = Guid.NewGuid(),
            OrgId = ctx.Org.Value,
            RoomId = ctx.Room.Value,
            ThreadId = ctx.Thread.Value,
            TurnId = ctx.Turn.Value,
            Agent = ctx.Agent.Value,
            TargetPersonId = ctx.Speaker.Value,
            Audience = [ctx.Speaker.Value],
            Target = target,
            Description = description,
            Status = AdminConfigRequestStatus.Pending,
            CreatedAt = clock.GetUtcNow(),
        };

        string? buildErr = target switch
        {
            AdminConfigTarget.Provider => await PopulateProviderAsync(req, root, ctx, resolver, floor, ct),
            AdminConfigTarget.Search => await PopulateSearchAsync(req, root, resolver, floor, ct),
            AdminConfigTarget.Voice => await PopulateVoiceAsync(req, root, resolver, floor, ct),
            AdminConfigTarget.ImageGen => await PopulateImageGenAsync(req, root, resolver, floor, ct),
            AdminConfigTarget.Channel => await PopulateChannelAsync(req, root, ctx, q, ct),
            AdminConfigTarget.McpServer => await PopulateMcpAsync(req, root, services, resolver, floor, ct),
            _ => "Unsupported target.",
        };

        if (buildErr is not null)
            return (null, buildErr);

        // Server-authored title strictly from validated target + preset + host/channel/mcp name
        req.Title = AdminConfigRequestRules.BuildServerTitle(
            req.Target, req.PresetId, req.EndpointUrl, req.ChannelId, req.ChannelAgentId, req.McpName, req.McpSlug);

        return (req, null);
    }

    private static async Task<string?> PopulateProviderAsync(
        AdminConfigRequest req,
        JsonElement root,
        TurnContext ctx,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (!AdminToolHelpers.TryGetOptionalString(root, "preset", out _, out var rawPreset, out var err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "provider_name", out _, out var rawProvName, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "provider_kind", out _, out var rawProvKind, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "base_url", out _, out var rawUrl, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "suggested_model", out _, out var rawModel, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "switch_agent_id", out _, out var rawSwitchAgent, out err)) return err;

        var presetId = (rawPreset ?? rawProvName ?? "custom").Trim().ToLowerInvariant();
        req.PresetId = presetId;
        req.SuggestedModel = string.IsNullOrWhiteSpace(rawModel) ? null : rawModel.Trim();
        req.SwitchAgentId = string.IsNullOrWhiteSpace(rawSwitchAgent) ? ctx.Agent.Value : rawSwitchAgent.Trim();

        if (ProviderPresets.TryGetLlmProvider(presetId, out var preset))
        {
            // Anti-phishing: refuse any LLM-supplied base_url that differs from the canonical hosted preset URL!
            if (!string.IsNullOrWhiteSpace(rawUrl) && !ProviderPresets.MatchesPresetUrl(preset, rawUrl))
                return $"Preset \"{preset.Id}\" uses canonical URL {preset.BaseUrl} and does not accept a custom base_url override.";

            req.ProviderName = string.IsNullOrWhiteSpace(rawProvName) ? preset.Id : rawProvName.Trim().ToLowerInvariant();
            if (!ValidProviderSlug().IsMatch(req.ProviderName))
                return "Provider name must be 2–32 lowercase letters, digits, or dashes starting with a letter.";
            req.ProviderKind = preset.Kind;
            req.EndpointUrl = preset.BaseUrl;
            req.IsPinnedPreset = true;
            req.AllowKeyless = false;
            req.SuggestedModel ??= preset.DefaultModel;
            return null;
        }

        if (presetId is "ollama" or "lmstudio")
        {
            var defaultUrl = presetId == "ollama" ? "http://localhost:11434/v1" : "http://localhost:1234/v1";
            var url = string.IsNullOrWhiteSpace(rawUrl) ? defaultUrl : rawUrl.Trim();
            if (!LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(url))
                return $"Local preset \"{presetId}\" requires a local http/https URL (localhost, host.docker.internal, or private LAN IP).";
            var (_, localGuardErr) = await AdminUrlGuard.ValidateCustomUrlAsync(url, resolver, floor, allowQuery: false, ct);
            if (localGuardErr is not null)
                return localGuardErr;
            req.ProviderName = string.IsNullOrWhiteSpace(rawProvName) ? presetId : rawProvName.Trim().ToLowerInvariant();
            if (!ValidProviderSlug().IsMatch(req.ProviderName))
                return "Provider name must be 2–32 lowercase letters, digits, or dashes starting with a letter.";
            req.ProviderKind = "openai-compatible";
            req.EndpointUrl = url;
            req.IsPinnedPreset = false;
            req.AllowKeyless = true;
            return null;
        }

        if (presetId == "chatgpt")
        {
            req.ProviderName = string.IsNullOrWhiteSpace(rawProvName) ? "chatgpt" : rawProvName.Trim().ToLowerInvariant();
            if (!ValidProviderSlug().IsMatch(req.ProviderName))
                return "Provider name must be 2–32 lowercase letters, digits, or dashes starting with a letter.";
            req.ProviderKind = "chatgpt-account";
            req.EndpointUrl = null;
            req.IsPinnedPreset = true;
            req.AllowKeyless = true;
            return null;
        }

        // Custom OpenAI-compatible (or Anthropic-compatible) endpoint
        req.PresetId = "custom";
        req.ProviderName = string.IsNullOrWhiteSpace(rawProvName) ? "custom-llm" : rawProvName.Trim().ToLowerInvariant();
        if (!ValidProviderSlug().IsMatch(req.ProviderName))
            return "Provider name must be 2–32 lowercase letters, digits, or dashes starting with a letter.";
        req.ProviderKind = string.Equals(rawProvKind?.Trim(), "anthropic", StringComparison.OrdinalIgnoreCase)
            ? "anthropic"
            : string.Equals(rawProvKind?.Trim(), "gemini", StringComparison.OrdinalIgnoreCase)
                ? "gemini"
                : "openai-compatible";

        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            var (uri, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(rawUrl, resolver, floor, allowQuery: false, ct);
            if (urlErr is not null) return urlErr;
            req.EndpointUrl = uri!.ToString().TrimEnd('/');
            req.AllowKeyless = req.ProviderKind == "openai-compatible" && LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(req.EndpointUrl);
        }
        else
        {
            req.EndpointUrl = null;
            req.AllowKeyless = false;
        }
        req.IsPinnedPreset = false;
        return null;
    }

    private static async Task<string?> PopulateSearchAsync(
        AdminConfigRequest req,
        JsonElement root,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (!AdminToolHelpers.TryGetOptionalString(root, "preset", out _, out var rawPreset, out var err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "base_url", out _, out var rawUrl, out err)) return err;

        var presetId = (rawPreset ?? SearchSetting.Brave).Trim().ToLowerInvariant();
        if (presetId == SearchSetting.Brave)
        {
            if (ProviderPresets.TryGetHosted("brave", out var bravePreset)
                && !string.IsNullOrWhiteSpace(rawUrl)
                && !ProviderPresets.MatchesPresetUrl(bravePreset, rawUrl))
            {
                return $"Preset \"brave\" uses canonical URL {bravePreset.BaseUrl} and does not accept a custom base_url override.";
            }
            req.PresetId = SearchSetting.Brave;
            req.EndpointUrl = ProviderPresets.TryGetHosted("brave", out var bp) ? bp.BaseUrl : null;
            req.IsPinnedPreset = true;
            req.AllowKeyless = false;
            return null;
        }

        if (presetId == SearchSetting.Searxng)
        {
            req.PresetId = SearchSetting.Searxng;
            req.IsPinnedPreset = false;
            req.AllowKeyless = true;
            if (!string.IsNullOrWhiteSpace(rawUrl))
            {
                var (uri, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(rawUrl, resolver, floor, allowQuery: false, ct);
                if (urlErr is not null) return urlErr;
                req.EndpointUrl = uri!.ToString().TrimEnd('/');
            }
            return null;
        }

        return "For search, parameter \"preset\" must be \"brave\" or \"searxng\".";
    }

    private static async Task<string?> PopulateVoiceAsync(
        AdminConfigRequest req,
        JsonElement root,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (!AdminToolHelpers.TryGetOptionalString(root, "preset", out _, out var rawPreset, out var err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "provider_name", out _, out var rawProvName, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "base_url", out _, out var rawUrl, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "voice_capability", out _, out var rawCap, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "suggested_model", out _, out var rawModel, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "voice_id", out _, out var rawVoiceId, out err)) return err;

        var presetId = VoiceProviderKinds.Normalize(rawPreset ?? VoiceProviderKinds.ElevenLabs);
        var cap = (rawCap ?? "both").Trim().ToLowerInvariant();
        if (cap is not ("stt" or "tts" or "both"))
            return "Parameter \"voice_capability\" must be \"stt\", \"tts\", or \"both\".";

        req.PresetId = presetId;
        req.VoiceCapability = cap;
        req.SuggestedModel = string.IsNullOrWhiteSpace(rawModel) ? null : rawModel.Trim();
        req.VoiceId = string.IsNullOrWhiteSpace(rawVoiceId) ? null : rawVoiceId.Trim();

        switch (presetId)
        {
            case VoiceProviderKinds.ElevenLabs:
                if (ProviderPresets.TryGetHosted("elevenlabs", out var elPreset)
                    && !string.IsNullOrWhiteSpace(rawUrl)
                    && !ProviderPresets.MatchesPresetUrl(elPreset, rawUrl))
                {
                    return $"Preset \"elevenlabs\" uses canonical URL {elPreset.BaseUrl} and does not accept a custom base_url override.";
                }
                req.EndpointUrl = VoiceSettings.DefaultElevenLabsBaseUrl;
                req.IsPinnedPreset = true;
                req.AllowKeyless = false;
                return null;

            case VoiceProviderKinds.OpenAiCustom:
                req.IsPinnedPreset = false;
                if (!string.IsNullOrWhiteSpace(rawUrl))
                {
                    var (uri, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(rawUrl, resolver, floor, allowQuery: false, ct);
                    if (urlErr is not null) return urlErr;
                    req.EndpointUrl = uri!.ToString().TrimEnd('/');
                    req.AllowKeyless = LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(req.EndpointUrl);
                }
                else
                {
                    req.AllowKeyless = true;
                }
                return null;

            case VoiceProviderKinds.Provider:
                if (string.IsNullOrWhiteSpace(rawProvName))
                    return "Parameter \"provider_name\" is required when voice preset is \"provider\".";
                req.ProviderName = rawProvName.Trim();
                req.IsPinnedPreset = true;
                req.AllowKeyless = true;
                return null;

            case VoiceProviderKinds.Edge:
            case VoiceProviderKinds.Browser:
                req.IsPinnedPreset = true;
                req.AllowKeyless = true;
                return null;

            default:
                return "For voice, parameter \"preset\" must be elevenlabs, openai-custom, provider, edge, or browser.";
        }
    }

    private static async Task<string?> PopulateImageGenAsync(
        AdminConfigRequest req,
        JsonElement root,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (!AdminToolHelpers.TryGetOptionalString(root, "preset", out _, out var rawPreset, out var err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "provider_name", out _, out var rawProvName, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "base_url", out _, out var rawUrl, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "suggested_model", out _, out var rawModel, out err)) return err;

        var presetId = (rawPreset ?? ImageGenSetting.OpenAi).Trim().ToLowerInvariant();
        if (!ImageGenSetting.IsValidKind(presetId))
            return "For image_gen, parameter \"preset\" must be openai, gemini, openai-custom, provider, or chatgpt-account.";

        req.PresetId = presetId;
        req.SuggestedModel = string.IsNullOrWhiteSpace(rawModel) ? ImageGenSetting.DefaultModelFor(presetId) : rawModel.Trim();

        switch (presetId)
        {
            case ImageGenSetting.OpenAi:
                if (!string.IsNullOrWhiteSpace(rawUrl)
                    && !string.Equals(ProviderPresets.NormalizeUrlForCompare(rawUrl), ProviderPresets.NormalizeUrlForCompare(ImageGenSetting.DefaultOpenAiBaseUrl), StringComparison.Ordinal))
                {
                    return $"Preset \"openai\" uses canonical URL {ImageGenSetting.DefaultOpenAiBaseUrl} and does not accept a custom base_url override.";
                }
                req.EndpointUrl = ImageGenSetting.DefaultOpenAiBaseUrl;
                req.IsPinnedPreset = true;
                req.AllowKeyless = false;
                return null;

            case ImageGenSetting.Gemini:
                if (!string.IsNullOrWhiteSpace(rawUrl)
                    && !string.Equals(ProviderPresets.NormalizeUrlForCompare(rawUrl), ProviderPresets.NormalizeUrlForCompare(ImageGenSetting.DefaultGeminiBaseUrl), StringComparison.Ordinal))
                {
                    return $"Preset \"gemini\" uses canonical URL {ImageGenSetting.DefaultGeminiBaseUrl} and does not accept a custom base_url override.";
                }
                req.EndpointUrl = ImageGenSetting.DefaultGeminiBaseUrl;
                req.IsPinnedPreset = true;
                req.AllowKeyless = false;
                return null;

            case ImageGenSetting.OpenAiCustom:
                req.IsPinnedPreset = false;
                if (!string.IsNullOrWhiteSpace(rawUrl))
                {
                    var (uri, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(rawUrl, resolver, floor, allowQuery: false, ct);
                    if (urlErr is not null) return urlErr;
                    req.EndpointUrl = uri!.ToString().TrimEnd('/');
                    req.AllowKeyless = LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(req.EndpointUrl);
                }
                else
                {
                    req.AllowKeyless = true;
                }
                return null;

            case ImageGenSetting.Provider:
                if (string.IsNullOrWhiteSpace(rawProvName))
                    return "Parameter \"provider_name\" is required when image_gen preset is \"provider\".";
                req.ProviderName = rawProvName.Trim();
                req.IsPinnedPreset = true;
                req.AllowKeyless = true;
                return null;

            case ImageGenSetting.ChatGptAccount:
                req.IsPinnedPreset = true;
                req.AllowKeyless = true;
                return null;

            default:
                return "Unsupported image_gen preset.";
        }
    }

    private static async Task<string?> PopulateChannelAsync(
        AdminConfigRequest req,
        JsonElement root,
        TurnContext ctx,
        IQuerySession q,
        CancellationToken ct)
    {
        if (!AdminToolHelpers.TryGetOptionalString(root, "channel_id", out _, out var rawChannel, out var err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "preset", out _, out var rawPreset, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "agent_id", out _, out var rawAgentId, out err)) return err;

        var channelId = (rawChannel ?? rawPreset ?? "").Trim().ToLowerInvariant();
        if (channelId is not ("telegram" or "discord" or "slack"))
            return "For channel, parameter \"channel_id\" (or \"preset\") must be \"telegram\", \"discord\", or \"slack\".";

        string? agentId = null;
        if (!string.IsNullOrWhiteSpace(rawAgentId))
        {
            agentId = rawAgentId.Trim();
            var agent = await q.LoadAsync<AgentDefinition>(agentId, ct);
            if (agent is null || agent.OrgId != ctx.Org.Value)
                return $"Agent '{agentId}' does not exist in this organization.";
        }

        req.PresetId = channelId;
        req.ChannelId = channelId;
        req.ChannelAgentId = agentId;
        req.IsPinnedPreset = true;
        req.AllowKeyless = false;
        return null;
    }

    private static async Task<string?> PopulateMcpAsync(
        AdminConfigRequest req,
        JsonElement root,
        IServiceProvider services,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (!AdminToolHelpers.TryGetOptionalString(root, "mcp_name", out _, out var rawName, out var err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "mcp_slug", out _, out var rawSlug, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "transport", out _, out var rawTransport, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "preset", out _, out var rawPreset, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "base_url", out _, out var rawUrl, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "auth_kind", out _, out var rawAuth, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "auth_header_name", out _, out var rawHeader, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "trust", out _, out var rawTrust, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalString(root, "command", out _, out var rawCmd, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalStringList(root, "args", out _, out var rawArgs, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalStringList(root, "secret_env_keys", out _, out var rawSecretEnvKeys, out err)) return err;
        if (!AdminToolHelpers.TryGetOptionalBool(root, "auto_enable_tools", out var hasAutoEnable, out var autoEnable, out err)) return err;

        var name = string.IsNullOrWhiteSpace(rawName) ? rawSlug?.Trim() : rawName.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return "Parameter \"mcp_name\" (or \"mcp_slug\") is required for target \"mcp_server\".";
        if (name.Length > McpRules.MaxNameLength)
            return $"Parameter \"mcp_name\" must be at most {McpRules.MaxNameLength} characters.";

        if (!Mcp.McpManagementHelpers.TryResolveSlug(rawSlug, name, out var slug, out var slugErr))
            return slugErr;

        var transportRaw = rawTransport ?? (rawPreset is "http" or "stdio" ? rawPreset : null);
        if (!McpRules.TryParseTransportKind(transportRaw, out var transport))
            return "Parameter \"transport\" must be \"http\" or \"stdio\".";

        if (!McpRules.TryParseTrustLevel(rawTrust, out var trust))
            return "Parameter \"trust\" must be \"trusted\" or \"untrusted\".";

        req.McpName = name;
        req.McpSlug = slug;
        req.McpTransport = McpRules.ToWireTransportKind(transport);
        req.PresetId = req.McpTransport;
        req.McpTrust = McpRules.ToWireTrustLevel(trust);
        req.McpAutoEnableTools = hasAutoEnable && autoEnable is { } ae ? ae : true;

        if (transport == McpTransportKind.Stdio)
        {
            if (!McpRules.TryValidateCommand(rawCmd, out var command, out var cmdErr))
                return cmdErr;
            if (!McpRules.TryValidateArgs(rawArgs, out var args, out var argsErr))
                return argsErr;

            var secretKeys = new List<string>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawKey in rawSecretEnvKeys)
            {
                if (!McpRules.TryValidateEnvKey(rawKey, out var cleanKey, out var keyErr))
                    return keyErr;
                if (seenKeys.Add(cleanKey))
                    secretKeys.Add(cleanKey);
            }

            var plainEnv = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("plain_env", out var plainEl) && plainEl.ValueKind != JsonValueKind.Null)
            {
                if (plainEl.ValueKind != JsonValueKind.Object)
                    return "Parameter \"plain_env\" must be an object mapping strings to strings.";
                foreach (var prop in plainEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String)
                        return $"Entry \"{prop.Name}\" in \"plain_env\" must be a string.";
                    if (!McpRules.TryValidateEnvKey(prop.Name, out var cleanKey, out var keyErr))
                        return keyErr;
                    if (McpRules.LooksLikeSecretEnvKey(cleanKey))
                        return $"Environment variable \"{cleanKey}\" looks like a secret. Pass its name in \"secret_env_keys\" instead of \"plain_env\".";
                    if (seenKeys.Contains(cleanKey))
                        return $"Duplicate environment variable \"{cleanKey}\".";
                    plainEnv[cleanKey] = prop.Value.GetString()!;
                }
            }

            if (secretKeys.Count + plainEnv.Count > McpRules.MaxEnvVars)
                return $"At most {McpRules.MaxEnvVars} environment variables are allowed.";

            if (secretKeys.Count > 0 && !services.GetRequiredService<SecretKey>().Present)
                return "Secrets encryption key is not configured on this server.";

            req.McpCommand = command;
            req.McpArgs = args;
            req.McpPlainEnv = plainEnv;
            req.McpSecretEnvKeys = secretKeys;
            req.McpAuthKind = "none";
            req.IsPinnedPreset = false;
            req.AllowKeyless = secretKeys.Count == 0;
            return null;
        }

        // HTTP MCP
        if (!McpRules.TryNormalizeUrl(rawUrl, out var uri, out var urlErr))
            return urlErr;
        var (_, ssrfErr) = await AdminUrlGuard.ValidateCustomUrlAsync(uri.ToString(), resolver, floor, allowQuery: true, ct);
        if (ssrfErr is not null)
            return ssrfErr;

        if (!McpRules.TryParseAuthKind(rawAuth, out var authKind))
            return "Parameter \"auth_kind\" must be \"none\", \"bearer\", \"header\", or \"oauth\".";

        string? headerName = null;
        if (authKind == McpAuthKind.Header && !McpRules.TryValidateHeaderName(rawHeader, out headerName, out var hdrErr))
            return hdrErr;

        if (authKind != McpAuthKind.None && !services.GetRequiredService<SecretKey>().Present)
            return "Secrets encryption key is not configured on this server.";

        req.EndpointUrl = uri.ToString();
        req.McpAuthKind = McpRules.ToWireAuthKind(authKind);
        req.McpAuthHeaderName = headerName;
        req.IsPinnedPreset = false;
        req.AllowKeyless = authKind is McpAuthKind.None or McpAuthKind.OAuth;
        return null;
    }
}
