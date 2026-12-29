using System.Net;
using System.Net.Sockets;
using System.Text;
using Marten;
using Meshstead.Addressing;
using Meshstead.Config;
using Meshstead.Agents;
using Meshstead.Channels;
using Meshstead.Channels.Discord;
using Meshstead.Channels.Slack;
using Meshstead.Channels.Telegram;
using Meshstead.Connections;
using Meshstead.ImageGen;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Providers.Anthropic;
using Meshstead.Providers.Gemini;
using Meshstead.Providers.ChatGpt;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Admin;
using Meshstead.Tools.Mcp;
using Meshstead.Voice;
using Meshstead.Web.Auth;
using Meshstead.Web.Channels;
using Meshstead.Web.Chat;
using Meshstead.Web.Connections;
using Meshstead.Web.OAuth;
using Meshstead.Web.Voice;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// Body of <c>POST /api/admin/config-requests/{id}/submit</c>.
/// Secrets are never logged or printed: <see cref="ToString"/> omits all secret values.
/// </summary>
public sealed record SubmitAdminConfigRequest(
    string? EndpointUrl = null,
    string? ApiKey = null,
    bool ClearKey = false,
    bool TestConnection = true,
    string? Model = null,
    bool SwitchAgent = false,
    string? VoiceId = null,
    string? BotToken = null,
    string? AppToken = null,
    string? Secret = null,
    Dictionary<string, string?>? SecretEnvValues = null,
    bool? AutoEnableTools = null)
{
    public override string ToString() =>
        $"{nameof(SubmitAdminConfigRequest)} {{ EndpointUrl = {EndpointUrl}, ClearKey = {ClearKey}, TestConnection = {TestConnection}, Model = {Model}, SwitchAgent = {SwitchAgent}, AutoEnableTools = {AutoEnableTools} }}";
}

public sealed record AdminConfigSubmitPlan(
    AdminConfigActionScene Scene,
    string OutcomeSummary,
    string ConfirmationText,
    StoredProvider? ProviderToStore = null,
    SearchSetting? SearchToStore = null,
    VoiceSettings? VoiceToStore = null,
    ImageGenSetting? ImageGenToStore = null,
    ChannelConfig? ChannelToStore = null,
    string? ChannelReloadId = null,
    McpServerStore.PreparedUpsert? PreparedMcp = null,
    InternalDestination? NewDestination = null,
    DestinationAudit? DestinationAudit = null,
    AgentDefinition? AgentToUpdate = null);

public static class SubmitAdminConfigRequestEndpoint
{
    public const string PresetUrlOverrideMessage = "Custom endpoint URLs are not allowed for a pinned hosted preset.";

