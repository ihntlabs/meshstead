using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Config;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Decisions;
using Meshstead.ImageGen;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Search;
using Meshstead.Voice;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Admin;

/// <summary>
/// <c>admin_manage_capabilities</c>: non-secret org capability toggles &amp; updates (search off/SearXNG, voice off/browser/edge/provider-reuse,
/// image_gen off/provider-reuse/chatgpt-account/size/quality, bundled plugins enable/disable, channels disable/pause).
/// Strictly unkeyed (<c>TurnKey = null</c>) single-call admin approval. Refuses raw secrets and points to <c>admin_request_config</c>.
/// </summary>
public sealed class AdminManageCapabilitiesTool : ITool
{
    public const string Name = "admin_manage_capabilities";
    public const string Group = AdminManageAgentTool.Group;

    private const string Schema = """
        {
          "type": "object",
          "required": ["target"],
          "properties": {
            "target": {
              "type": "string",
              "enum": ["search", "voice", "image_gen", "decision_classifier", "plugin", "channel"],
              "description": "Which org capability to configure (non-secret changes only)."
            },
            "kind": {
              "type": "string",
              "description": "For search: off, searxng. For image_gen: off, provider, chatgpt-account. For decision_classifier: off, gemini-provider."
            },
            "url": {
              "type": "string",
              "description": "For search (searxng): SearXNG server http/https URL."
            },
            "provider": {
              "type": "string",
              "description": "For voice or image_gen with kind=provider: configured OpenAI-compatible provider id."
            },
            "model": {
              "type": "string",
              "description": "For image_gen or voice: model identifier."
            },
            "default_size": {
              "type": "string",
              "enum": ["auto", "1024x1024", "1536x1024", "1024x1536"],
              "description": "For image_gen: default image size."
            },
            "default_quality": {
              "type": "string",
              "enum": ["auto", "low", "medium", "high"],
              "description": "For image_gen: default quality."
            },
            "stt_enabled": { "type": "boolean", "description": "For voice: enable/disable speech-to-text." },
            "stt_kind": { "type": "string", "enum": ["browser", "provider"], "description": "For voice: non-secret STT kind." },
            "stt_provider": { "type": "string", "description": "For voice: OpenAI-compatible provider slug for STT." },
            "stt_model": { "type": "string", "description": "For voice: STT model id." },
            "tts_enabled": { "type": "boolean", "description": "For voice: enable/disable text-to-speech." },
            "tts_kind": { "type": "string", "enum": ["edge", "provider"], "description": "For voice: non-secret TTS kind." },
            "tts_provider": { "type": "string", "description": "For voice: OpenAI-compatible provider slug for TTS." },
            "tts_model": { "type": "string", "description": "For voice: TTS model id." },
            "tts_voice": { "type": "string", "description": "For voice: TTS voice name." },
            "max_audio_bytes": { "type": "integer", "description": "For voice: max upload audio size in bytes." },
            "plugin_id": { "type": "string", "description": "For plugin: bundled plugin id (e.g. github, home_assistant, mail_calendar)." },
            "channel_id": { "type": "string", "enum": ["telegram", "discord", "slack"], "description": "For channel: messaging platform." },
            "agent_id": { "type": ["string", "null"], "description": "For channel: optional dedicated agent bot id (omit for org-wide bot)." },
            "enabled": { "type": "boolean", "description": "For plugin or channel: enable or disable/pause." },
            "timeout_ms": { "type": "integer", "description": "For decision_classifier: timeout in milliseconds (250-10000)." },
            "confidence_threshold": { "type": "number", "description": "For decision_classifier: confidence threshold (0.50-0.99)." },
            "triage_optional_turns": { "type": "boolean", "description": "For decision_classifier: triage shared-room optional turns." },
            "route_model_complexity": { "type": "boolean", "description": "For decision_classifier: route upfront task complexity to the agent's escalation model." },
            "auto_adjust_reasoning_effort": { "type": "boolean", "description": "For decision_classifier: auto-select reasoning effort (Low/Medium/High) when unset." },
            "gate_background_learners": { "type": "boolean", "description": "For decision_classifier: gate MemoryLearner and SkillReviewer no-op runs." }
          }
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Update non-secret organization capabilities (search off/SearXNG, voice off/browser/edge/provider-reuse, image_gen off/provider/ChatGPT-reuse, bundled plugins enable/disable, or disable/pause channels). Requires explicit admin approval. Never pass secrets—use admin_request_config instead.",
        Schema,
        ToolEffect.Write,
        ToolLimits.Ordinary,
        Group: Group);

    private sealed record SearchPlan(string Kind, string? Url);
    private sealed record VoicePlan(
        bool? SttEnabled, string? SttKind, string? SttProvider, string? SttModel,
        bool? TtsEnabled, string? TtsKind, string? TtsProvider, string? TtsModel, string? TtsVoice,
        long? MaxAudioBytes);
    private sealed record ImageGenPlan(string Kind, string? Provider, string? Model, string? DefaultSize, string? DefaultQuality);
    private sealed record DecisionClassifierPlan(
        string Kind, string? Provider, string? Model, int? TimeoutMs, double? ConfidenceThreshold,
        bool? TriageOptionalTurns, bool? RouteModelComplexity, bool? AutoAdjustReasoningEffort, bool? GateBackgroundLearners);
    private sealed record PluginPlan(PluginInfo Plugin, bool Enabled);
    private sealed record ChannelPlan(string ChannelId, string? AgentId, Guid ConfigId, bool Enabled, ChannelConfig Existing);

    private sealed record ValidatedPlan(
        string Target,
        Person Admin,
        SearchPlan? Search = null,
        VoicePlan? Voice = null,
        ImageGenPlan? ImageGen = null,
        DecisionClassifierPlan? DecisionClassifier = null,
        PluginPlan? Plugin = null,
        ChannelPlan? Channel = null);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ApprovalNeed.Fails(failure);

        // Strictly unkeyed (TurnKey = null, StandingKey = null): always requires explicit single-call approval.
        return new ApprovalNeed(BuildSummary(plan!), Scope.Org(ctx.Org));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var vis = Visibility.Of(Workspaces.For(ctx).Scope);
        var (plan, failure) = await ValidateAsync(call.ArgumentsJson, ctx, services, ct);
        if (failure is not null)
            return ToolResult.Fail(failure, vis);

        var p = plan!;
        var db = services.GetRequiredService<IDocumentStore>();
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();

        await using var session = db.LightweightSession();
        switch (p.Target)
        {
            case "search":
            {
                var sp = p.Search!;
                var existing = await session.LoadAsync<SearchSetting>(ctx.Org.Value, ct);
                if (sp.Kind == "off")
                {
                    if (existing is not null) session.Delete(existing);
                    await session.SaveChangesAsync(ct);
                    return ToolResult.Ok(JsonSerializer.Serialize(new { target = "search", kind = "off" }, AdminToolHelpers.JsonOptions), vis);
                }

                var setting = existing ?? new SearchSetting { Id = ctx.Org.Value };
                setting.Kind = SearchSetting.Searxng;
                setting.Url = sp.Url;
                setting.ProtectedKey = null;
                setting.KeyLast4 = null;
                setting.UpdatedAt = now;
                setting.UpdatedBy = p.Admin.Id;
                session.Store(setting);
                await session.SaveChangesAsync(ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "search",
                    kind = setting.Kind,
                    url = setting.Url,
                }, AdminToolHelpers.JsonOptions), vis);
            }

            case "voice":
            {
                var vp = p.Voice!;
                var setting = await session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(ctx.Org.Value), ct)
                    ?? new VoiceSettings { Id = VoiceSettings.IdFor(ctx.Org.Value), OrgId = ctx.Org.Value };
                setting.OrgId = ctx.Org.Value;
                if (vp.SttEnabled is { } se) setting.SttEnabled = se;
                if (vp.SttKind is not null)
                {
                    setting.SttKind = vp.SttKind;
                    setting.SttProvider = vp.SttKind == VoiceProviderKinds.Provider ? vp.SttProvider : null;
                    setting.SttBaseUrl = null;
                    setting.SttProtectedKey = null;
                    setting.SttKeyLast4 = null;
                }
                else if (vp.SttProvider is not null && VoiceProviderKinds.Normalize(setting.SttKind) == VoiceProviderKinds.Provider)
                {
                    setting.SttProvider = vp.SttProvider;
                }
                if (vp.SttModel is not null) setting.SttModel = vp.SttModel;

                if (vp.TtsEnabled is { } te) setting.TtsEnabled = te;
                if (vp.TtsKind is not null)
                {
                    setting.TtsKind = vp.TtsKind;
                    setting.TtsProvider = vp.TtsKind == VoiceProviderKinds.Provider ? vp.TtsProvider : null;
                    setting.TtsBaseUrl = null;
                    setting.TtsProtectedKey = null;
                    setting.TtsKeyLast4 = null;
                }
                else if (vp.TtsProvider is not null && VoiceProviderKinds.Normalize(setting.TtsKind) == VoiceProviderKinds.Provider)
                {
                    setting.TtsProvider = vp.TtsProvider;
                }
                if (vp.TtsModel is not null) setting.TtsModel = vp.TtsModel;
                if (vp.TtsVoice is not null) setting.TtsVoice = vp.TtsVoice;
                if (vp.MaxAudioBytes is { } mab) setting.MaxAudioBytes = mab;
                setting.UpdatedAt = now;
                setting.UpdatedBy = p.Admin.Id;

                session.Store(setting);
                await session.SaveChangesAsync(ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "voice",
                    stt_enabled = setting.SttEnabled,
                    stt_kind = setting.SttKind,
                    stt_provider = setting.SttProvider,
                    stt_model = setting.SttModel,
                    tts_enabled = setting.TtsEnabled,
                    tts_kind = setting.TtsKind,
                    tts_provider = setting.TtsProvider,
                    tts_model = setting.TtsModel,
                    tts_voice = setting.TtsVoice,
                }, AdminToolHelpers.JsonOptions), vis);
            }

            case "image_gen":
            {
                var ip = p.ImageGen!;
                var existing = await session.LoadAsync<ImageGenSetting>(ctx.Org.Value, ct);
                if (ip.Kind == "off")
                {
                    var chatGpt = services.GetService<IChatGptImageGenAccess>();
                    var hasChatGpt = chatGpt is not null && await chatGpt.IsAvailableAsync(ctx.Org.Value, ct);
                    if (hasChatGpt)
                    {
                        session.Store(new ImageGenSetting
                        {
                            Id = ctx.Org.Value,
                            Kind = "off",
                            Disabled = true,
                            UpdatedAt = now,
                            UpdatedBy = p.Admin.Id,
                        });
                    }
                    else if (existing is not null)
                    {
                        session.Delete(existing);
                    }
                    await session.SaveChangesAsync(ct);
                    return ToolResult.Ok(JsonSerializer.Serialize(new { target = "image_gen", kind = "off" }, AdminToolHelpers.JsonOptions), vis);
                }

                var setting = existing ?? new ImageGenSetting { Id = ctx.Org.Value };
                setting.Disabled = false;
                setting.Kind = ip.Kind;
                setting.ProviderName = ip.Kind == ImageGenSetting.Provider ? ip.Provider : null;
                setting.Url = null;
                setting.ProtectedKey = null;
                setting.KeyLast4 = null;
                setting.Model = ip.Model ?? (existing?.Kind == ip.Kind ? existing.Model : null) ?? ImageGenSetting.DefaultModelFor(ip.Kind);
                if (ip.DefaultSize is not null) setting.DefaultSize = ip.DefaultSize.ToLowerInvariant();
                if (ip.DefaultQuality is not null) setting.DefaultQuality = ip.DefaultQuality.ToLowerInvariant();
                setting.UpdatedAt = now;
                setting.UpdatedBy = p.Admin.Id;
                session.Store(setting);
                await session.SaveChangesAsync(ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "image_gen",
                    kind = setting.Kind,
                    provider = setting.ProviderName,
                    model = setting.Model,
                    default_size = setting.DefaultSize,
                    default_quality = setting.DefaultQuality,
                }, AdminToolHelpers.JsonOptions), vis);
            }

            case "decision_classifier":
            {
                var dp = p.DecisionClassifier!;
                var existing = await session.LoadAsync<DecisionClassifierSetting>(ctx.Org.Value, ct);
                if (dp.Kind == "off")
                {
                    if (existing is not null) session.Delete(existing);
                    await session.SaveChangesAsync(ct);
                    return ToolResult.Ok(JsonSerializer.Serialize(new { target = "decision_classifier", kind = "off" }, AdminToolHelpers.JsonOptions), vis);
                }

                var previousKind = existing?.Kind;
                var setting = existing ?? new DecisionClassifierSetting { Id = ctx.Org.Value };
                setting.Kind = dp.Kind;
                setting.ProviderName = dp.Provider;
                setting.Url = null;
                setting.ProtectedKey = null;
                setting.KeyLast4 = null;
                setting.Model = dp.Model ?? (previousKind == dp.Kind ? existing?.Model : null) ?? DecisionClassifierSetting.DefaultModelFor(dp.Kind);
                if (dp.TimeoutMs is { } tm) setting.TimeoutMs = tm;
                if (dp.ConfidenceThreshold is { } ctVal) setting.ConfidenceThreshold = ctVal;
                if (dp.TriageOptionalTurns is { } tot) setting.TriageOptionalTurns = tot;
                if (dp.RouteModelComplexity is { } rmc) setting.RouteModelComplexity = rmc;
                if (dp.AutoAdjustReasoningEffort is { } aare) setting.AutoAdjustReasoningEffort = aare;
                if (dp.GateBackgroundLearners is { } gbl) setting.GateBackgroundLearners = gbl;
                setting.UpdatedAt = now;
                setting.UpdatedBy = p.Admin.Id;
                session.Store(setting);
                await session.SaveChangesAsync(ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "decision_classifier",
                    kind = setting.Kind,
                    provider = setting.ProviderName,
                    model = setting.Model,
                    timeout_ms = setting.TimeoutMs,
                    confidence_threshold = setting.ConfidenceThreshold,
                    triage_optional_turns = setting.TriageOptionalTurns,
                    route_model_complexity = setting.RouteModelComplexity,
                    auto_adjust_reasoning_effort = setting.AutoAdjustReasoningEffort,
                    gate_background_learners = setting.GateBackgroundLearners,
                }, AdminToolHelpers.JsonOptions), vis);
            }

            case "plugin":
            {
                var pp = p.Plugin!;
                var org = await session.LoadAsync<Organization>(ctx.Org.Value, ct);
                if (org is null)
                    return ToolResult.Fail("Organization was not found.", vis);

                org.SetPluginEnabled(pp.Plugin.Id, pp.Enabled);
                session.Store(org);
                await session.SaveChangesAsync(ct);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "plugin",
                    plugin_id = pp.Plugin.Id,
                    name = pp.Plugin.Name,
                    enabled = pp.Enabled,
                }, AdminToolHelpers.JsonOptions), vis);
            }

            case "channel":
            {
                var cp = p.Channel!;
                var cfg = await session.LoadAsync<ChannelConfig>(cp.ConfigId, ct);
                if (cfg is null || cfg.OrgId != ctx.Org.Value)
                    return ToolResult.Fail($"No {cp.ChannelId} channel configuration was found.", vis);

                cfg.Enabled = cp.Enabled;
                cfg.UpdatedAt = now;
                cfg.UpdatedBy = p.Admin.Id;
                session.Store(cfg);
                await session.SaveChangesAsync(ct);

                services.GetService<IChannelConfigReloadNotifier>()?.NotifyChannelConfigChanged(cp.ChannelId);

                return ToolResult.Ok(JsonSerializer.Serialize(new
                {
                    target = "channel",
                    channel_id = cfg.ChannelId,
                    agent_id = cfg.AgentId,
                    enabled = cfg.Enabled,
                    bot_handle = cfg.BotHandle,
                }, AdminToolHelpers.JsonOptions), vis);
            }

            default:
                return ToolResult.Fail($"Unsupported target '{p.Target}'.", vis);
        }
    }

    private static async Task<(ValidatedPlan? Plan, string? Failure)> ValidateAsync(
        string rawJson, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!AdminToolHelpers.TryParseObject(rawJson, out var root, out var parseErr))
            return (null, parseErr);

        foreach (var prop in root.EnumerateObject())
        {
            if (AdminConfigRequestRules.ForbiddenSecretKeys.Contains(prop.Name))
                return (null, $"Secret parameter \"{prop.Name}\" is not allowed in admin_manage_capabilities. Use admin_request_config to collect API keys or bot tokens securely.");
        }

        var db = services.GetRequiredService<IDocumentStore>();
        await using var q = db.QuerySession();

        var (admin, authErr) = await AdminToolHelpers.AuthorizeActiveAdminAsync(ctx, q, "manage organization capabilities", ct);
        if (authErr is not null)
            return (null, authErr);

        if (!AdminToolHelpers.TryGetRequiredString(root, "target", out var target, out var targetErr))
            return (null, targetErr);

        switch (target)
        {
            case "search":
            {
                if (!AdminToolHelpers.TryGetRequiredString(root, "kind", out var rawKind, out var kindErr))
                    return (null, kindErr);
                var kind = rawKind.Trim().ToLowerInvariant();
                if (kind == SearchSetting.Brave)
                    return (null, "Configuring Brave Search requires an API key. Use admin_request_config(target=\"search\", preset=\"brave\") instead.");
                if (kind == "off")
                    return (new ValidatedPlan(target, admin!, Search: new SearchPlan("off", null)), null);
                if (kind != SearchSetting.Searxng)
                    return (null, "For search, parameter \"kind\" must be \"off\" or \"searxng\".");

                if (!AdminToolHelpers.TryGetRequiredString(root, "url", out var url, out var urlArgErr))
                    return (null, urlArgErr);
                var resolver = services.GetRequiredService<IHostResolver>();
                var floor = services.GetRequiredService<GuardFloor>();
                var (uri, ssrfErr) = await AdminUrlGuard.ValidateCustomUrlAsync(url, resolver, floor, allowQuery: false, ct);
                if (ssrfErr is not null)
                    return (null, ssrfErr);

                return (new ValidatedPlan(target, admin!, Search: new SearchPlan(SearchSetting.Searxng, uri!.ToString().TrimEnd('/'))), null);
            }

            case "voice":
            {
                if (!AdminToolHelpers.TryGetOptionalBool(root, "stt_enabled", out _, out var sttEnabled, out var err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "stt_kind", out _, out var rawSttKind, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "stt_provider", out _, out var sttProvider, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "stt_model", out _, out var sttModel, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalBool(root, "tts_enabled", out _, out var ttsEnabled, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "tts_kind", out _, out var rawTtsKind, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "tts_provider", out _, out var ttsProvider, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "tts_model", out _, out var ttsModel, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "tts_voice", out _, out var ttsVoice, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalInt(root, "max_audio_bytes", out _, out var maxAudio, out err)) return (null, err);

                string? sttKind = string.IsNullOrWhiteSpace(rawSttKind) ? null : rawSttKind.Trim().ToLowerInvariant();
                if (sttKind is VoiceProviderKinds.ElevenLabs or VoiceProviderKinds.OpenAiCustom)
                    return (null, $"Voice kind \"{sttKind}\" requires an endpoint/API key. Use admin_request_config(target=\"voice\", preset=\"{sttKind}\") instead.");
                if (sttKind is not null && sttKind is not (VoiceProviderKinds.Browser or VoiceProviderKinds.Provider))
                    return (null, "For non-secret STT updates, \"stt_kind\" must be \"browser\" or \"provider\".");

                string? ttsKind = string.IsNullOrWhiteSpace(rawTtsKind) ? null : rawTtsKind.Trim().ToLowerInvariant();
                if (ttsKind is VoiceProviderKinds.ElevenLabs or VoiceProviderKinds.OpenAiCustom)
                    return (null, $"Voice kind \"{ttsKind}\" requires an endpoint/API key. Use admin_request_config(target=\"voice\", preset=\"{ttsKind}\") instead.");
                if (ttsKind is not null && ttsKind is not (VoiceProviderKinds.Edge or VoiceProviderKinds.Provider))
                    return (null, "For non-secret TTS updates, \"tts_kind\" must be \"edge\" or \"provider\".");

                var providers = services.GetRequiredService<IAgentProviderCatalog>();
                if (sttKind == VoiceProviderKinds.Provider)
                {
                    if (await ValidateOpenAiCompatibleProviderAsync(providers, sttProvider, ct) is { } provErr)
                        return (null, provErr);
                }
                if (ttsKind == VoiceProviderKinds.Provider)
                {
                    if (await ValidateOpenAiCompatibleProviderAsync(providers, ttsProvider, ct) is { } provErr)
                        return (null, provErr);
                }
                if (maxAudio is { } m && (m < VoiceSettings.MinMaxAudioBytes || m > VoiceSettings.MaxAllowedAudioBytes))
                    return (null, $"max_audio_bytes must be between {VoiceSettings.MinMaxAudioBytes} and {VoiceSettings.MaxAllowedAudioBytes}.");

                return (new ValidatedPlan(target, admin!, Voice: new VoicePlan(
                    sttEnabled, sttKind, sttProvider?.Trim(), sttModel?.Trim(),
                    ttsEnabled, ttsKind, ttsProvider?.Trim(), ttsModel?.Trim(), ttsVoice?.Trim(),
                    maxAudio)), null);
            }

            case "image_gen":
            {
                if (!AdminToolHelpers.TryGetRequiredString(root, "kind", out var rawKind, out var kindErr))
                    return (null, kindErr);
                var kind = rawKind.Trim().ToLowerInvariant();
                if (kind is ImageGenSetting.OpenAi or ImageGenSetting.Gemini or ImageGenSetting.OpenAiCustom)
                    return (null, $"Image generation kind \"{kind}\" requires a key or custom endpoint. Use admin_request_config(target=\"image_gen\", preset=\"{kind}\") instead.");
                if (kind is not ("off" or ImageGenSetting.Provider or ImageGenSetting.ChatGptAccount))
                    return (null, "For non-secret image_gen updates, \"kind\" must be \"off\", \"provider\", or \"chatgpt-account\".");

                if (!AdminToolHelpers.TryGetOptionalString(root, "provider", out _, out var provider, out var err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "model", out _, out var model, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "default_size", out _, out var size, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "default_quality", out _, out var quality, out err)) return (null, err);

                if (size is not null && !ImageGenSetting.SupportedSizes.Contains(size.Trim()))
                    return (null, "default_size must be auto, 1024x1024, 1536x1024, or 1024x1536.");
                if (quality is not null && !ImageGenSetting.SupportedQualities.Contains(quality.Trim()))
                    return (null, "default_quality must be auto, low, medium, or high.");

                if (kind == ImageGenSetting.Provider)
                {
                    if (string.IsNullOrWhiteSpace(provider))
                        return (null, "Parameter \"provider\" is required when kind is \"provider\".");
                    var catalog = services.GetRequiredService<IAgentProviderCatalog>();
                    if (await ValidateOpenAiCompatibleProviderAsync(catalog, provider, ct) is { } provErr)
                        return (null, provErr);
                }
                else if (kind == ImageGenSetting.ChatGptAccount)
                {
                    var chatGpt = services.GetService<IChatGptImageGenAccess>();
                    if (chatGpt is null || !await chatGpt.IsAvailableAsync(ctx.Org.Value, ct))
                        return (null, "No linked ChatGPT account is available. Use admin_request_config(target=\"provider\", preset=\"chatgpt\") first.");
                }

                return (new ValidatedPlan(target, admin!, ImageGen: new ImageGenPlan(
                    kind, provider?.Trim(), model?.Trim(), size?.Trim(), quality?.Trim())), null);
            }

            case "decision_classifier":
            {
                if (!AdminToolHelpers.TryGetRequiredString(root, "kind", out var rawKind, out var kindErr))
                    return (null, kindErr);
                var kind = rawKind.Trim().ToLowerInvariant();
                if (kind is DecisionClassifierSetting.Gemini or DecisionClassifierSetting.Jev)
                    return (null, $"Decision classifier kind \"{kind}\" requires an API key. Configure it in Admin -> Capabilities.");
                if (kind is not ("off" or DecisionClassifierSetting.GeminiProvider))
                    return (null, "For non-secret decision_classifier updates, \"kind\" must be \"off\" or \"gemini-provider\".");

                if (!AdminToolHelpers.TryGetOptionalString(root, "provider", out _, out var provider, out var err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalString(root, "model", out _, out var model, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalInt(root, "timeout_ms", out _, out var timeoutMs, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalBool(root, "triage_optional_turns", out _, out var triageOptional, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalBool(root, "route_model_complexity", out _, out var routeComplexity, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalBool(root, "auto_adjust_reasoning_effort", out _, out var autoAdjustEffort, out err)) return (null, err);
                if (!AdminToolHelpers.TryGetOptionalBool(root, "gate_background_learners", out _, out var gateLearners, out err)) return (null, err);

                double? confidence = null;
                if (root.TryGetProperty("confidence_threshold", out var confEl) && confEl.ValueKind != JsonValueKind.Null)
                {
                    if (confEl.ValueKind != JsonValueKind.Number || !confEl.TryGetDouble(out var d) || !double.IsFinite(d))
                        return (null, "Parameter \"confidence_threshold\" must be a finite number.");
                    confidence = d;
                }

                if (timeoutMs is { } tm && (tm < DecisionClassifierSetting.MinTimeoutMs || tm > DecisionClassifierSetting.MaxTimeoutMs))
                    return (null, $"timeout_ms must be between {DecisionClassifierSetting.MinTimeoutMs} and {DecisionClassifierSetting.MaxTimeoutMs}.");
                if (confidence is { } c && (c < DecisionClassifierSetting.MinConfidenceThreshold || c > DecisionClassifierSetting.MaxConfidenceThreshold))
                    return (null, $"confidence_threshold must be between {DecisionClassifierSetting.MinConfidenceThreshold:0.00} and {DecisionClassifierSetting.MaxConfidenceThreshold:0.00}.");

                if (kind == DecisionClassifierSetting.GeminiProvider)
                {
                    if (string.IsNullOrWhiteSpace(provider))
                        return (null, "Parameter \"provider\" is required when kind is \"gemini-provider\".");
                    var catalog = services.GetRequiredService<IAgentProviderCatalog>();
                    var all = await catalog.ListProvidersAsync(ct);
                    var match = all.FirstOrDefault(p => string.Equals(p.Id, provider.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                        return (null, $"Provider '{provider.Trim()}' is not configured.");
                    if (!string.Equals(match.Kind, "gemini", StringComparison.OrdinalIgnoreCase))
                        return (null, $"Provider '{provider.Trim()}' has kind '{match.Kind}'; only 'gemini' providers can be reused here.");
                    provider = match.Id;
                }

                return (new ValidatedPlan(target, admin!, DecisionClassifier: new DecisionClassifierPlan(
                    kind, provider?.Trim(), model?.Trim(), timeoutMs, confidence, triageOptional, routeComplexity, autoAdjustEffort, gateLearners)), null);
            }

            case "plugin":
            {
                if (!AdminToolHelpers.TryGetRequiredString(root, "plugin_id", out var pluginId, out var pidErr))
                    return (null, pidErr);
                if (!AdminToolHelpers.TryGetOptionalBool(root, "enabled", out var hasEnabled, out var enabled, out var enErr))
                    return (null, enErr);
                if (!hasEnabled || enabled is null)
                    return (null, "Parameter \"enabled\" (boolean) is required for target \"plugin\".");

                var catalog = services.GetRequiredService<IPluginCatalog>();
                if (!catalog.TryGet(pluginId, out var info) || info is null)
                    return (null, $"Bundled plugin '{pluginId}' was not found.");

                return (new ValidatedPlan(target, admin!, Plugin: new PluginPlan(info, enabled.Value)), null);
            }

            case "channel":
            {
                if (!AdminToolHelpers.TryGetRequiredString(root, "channel_id", out var rawChannel, out var chErr))
                    return (null, chErr);
                var channelId = rawChannel.Trim().ToLowerInvariant();
                if (channelId is not ("telegram" or "discord" or "slack"))
                    return (null, "Parameter \"channel_id\" must be \"telegram\", \"discord\", or \"slack\".");

                if (!AdminToolHelpers.TryGetOptionalString(root, "agent_id", out _, out var rawAgentId, out var agErr))
                    return (null, agErr);
                if (!AdminToolHelpers.TryGetOptionalBool(root, "enabled", out var hasEnabled, out var enabled, out var enErr))
                    return (null, enErr);
                if (!hasEnabled || enabled is null)
                    return (null, "Parameter \"enabled\" (boolean) is required for target \"channel\".");

                var agentId = string.IsNullOrWhiteSpace(rawAgentId) ? null : rawAgentId.Trim();
                var configId = agentId is null
                    ? ChannelIds.ConfigId(ctx.Org.Value, channelId)
                    : ChannelIds.AgentConfigId(ctx.Org.Value, channelId, agentId);
                var existing = await q.LoadAsync<ChannelConfig>(configId, ct);
                if (existing is null || existing.OrgId != ctx.Org.Value)
                    return (null, $"No {channelId} channel is configured{(agentId is null ? "" : $" for @{agentId}")}. Use admin_request_config(target=\"channel\", channel_id=\"{channelId}\") to connect one.");

                if (enabled.Value && string.IsNullOrEmpty(existing.ProtectedSecret))
                    return (null, $"Cannot enable {channelId} without a saved bot token. Use admin_request_config(target=\"channel\", channel_id=\"{channelId}\") instead.");

                return (new ValidatedPlan(target, admin!, Channel: new ChannelPlan(channelId, agentId, configId, enabled.Value, existing)), null);
            }

            default:
                return (null, "Parameter \"target\" must be one of: search, voice, image_gen, decision_classifier, plugin, channel.");
        }
    }

    private static async Task<string?> ValidateOpenAiCompatibleProviderAsync(
        IAgentProviderCatalog catalog, string? rawName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return "A configured OpenAI-compatible provider name is required.";
        var name = rawName.Trim();
        var all = await catalog.ListProvidersAsync(ct);
        var match = all.FirstOrDefault(p => string.Equals(p.Id, name, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return $"Provider '{name}' is not configured.";
        if (!string.Equals(match.Kind, "openai-compatible", StringComparison.OrdinalIgnoreCase))
            return $"Provider '{name}' has kind '{match.Kind}'; only 'openai-compatible' providers can be reused here.";
        return null;
    }

    private static string BuildSummary(ValidatedPlan p)
    {
        var sb = new StringBuilder();
        switch (p.Target)
        {
            case "search":
                sb.Append(p.Search!.Kind == "off"
                    ? "Disable web search"
                    : $"Configure SearXNG web search ({p.Search.Url})");
                break;
            case "voice":
                sb.Append("Update voice capability settings");
                if (p.Voice!.SttEnabled is { } se) sb.Append($"\nSTT: {(se ? "enabled" : "disabled")}");
                if (p.Voice.TtsEnabled is { } te) sb.Append($"\nTTS: {(te ? "enabled" : "disabled")}");
                break;
            case "image_gen":
                sb.Append(p.ImageGen!.Kind == "off"
                    ? "Disable image generation"
                    : $"Update image generation ({p.ImageGen.Kind})");
                break;
            case "decision_classifier":
                sb.Append(p.DecisionClassifier!.Kind == "off"
                    ? "Disable decision classifier"
                    : $"Update decision classifier ({p.DecisionClassifier.Kind})");
                break;
            case "plugin":
                sb.Append($"{(p.Plugin!.Enabled ? "Enable" : "Disable")} bundled plugin \"{p.Plugin.Plugin.Name}\" ({p.Plugin.Plugin.Id})");
                break;
            case "channel":
                var scope = p.Channel!.AgentId is null ? "org-wide" : $"for @{p.Channel.AgentId}";
                sb.Append($"{(p.Channel.Enabled ? "Enable" : "Pause/disable")} {p.Channel.ChannelId} channel ({scope})");
                break;
        }
        return sb.ToString();
    }
}