    public static async Task<(ProblemDetails, AdminConfigSubmitPlan?)> LoadAsync(
        Guid id,
        SubmitAdminConfigRequest? body,
        [NotBody] Person caller,
        IQuerySession session,
        AdminConfigRequestStore configStore,
        IOrgSnapshotSource snapshots,
        ProviderDirectory providerDirectory,
        IProviderConnectionTester providerTester,
        ISecretProtector protector,
        SecretKey secretKey,
        IHostResolver resolver,
        GuardFloor floor,
        VoiceService voiceService,
        IChatGptImageGenAccess chatGptImageGen,
        ITelegramBotApi telegramApi,
        IDiscordBotApi discordApi,
        ISlackApi slackApi,
        McpServerStore mcpStore,
        IMcpClient mcpClient,
        IMcpStdioClient stdioClient,
        IMcpOAuthClient oauthClient,
        InternalDestinations destinations,
        PublicUrl publicUrl,
        TimeProvider clock,
        CancellationToken ct)
    {
        var (loadProblem, scene) = await AdminConfigRequestLoading.LoadActionAsync(
            id, caller, session, configStore, snapshots, ct);
        if (scene is null)
            return (loadProblem, null);

        if (!scene.CanSubmit)
            return (Refusals.Forbidden(), null);
        if (scene.Archived)
            return (Refusals.Conflict(RoomAccess.ArchivedTitle), null);
        if (scene.Request.Status != AdminConfigRequestStatus.Pending)
            return (Refusals.Conflict(CancelAdminConfigRequestEndpoint.AlreadyResolvedTitle), null);

        body ??= new SubmitAdminConfigRequest();
        var req = scene.Request;
        var now = clock.GetUtcNow();

        return req.Target switch
        {
            AdminConfigTarget.Provider => await PrepareProviderAsync(
                scene, body, caller, session, providerDirectory, providerTester, protector, resolver, floor, now, ct),
            AdminConfigTarget.Search => await PrepareSearchAsync(
                scene, body, caller, session, protector, resolver, floor, now, ct),
            AdminConfigTarget.Voice => await PrepareVoiceAsync(
                scene, body, caller, session, providerDirectory, voiceService, protector, resolver, floor, now, ct),
            AdminConfigTarget.ImageGen => await PrepareImageGenAsync(
                scene, body, caller, session, providerDirectory, chatGptImageGen, protector, resolver, floor, now, ct),
            AdminConfigTarget.Channel => await PrepareChannelAsync(
                scene, body, caller, session, telegramApi, discordApi, slackApi, protector, now, ct),
            AdminConfigTarget.McpServer => await PrepareMcpAsync(
                scene, body, caller, session, mcpStore, mcpClient, stdioClient, oauthClient, secretKey,
                destinations, resolver, floor, publicUrl, now, ct),
            _ => (Refusals.BadRequest("Unsupported configuration target."), null),
        };
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/config-requests/{id}/submit"), EmptyResponse]
    public static async Task<OutgoingMessages> Post(
        Guid id,
        SubmitAdminConfigRequest? body,
        [NotBody] Person caller,
        [NotBody] AdminConfigSubmitPlan plan,
        IDocumentSession session,
        ChatGptAccounts accounts,
        IMcpHealthTracker mcpHealth,
        IMcpStdioClient stdioClient,
        McpServerStore mcpServers,
        McpOAuthTokenStore mcpOAuthTokens,
        OAuthRevocationStore revocations,
        TimeProvider clock,
        EngagementSettings engagement,
        CancellationToken ct)
    {
        var req = plan.Scene.Request;
        var now = clock.GetUtcNow();
        var revocationMessages = new List<RevokeUpstreamOAuthGrant>();

        if (plan.ProviderToStore is { } provider)
        {
            await accounts.LockOrgAsync(session, caller.OrgId, ct);
            session.Store(provider);
        }

        if (plan.SearchToStore is { } search)
            session.Store(search);

        if (plan.VoiceToStore is { } voice)
            session.Store(voice);

        if (plan.ImageGenToStore is { } imageGen)
            session.Store(imageGen);

        if (plan.ChannelToStore is { } channel)
            session.Store(channel);

        if (plan.PreparedMcp is { } preparedMcp)
        {
            var org = new OrgId(preparedMcp.Server.OrgId);
            if (preparedMcp.InvalidateUserTokens)
            {
                if (preparedMcp.Existing is { } previousServer)
                {
                    var revMsgs = await McpServerDeletion.StageTokenRevocationsAndDeleteAsync(
                        session, mcpOAuthTokens, mcpServers, revocations, previousServer, now, ct);
                    revocationMessages.AddRange(revMsgs);
                }
                else
                {
                    await mcpOAuthTokens.StageDeleteForServerAsync(session, org, preparedMcp.Server.Id, ct);
                }
            }
            preparedMcp.Execute(session);
            mcpHealth.ResetServer(org, preparedMcp.Server.Slug);
            if (preparedMcp.Server.Transport == McpTransportKind.Stdio)
                await stdioClient.EvictAsync(org, preparedMcp.Server.Slug, ct);
        }

        if (plan.NewDestination is { } dest)
            session.Insert(dest);

        if (plan.DestinationAudit is { } audit)
            session.Insert(audit);

        if (plan.AgentToUpdate is { } agent)
            session.Store(agent);

        req.Status = AdminConfigRequestStatus.Submitted;
        req.SubmittedAt = now;
        req.DecidedBy = caller.Id;
        req.OutcomeSummary = plan.OutcomeSummary;
        AdminConfigRequestStore.StageUpdate(session, req);

        var (messageId, postCascade, _) = await ThreadPosting.PostAsync(
            session, plan.Scene.Room, req.ThreadId, caller, plan.ConfirmationText, clock, engagement, ct);

        var cascade = new OutgoingMessages();
        foreach (var revMsg in revocationMessages)
            cascade.Add(revMsg);
        if (messageId is not null)
            cascade.AddRange(postCascade);

        cascade.Add(new AdminConfigRequestUpdated(req.Id, req.ThreadId));

        if (plan.ChannelReloadId is not null)
        {
            if (string.Equals(plan.ChannelReloadId, TelegramChannel.Id, StringComparison.OrdinalIgnoreCase))
                cascade.Add(new TelegramPollingConfigChanged());
            else if (string.Equals(plan.ChannelReloadId, DiscordChannel.Id, StringComparison.OrdinalIgnoreCase))
                cascade.Add(new DiscordGatewayConfigChanged());
            else if (string.Equals(plan.ChannelReloadId, SlackChannel.Id, StringComparison.OrdinalIgnoreCase))
                cascade.Add(new SlackSocketConfigChanged());
        }

        return cascade;
    }

    private static async Task<(ProblemDetails, AdminConfigSubmitPlan?)> PrepareProviderAsync(
        AdminConfigActionScene scene,
        SubmitAdminConfigRequest body,
        Person caller,
        IQuerySession session,
        ProviderDirectory directory,
        IProviderConnectionTester tester,
        ISecretProtector protector,
        IHostResolver resolver,
        GuardFloor floor,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var req = scene.Request;
        var providerName = TrimOrNull(req.ProviderName) ?? TrimOrNull(req.PresetId) ?? "custom";
        if (!ProviderRules.ValidName(providerName))
            return (Refusals.BadRequest("A provider name is a lowercase slug: a letter, then 1-31 letters, digits or dashes."), null);
        if (ProviderRules.NotConfigured(providerName, directory) is { } configured)
            return (configured, null);

        var existing = await session.LoadAsync<StoredProvider>(providerName, ct);

        // ChatGPT account device sign-in preset: verifies account already linked via device sign-in flow.
        if (string.Equals(req.PresetId, "chatgpt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(req.ProviderKind, ProviderKinds.ChatGptAccount, StringComparison.OrdinalIgnoreCase))
        {
            if (existing is not { Kind: ProviderKinds.ChatGptAccount })
                return (Refusals.BadRequest("Complete the ChatGPT sign-in first before applying."), null);

            AgentDefinition? agentToUpdate = null;
            var model = TrimOrNull(body.Model) ?? TrimOrNull(req.SuggestedModel);
            if (body.SwitchAgent && !string.IsNullOrWhiteSpace(model))
            {
                var targetAgentId = TrimOrNull(req.SwitchAgentId) ?? req.Agent;
                agentToUpdate = await LoadAgentSwitchAsync(session, caller.OrgId, targetAgentId, providerName, model, ct);
            }

            var outcome = agentToUpdate is not null
                ? $"Connected ChatGPT account \"{providerName}\" and switched @{agentToUpdate.Id} to {agentToUpdate.Model}."
                : $"Connected ChatGPT account \"{providerName}\".";
            var confirm = BuildConfirmation(scene, outcome);
            return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(scene, outcome, confirm, AgentToUpdate: agentToUpdate));
        }

        string kind;
        string effectiveUrl;
        if (req.IsPinnedPreset && ProviderPresets.TryGetLlmProvider(req.PresetId, out var preset))
        {
            // Ignore/refuse any URL override on a pinned hosted preset!
            if (!string.IsNullOrWhiteSpace(body.EndpointUrl) && !ProviderPresets.MatchesPresetUrl(preset, body.EndpointUrl))
                return (Refusals.BadRequest(PresetUrlOverrideMessage), null);
            kind = preset.Kind;
            effectiveUrl = preset.BaseUrl;
        }
        else
        {
            kind = string.Equals(req.ProviderKind, ProviderKinds.Anthropic, StringComparison.OrdinalIgnoreCase)
                ? ProviderKinds.Anthropic
                : string.Equals(req.ProviderKind, ProviderKinds.Gemini, StringComparison.OrdinalIgnoreCase)
                    ? ProviderKinds.Gemini
                    : ProviderKinds.OpenAiCompatible;
            effectiveUrl = TrimOrNull(body.EndpointUrl)
                ?? TrimOrNull(req.EndpointUrl)
                ?? (kind == ProviderKinds.Anthropic ? AnthropicEndpoint.DefaultBaseUrl
                    : kind == ProviderKinds.Gemini ? GeminiEndpoint.DefaultBaseUrl
                    : "");

            if (!ProviderRules.ValidBaseUrl(effectiveUrl))
                return (Refusals.BadRequest("A provider's address is an absolute http or https URL."), null);

            var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(effectiveUrl, resolver, floor, allowQuery: false, ct);
            if (urlErr is not null)
                return (Refusals.BadRequest(urlErr), null);
        }

        var keylessLocal = kind == ProviderKinds.OpenAiCompatible && LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(effectiveUrl);
        var apiKey = TrimOrNull(body.ApiKey);

        if (existing is not null && !string.Equals(existing.Kind, kind, StringComparison.OrdinalIgnoreCase))
            return (Refusals.BadRequest($"'{providerName}' is a different kind of provider."), null);

        if (body.ClearKey && apiKey is null && !keylessLocal)
            return (Refusals.BadRequest(PutProviderEndpoint.ClearKeyRequiresLocalMessage), null);

        if (apiKey is null && existing is null && !keylessLocal)
            return (Refusals.BadRequest("An API key is required for this provider."), null);

        if (apiKey is not null && apiKey.Length < ProviderErrors.MinScrubbedLength)
            return (Refusals.BadRequest($"A key is at least {ProviderErrors.MinScrubbedLength} characters."), null);

        // Enforce stored-key BaseUrl/Kind guard: changing BaseUrl without supplying a new key (or explicitly clearing for keyless local) is refused!
        string? effectiveTestKey = apiKey;
        if (apiKey is null && existing is not null && !string.IsNullOrEmpty(existing.ProtectedKey))
        {
            if (!body.ClearKey)
            {
                if (!PutProviderEndpoint.SameBaseUrl(existing.BaseUrl, existing.Kind, effectiveUrl, kind))
                    return (Refusals.BadRequest(TestProviderEndpoint.StoredKeyMismatchMessage), null);

                var resolved = await directory.FindAsync(providerName, ct);
                if (resolved is { KeyUnreadable: true })
                    return (Refusals.BadRequest(ProviderDirectory.UnreadableKey(providerName)), null);
                effectiveTestKey = resolved?.ApiKey;
            }
            else
            {
                effectiveTestKey = null;
            }
        }

        if (body.TestConnection)
        {
            var testResult = await tester.TestAsync(kind, effectiveUrl, effectiveTestKey, ct);
            if (!testResult.Ok)
            {
                var scrubbed = ProviderErrors.Scrub(testResult.Error ?? "Could not connect to provider.", effectiveTestKey);
                return (Refusals.BadRequest(scrubbed), null);
            }
        }

        var provider = existing ?? new StoredProvider { Id = providerName };
        provider.OrgId = caller.OrgId;
        provider.Kind = kind;
        provider.BaseUrl = effectiveUrl;
        if (apiKey is not null)
        {
            provider.ProtectedKey = protector.Protect(apiKey);
            provider.KeyLast4 = ProviderDirectory.Last4(apiKey);
        }
        else if (body.ClearKey && keylessLocal)
        {
            provider.ProtectedKey = null;
            provider.KeyLast4 = null;
        }
        provider.UpdatedAt = now;
        provider.UpdatedBy = caller.Id;

        AgentDefinition? switchedAgent = null;
        var chosenModel = TrimOrNull(body.Model) ?? TrimOrNull(req.SuggestedModel);
        if (body.SwitchAgent && !string.IsNullOrWhiteSpace(chosenModel))
        {
            var targetAgentId = TrimOrNull(req.SwitchAgentId) ?? req.Agent;
            switchedAgent = await LoadAgentSwitchAsync(session, caller.OrgId, targetAgentId, providerName, chosenModel, ct);
        }

        var hostNote = req.IsPinnedPreset ? providerName : $"{providerName} ({ProviderPresets.ExtractHostDisplay(effectiveUrl)})";
        var summary = switchedAgent is not null
            ? $"Saved provider \"{hostNote}\" and switched @{switchedAgent.Id} to {switchedAgent.Model}."
            : $"Saved provider \"{hostNote}\".";
        return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(
            scene, summary, BuildConfirmation(scene, summary), ProviderToStore: provider, AgentToUpdate: switchedAgent));
    }

    private static async Task<(ProblemDetails, AdminConfigSubmitPlan?)> PrepareSearchAsync(
        AdminConfigActionScene scene,
        SubmitAdminConfigRequest body,
        Person caller,
        IQuerySession session,
        ISecretProtector protector,
        IHostResolver resolver,
        GuardFloor floor,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var req = scene.Request;
        var existing = await session.LoadAsync<SearchSetting>(caller.OrgId, ct);
        var kind = string.Equals(req.PresetId, SearchSetting.Searxng, StringComparison.OrdinalIgnoreCase)
            ? SearchSetting.Searxng
            : SearchSetting.Brave;

        var setting = existing ?? new SearchSetting { Id = caller.OrgId };
        setting.Kind = kind;
        setting.UpdatedAt = now;
        setting.UpdatedBy = caller.Id;

        if (kind == SearchSetting.Brave)
        {
            var key = TrimOrNull(body.ApiKey);
            var hasExistingKey = existing is { Kind: SearchSetting.Brave, ProtectedKey.Length: > 0 };
            if (key is null && !hasExistingKey)
                return (Refusals.BadRequest(PutSearchEndpoint.NoKey), null);
            if (key is not null)
            {
                if (key.Length < SecretForms.MinLength)
                    return (Refusals.BadRequest(PutSearchEndpoint.ShortKey), null);
                if (!key.All(c => c is > ' ' and < '\u007f'))
                    return (Refusals.BadRequest(PutSearchEndpoint.KeyCharacters), null);
                setting.ProtectedKey = protector.Protect(key);
                setting.KeyLast4 = ProviderDirectory.Last4(key);
            }
            setting.Url = null;
            var summary = "Configured Brave Web Search.";
            return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(scene, summary, BuildConfirmation(scene, summary), SearchToStore: setting));
        }

        var url = TrimOrNull(body.EndpointUrl) ?? TrimOrNull(req.EndpointUrl);
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || url.IndexOfAny(['@', '?', '#']) >= 0)
        {
            return (Refusals.BadRequest(PutSearchEndpoint.BadAddress), null);
        }

        var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(url, resolver, floor, allowQuery: false, ct);
        if (urlErr is not null)
            return (Refusals.BadRequest(urlErr), null);

        setting.Url = url;
        setting.ProtectedKey = null;
        setting.KeyLast4 = null;
        var searxSummary = $"Configured SearXNG Web Search ({ProviderPresets.ExtractHostDisplay(url)}).";
        return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(scene, searxSummary, BuildConfirmation(scene, searxSummary), SearchToStore: setting));
    }

    private static async Task<(ProblemDetails, AdminConfigSubmitPlan?)> PrepareVoiceAsync(
        AdminConfigActionScene scene,
        SubmitAdminConfigRequest body,
        Person caller,
        IQuerySession session,
        ProviderDirectory providers,
        VoiceService voiceService,
        ISecretProtector protector,
        IHostResolver resolver,
        GuardFloor floor,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var req = scene.Request;
        var existing = await session.LoadAsync<VoiceSettings>(VoiceSettings.IdFor(caller.OrgId), ct);
        var kind = VoiceProviderKinds.Normalize(req.PresetId);
        var capability = (req.VoiceCapability ?? "both").Trim().ToLowerInvariant();
        var configureStt = capability is "stt" or "both" && VoiceProviderKinds.IsValidStt(kind);
        var configureTts = capability is "tts" or "both" && VoiceProviderKinds.IsValidTts(kind);
        if (!configureStt && !configureTts)
            return (Refusals.BadRequest($"Voice provider kind '{kind}' is not valid for '{capability}'."), null);

        string? resolvedUrl = null;
        if (kind == VoiceProviderKinds.ElevenLabs)
        {
            if (req.IsPinnedPreset && ProviderPresets.TryGetHosted("elevenlabs", out var preset))
            {
                if (!string.IsNullOrWhiteSpace(body.EndpointUrl) && !ProviderPresets.MatchesPresetUrl(preset, body.EndpointUrl))
                    return (Refusals.BadRequest(PresetUrlOverrideMessage), null);
                resolvedUrl = preset.BaseUrl;
            }
            else
            {
                resolvedUrl = VoiceSettings.DefaultElevenLabsBaseUrl;
            }
        }
        else if (kind == VoiceProviderKinds.OpenAiCustom)
        {
            resolvedUrl = TrimOrNull(body.EndpointUrl) ?? TrimOrNull(req.EndpointUrl);
            if (resolvedUrl is null || resolvedUrl.IndexOfAny(['@', '?', '#']) >= 0)
                return (Refusals.BadRequest(PutVoiceEndpoint.BadAddress), null);
            var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(resolvedUrl, resolver, floor, allowQuery: false, ct);
            if (urlErr is not null)
                return (Refusals.BadRequest(urlErr), null);
        }

        var apiKey = TrimOrNull(body.ApiKey);
        if (apiKey is not null)
        {
            if (apiKey.Length < SecretForms.MinLength)
                return (Refusals.BadRequest(PutVoiceEndpoint.ShortKey), null);
            if (!apiKey.All(c => c is > ' ' and < '\u007f'))
                return (Refusals.BadRequest(PutVoiceEndpoint.KeyCharacters), null);
        }

        if (kind == VoiceProviderKinds.ElevenLabs && apiKey is null)
        {
            var hasStt = !configureStt || voiceService.HasEffectiveKey(existing, VoiceProviderKinds.ElevenLabs, isTts: false);
            var hasTts = !configureTts || voiceService.HasEffectiveKey(existing, VoiceProviderKinds.ElevenLabs, isTts: true);
            if (body.ClearKey || !hasStt || !hasTts)
                return (Refusals.BadRequest("ElevenLabs requires an API key."), null);
        }

        if (kind == VoiceProviderKinds.OpenAiCustom && apiKey is null && !body.ClearKey)
        {
            if (configureStt && existing is { SttProtectedKey.Length: > 0 }
                && VoiceProviderKinds.Normalize(existing.SttKind) == VoiceProviderKinds.OpenAiCustom
                && !string.Equals(ProviderPresets.NormalizeUrlForCompare(existing.SttBaseUrl), ProviderPresets.NormalizeUrlForCompare(resolvedUrl), StringComparison.Ordinal))
            {
                return (Refusals.BadRequest(PutVoiceEndpoint.StoredKeyUrlMismatch), null);
            }
            if (configureTts && existing is { TtsProtectedKey.Length: > 0 }
                && VoiceProviderKinds.Normalize(existing.TtsKind) == VoiceProviderKinds.OpenAiCustom
                && !string.Equals(ProviderPresets.NormalizeUrlForCompare(existing.TtsBaseUrl), ProviderPresets.NormalizeUrlForCompare(resolvedUrl), StringComparison.Ordinal))
            {
                return (Refusals.BadRequest(PutVoiceEndpoint.StoredKeyUrlMismatch), null);
            }
        }

        if (kind == VoiceProviderKinds.OpenAiCustom && body.ClearKey && apiKey is null && !LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(resolvedUrl))
            return (Refusals.BadRequest(PutProviderEndpoint.ClearKeyRequiresLocalMessage), null);

        if (kind == VoiceProviderKinds.Provider)
        {
            var pName = TrimOrNull(req.ProviderName);
            if (pName is null)
                return (Refusals.BadRequest("Select an OpenAI-compatible model provider for voice."), null);
            var resolved = await providers.FindAsync(pName, ct);
            if (resolved is null || !string.Equals(resolved.Kind, ProviderKinds.OpenAiCompatible, StringComparison.Ordinal))
                return (Refusals.BadRequest($"Provider '{pName}' must be a configured OpenAI-compatible provider."), null);
        }

        var setting = existing ?? new VoiceSettings { Id = VoiceSettings.IdFor(caller.OrgId), OrgId = caller.OrgId };
        setting.OrgId = caller.OrgId;
        var modelOverride = TrimOrNull(body.Model) ?? TrimOrNull(req.SuggestedModel);
        var voiceIdOverride = TrimOrNull(body.VoiceId) ?? TrimOrNull(req.VoiceId);

        if (configureStt)
        {
            setting.SttEnabled = true;
            setting.SttKind = kind;
            setting.SttProvider = kind == VoiceProviderKinds.Provider ? TrimOrNull(req.ProviderName) : null;
            setting.SttBaseUrl = kind is VoiceProviderKinds.OpenAiCustom or VoiceProviderKinds.ElevenLabs ? resolvedUrl : null;
            setting.SttModel = modelOverride ?? VoiceSettings.DefaultSttModelFor(kind);
            if (apiKey is not null)
            {
                setting.SttProtectedKey = protector.Protect(apiKey);
                setting.SttKeyLast4 = ProviderDirectory.Last4(apiKey);
            }
            else if (body.ClearKey || kind is not (VoiceProviderKinds.OpenAiCustom or VoiceProviderKinds.ElevenLabs))
            {
                setting.SttProtectedKey = null;
                setting.SttKeyLast4 = null;
            }
        }

        if (configureTts)
        {
            setting.TtsEnabled = true;
            setting.TtsKind = kind;
            setting.TtsProvider = kind == VoiceProviderKinds.Provider ? TrimOrNull(req.ProviderName) : null;
            setting.TtsBaseUrl = kind is VoiceProviderKinds.OpenAiCustom or VoiceProviderKinds.ElevenLabs ? resolvedUrl : null;
            setting.TtsModel = modelOverride ?? VoiceSettings.DefaultTtsModelFor(kind);
            setting.TtsVoice = voiceIdOverride ?? VoiceSettings.DefaultTtsVoiceFor(kind);
            if (apiKey is not null)
            {
                setting.TtsProtectedKey = protector.Protect(apiKey);
                setting.TtsKeyLast4 = ProviderDirectory.Last4(apiKey);
            }
            else if (body.ClearKey || kind is not (VoiceProviderKinds.OpenAiCustom or VoiceProviderKinds.ElevenLabs))
            {
                setting.TtsProtectedKey = null;
                setting.TtsKeyLast4 = null;
            }
        }

        if (setting.MaxAudioBytes <= 0)
            setting.MaxAudioBytes = VoiceSettings.DefaultMaxAudioBytes;
        setting.UpdatedAt = now;
        setting.UpdatedBy = caller.Id;

        var summary = $"Configured voice ({kind}) for {capability}.";
        return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(scene, summary, BuildConfirmation(scene, summary), VoiceToStore: setting));
    }

    private static async Task<(ProblemDetails, AdminConfigSubmitPlan?)> PrepareImageGenAsync(
        AdminConfigActionScene scene,
        SubmitAdminConfigRequest body,
        Person caller,
        IQuerySession session,
        ProviderDirectory providers,
        IChatGptImageGenAccess chatGptAccess,
        ISecretProtector protector,
        IHostResolver resolver,
        GuardFloor floor,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var req = scene.Request;
        var kind = (req.PresetId ?? ImageGenSetting.OpenAi).Trim().ToLowerInvariant();
        if (!ImageGenSetting.IsValidKind(kind))
            return (Refusals.BadRequest(PutImageGenEndpoint.KindRefused), null);

        var existing = await session.LoadAsync<ImageGenSetting>(caller.OrgId, ct);
        var key = TrimOrNull(body.ApiKey);
        if (key is not null)
        {
            if (key.Length < SecretForms.MinLength)
                return (Refusals.BadRequest(PutImageGenEndpoint.ShortKey), null);
            if (!key.All(c => c is > ' ' and < '\u007f'))
                return (Refusals.BadRequest(PutImageGenEndpoint.KeyCharacters), null);
        }

        string? customUrl = null;
        if (kind == ImageGenSetting.OpenAiCustom)
        {
            customUrl = TrimOrNull(body.EndpointUrl) ?? TrimOrNull(req.EndpointUrl);
            if (customUrl is null || customUrl.IndexOfAny(['@', '?', '#']) >= 0)
                return (Refusals.BadRequest(PutImageGenEndpoint.BadAddress), null);
            var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(customUrl, resolver, floor, allowQuery: false, ct);
            if (urlErr is not null)
                return (Refusals.BadRequest(urlErr), null);

            if (key is null && !body.ClearKey
                && existing is { Kind: ImageGenSetting.OpenAiCustom, ProtectedKey.Length: > 0 }
                && !string.Equals(ProviderPresets.NormalizeUrlForCompare(existing.Url), ProviderPresets.NormalizeUrlForCompare(customUrl), StringComparison.Ordinal))
            {
                return (Refusals.BadRequest(PutImageGenEndpoint.StoredKeyUrlMismatch), null);
            }
            if (body.ClearKey && key is null && !LocalProviderUrlPolicy.IsAllowedLocalProviderUrl(customUrl))
                return (Refusals.BadRequest(PutProviderEndpoint.ClearKeyRequiresLocalMessage), null);
        }
        else if (kind is ImageGenSetting.OpenAi or ImageGenSetting.Gemini)
        {
            if (!string.IsNullOrWhiteSpace(body.EndpointUrl))
                return (Refusals.BadRequest(PresetUrlOverrideMessage), null);
            var hasExisting = existing is not null && string.Equals(existing.Kind, kind, StringComparison.Ordinal) && !string.IsNullOrEmpty(existing.ProtectedKey);
            if (key is null && (body.ClearKey || !hasExisting))
                return (Refusals.BadRequest(PutImageGenEndpoint.NoKey), null);
        }
        else if (kind == ImageGenSetting.Provider)
        {
            var pName = TrimOrNull(req.ProviderName);
            if (pName is null)
                return (Refusals.BadRequest("Select an OpenAI-compatible model provider."), null);
            var resolved = await providers.FindAsync(pName, ct);
            if (resolved is null || !string.Equals(resolved.Kind, ProviderKinds.OpenAiCompatible, StringComparison.Ordinal))
                return (Refusals.BadRequest($"Provider '{pName}' must be a configured OpenAI-compatible provider."), null);
        }
        else if (kind == ImageGenSetting.ChatGptAccount)
        {
            if (!await chatGptAccess.IsAvailableAsync(caller.OrgId, ct))
                return (Refusals.BadRequest("Link and sign in to a ChatGPT account first."), null);
        }

        var setting = existing ?? new ImageGenSetting { Id = caller.OrgId };
        var previousKind = existing?.Kind;
        setting.Disabled = false;
        setting.Kind = kind;
        setting.ProviderName = kind == ImageGenSetting.Provider ? TrimOrNull(req.ProviderName) : null;
        setting.Url = kind == ImageGenSetting.OpenAiCustom ? customUrl : null;
        setting.Model = TrimOrNull(body.Model) ?? TrimOrNull(req.SuggestedModel) ?? ImageGenSetting.DefaultModelFor(kind);
        setting.DefaultSize = existing?.DefaultSize ?? ImageGenSetting.DefaultSizeValue;
        setting.DefaultQuality = existing?.DefaultQuality ?? ImageGenSetting.DefaultQualityValue;

        if (kind is ImageGenSetting.Provider or ImageGenSetting.ChatGptAccount)
        {
            setting.ProtectedKey = null;
            setting.KeyLast4 = null;
        }
        else if (key is not null)
        {
            setting.ProtectedKey = protector.Protect(key);
            setting.KeyLast4 = ProviderDirectory.Last4(key);
        }
        else if (body.ClearKey || previousKind != kind)
        {
            setting.ProtectedKey = null;
            setting.KeyLast4 = null;
        }

        setting.UpdatedAt = now;
        setting.UpdatedBy = caller.Id;

        var summary = $"Configured image generation ({kind}, model {setting.Model}).";
        return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(scene, summary, BuildConfirmation(scene, summary), ImageGenToStore: setting));
    }

    private static async Task<(ProblemDetails, AdminConfigSubmitPlan?)> PrepareChannelAsync(
        AdminConfigActionScene scene,
        SubmitAdminConfigRequest body,
        Person caller,
        IQuerySession session,
        ITelegramBotApi telegramApi,
        IDiscordBotApi discordApi,
        ISlackApi slackApi,
        ISecretProtector protector,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var req = scene.Request;
        var channelId = (req.ChannelId ?? req.PresetId ?? "").Trim().ToLowerInvariant();
        var agentId = TrimOrNull(req.ChannelAgentId);

        if (agentId is not null)
        {
            var agent = await session.LoadAsync<AgentDefinition>(agentId, ct);
            if (agent is null || agent.OrgId != caller.OrgId || (agent.OwnerPersonId is { } o && o != caller.Id))
                return (Refusals.BadRequest($"Agent '{agentId}' was not found in this organization."), null);
            if (agent.IsPersonalExternal)
                return (Refusals.BadRequest(RoomRules.PersonalExternalSharedRoomRefusal), null);
            if (agent.Runtime == AgentRuntimeKind.ExternalAcp && agent.OwnerPersonId is null)
                return (Refusals.BadRequest(Meshstead.Devices.WorkspaceHostAccess.PrivateRoomRefusal), null);
        }

        var configId = agentId is null
            ? ChannelIds.ConfigId(caller.OrgId, channelId)
            : ChannelIds.AgentConfigId(caller.OrgId, channelId, agentId);
        var existing = await session.LoadAsync<ChannelConfig>(configId, ct);
        var scopeLabel = agentId is null ? "org-wide" : $"for @{agentId}";

        switch (channelId)
        {
            case TelegramChannel.Id:
            {
                var cmd = new PutTelegramChannel(Enabled: true, BotToken: body.BotToken ?? body.ApiKey);
                var (problem, bot) = await TelegramBotConfigHelper.ValidateAsync(
                    cmd, configId, caller.OrgId, existing, session, telegramApi, protector, ct);
                if (problem != WolverineContinue.NoProblems)
                    return (problem, null);

                var cfg = BuildChannelConfig(existing, configId, caller, TelegramChannel.Id, agentId, now);
                if (TelegramTokenPolicy.TryNormalize(cmd.BotToken, out var norm, out _))
                {
                    cfg.ProtectedSecret = protector.Protect(norm);
                    cfg.SecretLast4 = ProviderDirectory.Last4(norm);
                }
                if (bot is not null)
                {
                    cfg.BotId = bot.BotId;
                    cfg.BotHandle = string.IsNullOrWhiteSpace(bot.Username) ? bot.DisplayName : bot.Username;
                    cfg.HasTopicsEnabled = bot.HasTopicsEnabled;
                }
                var handle = string.IsNullOrWhiteSpace(cfg.BotHandle) ? "Telegram bot" : $"@{cfg.BotHandle}";
                var summary = $"Connected Telegram bot {handle} ({scopeLabel}) and started live polling.";
                return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(
                    scene, summary, BuildConfirmation(scene, summary), ChannelToStore: cfg, ChannelReloadId: TelegramChannel.Id));
            }

            case DiscordChannel.Id:
            {
                var cmd = new PutDiscordChannel(Enabled: true, BotToken: body.BotToken ?? body.ApiKey);
                var (problem, bot) = await DiscordBotConfigHelper.ValidateAsync(
                    cmd, configId, caller.OrgId, existing, session, discordApi, protector, ct);
                if (problem != WolverineContinue.NoProblems)
                    return (problem, null);

                var cfg = BuildChannelConfig(existing, configId, caller, DiscordChannel.Id, agentId, now);
                if (DiscordTokenPolicy.TryNormalize(cmd.BotToken, out var norm, out _))
                {
                    cfg.ProtectedSecret = protector.Protect(norm);
                    cfg.SecretLast4 = ProviderDirectory.Last4(norm);
                }
                if (bot is not null)
                {
                    cfg.BotId = bot.BotUserId;
                    cfg.BotHandle = string.IsNullOrWhiteSpace(bot.Handle) ? bot.DisplayName : bot.Handle;
                    cfg.HasTopicsEnabled = false;
                }
                var handle = string.IsNullOrWhiteSpace(cfg.BotHandle) ? "Discord bot" : cfg.BotHandle;
                var inviteUrl = DiscordBotConfigHelper.BuildInviteUrl(cfg.BotId);
                var summary = $"Connected Discord bot {handle} ({scopeLabel}) and started live gateway.";
                var confirmDetail = inviteUrl is not null
                    ? $"{summary} Invite URL: {inviteUrl}"
                    : summary;
                return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(
                    scene, summary, BuildConfirmation(scene, confirmDetail), ChannelToStore: cfg, ChannelReloadId: DiscordChannel.Id));
            }

            case SlackChannel.Id:
            {
                var cmd = new PutSlackChannel(Enabled: true, BotToken: body.BotToken ?? body.ApiKey, AppToken: body.AppToken);
                var (problem, bot) = await SlackBotConfigHelper.ValidateAsync(
                    cmd, configId, caller.OrgId, existing, session, slackApi, protector, ct);
                if (problem != WolverineContinue.NoProblems)
                    return (problem, null);

                var cfg = BuildChannelConfig(existing, configId, caller, SlackChannel.Id, agentId, now);
                if (SlackTokenPolicy.TryNormalizeBotToken(cmd.BotToken, out var normBot, out _))
                {
                    cfg.ProtectedSecret = protector.Protect(normBot);
                    cfg.SecretLast4 = ProviderDirectory.Last4(normBot);
                }
                if (SlackTokenPolicy.TryNormalizeAppToken(cmd.AppToken, out var normApp, out _))
                {
                    cfg.ProtectedAppSecret = protector.Protect(normApp);
                    cfg.AppSecretLast4 = ProviderDirectory.Last4(normApp);
                }
                if (bot is not null)
                {
                    cfg.BotId = bot.BotUserId;
                    cfg.BotHandle = string.IsNullOrWhiteSpace(bot.Handle) ? bot.DisplayName : bot.Handle;
                    cfg.HasTopicsEnabled = false;
                }
                var handle = string.IsNullOrWhiteSpace(cfg.BotHandle) ? "Slack bot" : cfg.BotHandle;
                var summary = $"Connected Slack bot {handle} ({scopeLabel}) and started Socket Mode.";
                return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(
                    scene, summary, BuildConfirmation(scene, summary), ChannelToStore: cfg, ChannelReloadId: SlackChannel.Id));
            }

            default:
                return (Refusals.BadRequest("Channel must be telegram, discord, or slack."), null);
        }
    }

    private static async Task<(ProblemDetails, AdminConfigSubmitPlan?)> PrepareMcpAsync(
        AdminConfigActionScene scene,
        SubmitAdminConfigRequest body,
        Person caller,
        IQuerySession session,
        McpServerStore store,
        IMcpClient mcpClient,
        IMcpStdioClient stdioClient,
        IMcpOAuthClient oauthClient,
        SecretKey secretKey,
        InternalDestinations destinations,
        IHostResolver resolver,
        GuardFloor floor,
        PublicUrl publicUrl,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var req = scene.Request;
        if (!McpRules.TryNormalizeSlug(req.McpSlug, out var slug, out var slugErr))
            return (Refusals.BadRequest(slugErr!), null);

        var name = TrimOrNull(req.McpName) ?? slug;
        if (!McpRules.TryParseTransportKind(req.McpTransport, out var transport))
            return (Refusals.BadRequest("MCP transport must be 'http' or 'stdio'."), null);

        McpTrustLevel? trust = null;
        if (!string.IsNullOrWhiteSpace(req.McpTrust) && McpRules.TryParseTrustLevel(req.McpTrust, out var parsedTrust))
            trust = parsedTrust;

        var org = new OrgId(caller.OrgId);
        var existing = await store.FindBySlugAsync(org, slug, ct);
        var autoEnable = body.AutoEnableTools ?? req.McpAutoEnableTools;

        if (transport == McpTransportKind.Stdio)
        {
            if (!McpRules.TryValidateCommand(req.McpCommand, out var command, out var cmdErr))
                return (Refusals.BadRequest(cmdErr!), null);
            if (!McpRules.TryValidateArgs(req.McpArgs, out var args, out var argsErr))
                return (Refusals.BadRequest(argsErr!), null);

            var plainEnv = req.McpPlainEnv is { Count: > 0 }
                ? new Dictionary<string, string>(req.McpPlainEnv, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);

            var envUpdates = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (body.SecretEnvValues is { Count: > 0 })
            {
                foreach (var (rawKey, rawVal) in body.SecretEnvValues)
                {
                    if (!McpRules.TryValidateEnvKey(rawKey, out var cleanKey, out var keyErr))
                        return (Refusals.BadRequest(keyErr!), null);
                    if (plainEnv.ContainsKey(cleanKey))
                        return (Refusals.BadRequest($"Duplicate environment variable \"{cleanKey}\"."), null);
                    if (rawVal is not null && (rawVal.Contains('\0', StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(rawVal) > McpRules.MaxEnvValueBytes))
                        return (Refusals.BadRequest($"Environment variable \"{cleanKey}\" is invalid or too large."), null);
                    if (!string.IsNullOrEmpty(rawVal))
                        envUpdates[cleanKey] = rawVal;
                }
            }

            // Require requested secret_env_keys to either be supplied now or already saved on the existing server.
            var existingKeys = (existing?.EnvKeys ?? []).ToHashSet(StringComparer.Ordinal);
            foreach (var requiredKey in req.McpSecretEnvKeys ?? [])
            {
                if (!envUpdates.ContainsKey(requiredKey) && !existingKeys.Contains(requiredKey))
                    return (Refusals.BadRequest($"Enter a value for {requiredKey}."), null);
            }

            if (envUpdates.Count > 0 && !secretKey.Present)
                return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

            IReadOnlyDictionary<string, string> resolvedEnv;
            try
            {
                resolvedEnv = await store.ResolveStdioEnvForCheckAsync(existing, envUpdates, ct);
            }
            catch (ArgumentException ex)
            {
                return (Refusals.BadRequest(ScrubSecrets(ex.Message, envUpdates.Values)), null);
            }

            McpSyncResult syncResult;
            try
            {
                syncResult = await stdioClient.DiscoverToolsAsync(org, slug, command, args, resolvedEnv, ct, plainEnv);
            }
            catch (McpClientException ex)
            {
                var safe = ScrubSecrets(ex.Message, resolvedEnv.Values.Concat(envUpdates.Values));
                return (Refusals.BadRequest($"Could not start or query MCP server: {safe}"), null);
            }

            McpServerStore.PreparedUpsert prepared;
            try
            {
                prepared = await store.PrepareStdioUpsertAsync(
                    org, slug, name, command, args, envUpdates, enabled: true, syncResult.Tools, now, ct, plainEnv, trust);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                var safe = ScrubSecrets(ex.Message, resolvedEnv.Values.Concat(envUpdates.Values));
                return (Refusals.BadRequest(safe), null);
            }

            var agentUpdate = autoEnable
                ? await BuildMcpAgentToolGrantAsync(session, caller.OrgId, req.Agent, prepared.Server, ct)
                : null;
            var summary = BuildMcpSummary(prepared.Server, agentUpdate, autoEnable);
            return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(
                scene, summary, BuildConfirmation(scene, summary), PreparedMcp: prepared, AgentToUpdate: agentUpdate));
        }

        // HTTP MCP server
        var rawUrl = TrimOrNull(body.EndpointUrl) ?? TrimOrNull(req.EndpointUrl);
        if (!McpRules.TryNormalizeUrl(rawUrl, out var uri, out var urlError))
            return (Refusals.BadRequest(urlError!), null);

        if (!McpRules.TryParseAuthKind(req.McpAuthKind, out var authKind))
            return (Refusals.BadRequest("AuthKind must be 'none', 'bearer', 'header', or 'oauth'."), null);

        string? headerName = null;
        if (authKind == McpAuthKind.Header && !McpRules.TryValidateHeaderName(req.McpAuthHeaderName, out headerName, out var hdrErr))
            return (Refusals.BadRequest(hdrErr!), null);

        var suppliedSecret = string.IsNullOrEmpty(body.Secret) ? TrimOrNull(body.ApiKey) : body.Secret;
        if (!string.IsNullOrEmpty(suppliedSecret) && Encoding.UTF8.GetByteCount(suppliedSecret) > McpRules.MaxSecretBytes)
            return (Refusals.BadRequest($"Secret must be at most {McpRules.MaxSecretBytes} bytes."), null);

        if (authKind != McpAuthKind.None && !secretKey.Present)
            return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);

        if (!Origin.TryParse(uri.GetLeftPart(UriPartial.Authority), out var origin))
            return (Refusals.BadRequest("Enter a valid http or https URL."), null);

        var listed = new List<ApprovedDestination>();
        InternalDestination? newDest = null;
        DestinationAudit? audit = null;

        if (await destinations.FindAsync(org, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } existingDest)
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
                    return (Refusals.BadRequest(Reach.Says(refused.Why, origin.Host, origin.Port)), null);
                case ReachVerdict.Internal internalReach:
                    newDest = InternalDestination.Of(caller.OrgId, origin.Host, origin.Port, internalReach, caller.Id, now);
                    audit = DestinationAudit.Of(caller.OrgId, DestinationAuditKind.Allowed, caller.Id, newDest.Host, newDest.Port, now);
                    listed.Add(ApprovedDestination.Of(newDest));
                    break;
            }
        }

        if (authKind == McpAuthKind.OAuth)
        {
            McpOAuthDiscoveryResult discovered;
            try
            {
                discovered = await oauthClient.DiscoverAsync(uri, listed, ct);
            }
            catch (McpOAuthDiscoveryException ex)
            {
                return (Refusals.BadRequest($"OAuth 2.1 discovery failed: {ScrubSecrets(ex.Message, [suppliedSecret])}"), null);
            }

            var callbackUri = new Uri(publicUrl.Value, McpOAuthCallbackEndpoint.CallbackPath);
            var callbackStr = callbackUri.ToString();
            string? clientId = null;
            string? clientSecret = suppliedSecret;
            var dynamicallyRegistered = false;

            if (existing?.OAuth is { ClientId: { } prevClientId } prev
                && string.Equals(prev.AuthorizationServerIssuer, discovered.AuthorizationServerIssuer, StringComparison.Ordinal)
                && string.Equals(prev.RegisteredCallbackUrl, callbackStr, StringComparison.Ordinal))
            {
                clientId = prevClientId;
                dynamicallyRegistered = prev.DynamicallyRegistered;
            }
            else if (!string.IsNullOrWhiteSpace(discovered.RegistrationEndpoint)
                && Uri.TryCreate(discovered.RegistrationEndpoint, UriKind.Absolute, out var regUri))
            {
                IReadOnlyList<ApprovedDestination> regDests = [];
                if (await destinations.FindAsync(org, regUri.Host, regUri.Port, ct) is { Addresses.Count: > 0 } regDest)
                    regDests = [ApprovedDestination.Of(regDest)];
                try
                {
                    var reg = await oauthClient.RegisterClientAsync(regUri, callbackUri, regDests, ct);
                    clientId = reg.ClientId;
                    if (clientSecret is null && !string.IsNullOrEmpty(reg.ClientSecret))
                        clientSecret = reg.ClientSecret;
                    dynamicallyRegistered = true;
                }
                catch (McpOAuthDiscoveryException ex)
                {
                    var safe = ScrubSecrets(ex.Message, [suppliedSecret, clientSecret]);
                    return (Refusals.BadRequest($"OAuth 2.1 Dynamic Client Registration failed: {safe}"), null);
                }
            }

            var oauthConfig = new McpOAuthConfig
            {
                ResourceMetadataUrl = discovered.ResourceMetadataUrl,
                AuthorizationServerIssuer = discovered.AuthorizationServerIssuer,
                AuthorizationEndpoint = discovered.AuthorizationEndpoint,
                TokenEndpoint = discovered.TokenEndpoint,
                RegistrationEndpoint = discovered.RegistrationEndpoint,
                RevocationEndpoint = discovered.RevocationEndpoint,
                ClientId = clientId,
                Scopes = discovered.DefaultScopes,
                DynamicallyRegistered = dynamicallyRegistered,
                RegisteredCallbackUrl = callbackStr,
                MetadataDiscoveredAt = now,
            };

            var preservedTools = existing is not null && string.Equals(existing.Url, uri.ToString(), StringComparison.Ordinal)
                ? existing.Tools
                : [];

            var preparedOAuth = await store.PrepareOAuthUpsertAsync(
                org, slug, name, uri.ToString(), oauthConfig, clientSecret,
                enabled: true, preservedTools, now, ct, trust);

            var oauthSummary = $"Registered OAuth MCP server \"{name}\" ({slug}). Finish connecting your OAuth account in Settings → Connections to sync tools.";
            return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(
                scene, oauthSummary, BuildConfirmation(scene, oauthSummary),
                PreparedMcp: preparedOAuth, NewDestination: newDest, DestinationAudit: audit));
        }

        string? discoverySecret = null;
        if (authKind != McpAuthKind.None)
        {
            if (!string.IsNullOrEmpty(suppliedSecret))
            {
                discoverySecret = suppliedSecret;
            }
            else if (existing is { Transport: McpTransportKind.Http, SecretBlobId: not null } && existing.AuthKind != McpAuthKind.OAuth)
            {
                if (!string.Equals(
                    ProviderPresets.NormalizeUrlForCompare(existing.Url),
                    ProviderPresets.NormalizeUrlForCompare(uri.ToString()),
                    StringComparison.Ordinal))
                {
                    return (Refusals.BadRequest("Cannot reuse a stored MCP auth secret when the server URL has changed. Re-enter the token."), null);
                }
                discoverySecret = await store.OpenSecretAsync(existing, ct);
                if (discoverySecret is null)
                    return (Refusals.BadRequest("The existing auth secret could not be read; enter a new token."), null);
            }
            else
            {
                return (Refusals.BadRequest("Enter a token or secret for the selected authentication type."), null);
            }
        }

        McpSyncResult httpSync;
        try
        {
            httpSync = await mcpClient.DiscoverToolsAsync(slug, name, uri, authKind, headerName, discoverySecret, listed, ct);
        }
        catch (Exception ex) when (ex is McpClientException or HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            var safe = ScrubSecrets(ex.Message, [discoverySecret, suppliedSecret]);
            return (Refusals.BadRequest($"Could not connect to MCP server: {safe}"), null);
        }

        McpServerStore.PreparedUpsert preparedHttp;
        try
        {
            preparedHttp = await store.PrepareUpsertAsync(
                org, slug, name, uri.ToString(), authKind, headerName,
                suppliedSecret, enabled: true, httpSync.Tools, now, ct, trust);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return (Refusals.BadRequest(ScrubSecrets(ex.Message, [discoverySecret, suppliedSecret])), null);
        }

        var agentGrant = autoEnable
            ? await BuildMcpAgentToolGrantAsync(session, caller.OrgId, req.Agent, preparedHttp.Server, ct)
            : null;
        var httpSummary = BuildMcpSummary(preparedHttp.Server, agentGrant, autoEnable);
        return (WolverineContinue.NoProblems, new AdminConfigSubmitPlan(
            scene, httpSummary, BuildConfirmation(scene, httpSummary),
            PreparedMcp: preparedHttp, NewDestination: newDest, DestinationAudit: audit, AgentToUpdate: agentGrant));
    }

    private static ChannelConfig BuildChannelConfig(
        ChannelConfig? existing,
        Guid configId,
        Person caller,
        string channelId,
        string? agentId,
        DateTimeOffset now)
    {
        var cfg = existing ?? new ChannelConfig
        {
            Id = configId,
            OrgId = caller.OrgId,
            ChannelId = channelId,
            AgentId = agentId,
        };
        cfg.AgentId = agentId;
        cfg.Enabled = true;
        cfg.UpdatedAt = now;
        cfg.UpdatedBy = caller.Id;
        return cfg;
    }

    private static async Task<AgentDefinition?> LoadAgentSwitchAsync(
        IQuerySession session,
        Guid orgId,
        string agentId,
        string providerName,
        string model,
        CancellationToken ct)
    {
        var agent = await session.LoadAsync<AgentDefinition>(agentId, ct);
        if (agent is null || agent.OrgId != orgId || agent.Runtime != AgentRuntimeKind.Native || agent.OwnerPersonId is not null) return null;
        agent.Provider = providerName;
        agent.Model = model;
        return agent;
    }

    private static async Task<AgentDefinition?> BuildMcpAgentToolGrantAsync(
        IQuerySession session,
        Guid orgId,
        string agentId,
        McpServer server,
        CancellationToken ct)
    {
        if (server.Tools is not { Count: > 0 }) return null;
        var agent = await session.LoadAsync<AgentDefinition>(agentId, ct);
        if (agent is null || agent.OrgId != orgId || agent.Runtime != AgentRuntimeKind.Native || agent.OwnerPersonId is not null) return null;
        var toolNames = server.EnabledModelTools().Select(t => t.ToolName).ToList();
        if (toolNames.Count == 0) return null;
        var merged = agent.Tools.Concat(toolNames).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
        if (merged.Count == agent.Tools.Count) return null;
        agent.Tools = merged;
        return agent;
    }

    private static string BuildMcpSummary(McpServer server, AgentDefinition? grantedAgent, bool autoEnable)
    {
        var count = server.Tools.Count;
        var baseText = $"Connected MCP server \"{server.Name}\" ({server.Slug}) with {count} discovered tool(s).";
        if (grantedAgent is not null)
            return $"{baseText} Enabled tools on @{grantedAgent.Id}.";
        if (autoEnable && count > 0)
            return $"{baseText} Tools are ready on the agent.";
        return baseText;
    }

    private static string BuildConfirmation(AdminConfigActionScene scene, string secretFreeSummary)
    {
        var req = scene.Request;
        var mention = !string.IsNullOrWhiteSpace(req.Agent) && scene.Room.Agents.Contains(req.Agent)
            ? $"@{req.Agent} "
            : "";
        return $"{mention}{secretFreeSummary}";
    }

    private static async Task<IPAddress[]> ResolveAddressesAsync(IHostResolver resolver, string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return [literal];
        try { return await resolver.ResolveAsync(host, ct); }
        catch (SocketException) { return []; }
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string ScrubSecrets(string message, IEnumerable<string?> secrets)
    {
        var scrubbed = message;
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret))
                scrubbed = ProviderErrors.Scrub(scrubbed, secret);
        }
        return scrubbed;
    }
}
