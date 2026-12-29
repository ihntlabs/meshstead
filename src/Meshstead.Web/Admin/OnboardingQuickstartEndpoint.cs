using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Mcp;
using Meshstead.Memories;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Providers.Anthropic;
using Meshstead.Providers.ChatGpt;
using Meshstead.Providers.Gemini;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Tools.Admin;
using Meshstead.Tools.Apps;
using Meshstead.Tools.Boards;
using Meshstead.Tools.Devices;
using Meshstead.Tools.Mcp;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// Body of <c>POST /api/admin/onboarding/quickstart</c>: atomically tests &amp; saves a provider
/// (keyless local Ollama/LM Studio, cloud API key, or already-signed-in ChatGPT account) and
/// wires the starter generalist + admin-setup agent (<c>jules</c> by default).
/// Secrets are omitted from <see cref="ToString"/>.
/// </summary>
public sealed record OnboardingQuickstartRequest(
    string? PresetId = null,
    string? ProviderName = null,
    string? Kind = null,
    string? BaseUrl = null,
    string? ApiKey = null,
    string? Model = null,
    string? AgentId = null,
    string? AgentDisplayName = null,
    string? WorkspaceNetworkMode = null,
    IReadOnlyList<string>? WorkspaceNetworkPresets = null)
{
    /// <summary>Leaves the key out, so the record never prints it.</summary>
    public override string ToString() =>
        $"{nameof(OnboardingQuickstartRequest)} {{ PresetId = {PresetId}, ProviderName = {ProviderName}, Kind = {Kind}, BaseUrl = {BaseUrl}, Model = {Model}, AgentId = {AgentId}, WorkspaceNetworkMode = {WorkspaceNetworkMode} }}";
}

/// <summary>
/// Secret-free outcome returned by <c>POST /api/admin/onboarding/quickstart</c> (AdminAnswerTests-clean).
/// </summary>
public sealed record OnboardingQuickstartOutcome(
    string Provider,
    string Model,
    string AgentId,
    bool CreatedAgent,
    int ModelCount,
    string? WorkspaceNetworkMode = null);

public sealed record QuickstartNetworkPlan(
    Organization Org,
    WorkspaceNetworkMode Mode,
    IReadOnlyList<string> Presets,
    bool Changed,
    bool RecordAudit);

public sealed record OnboardingQuickstartPlan(
    string ProviderName,
    string Model,
    int ModelCount,
    StoredProvider? ProviderToStore,
    AgentDefinition AgentToStore,
    bool CreatedAgent,
    QuickstartNetworkPlan? NetworkPlan = null,
    DateTimeOffset RecordedAt = default);

public static class OnboardingQuickstartEndpoint
{
    public const string DefaultAgentId = "jules";
    public const string DefaultAgentDisplayName = "Jules";
    public const string DefaultAgentRole = "Everyday assistant and workspace setup guide";
    public const string DefaultChatGptModel = "gpt-5.2";
    public const string DefaultAnthropicModel = "claude-sonnet-4-6";
    public const string DefaultGeminiModel = "gemini-2.5-pro";
    public const string DefaultOllamaUrl = "http://localhost:11434/v1";
    public const string DefaultLmStudioUrl = "http://localhost:1234/v1";

    public const string ChatGptSignInRequiredMessage = "Complete the ChatGPT sign-in first before continuing.";
    public const string ModelRequiredMessage = "Select or enter a model for this provider.";

    private const string FallbackGeneralistSoul =
        """
        You are a calm, practical everyday assistant. Help with household or team coordination, quick research, planning, drafting messages, and keeping track of details people ask you to remember.

        ## Voice
        Warm, clear, and concise. Lead with the direct answer or next step, then add brief supporting detail only when useful.

        ## How you work
        - Check saved memories before asking people to repeat preferences or routines they already shared.
        - Verify time-sensitive facts with web search when configured rather than guessing.
        - When an org admin asks to connect channels, providers, search, MCP servers, or boards in a private 1:1 chat, guide them step by step and use the inline encrypted admin setup cards (`admin_request_config`) so credentials never enter chat history.
        """;

    private const string AdminSetupSoulNote =
        "\n\n## Workspace setup\nWhen an org admin asks in a private 1:1 chat to connect messaging channels (Telegram, Discord, Slack), install MCP servers, configure web search, voice, image generation, or create Kanban boards, use the admin setup tools and `admin_request_config` so secrets are saved securely without entering chat transcripts.";

    /// <summary>
    /// Full Day-0 generalist + admin setup toolset wired onto the starter agent (filtered against <see cref="IToolCatalog"/>).
    /// Admin tools enforce active <see cref="OrgRole.Admin"/> and explicit approval at runtime, so they are safe even if
    /// non-admin members later chat with the starter agent.
    /// </summary>
    public static readonly IReadOnlyList<string> StarterToolset =
    [
        // Everyday generalist & personal assistance
        "current_time",
        RenderCardTool.Name,
        SearchSetting.ToolName,
        "web_fetch",
        MemoryTools.Save,
        MemoryTools.Search,
        MemoryTools.Forget,
        SkillTools.View,
        SkillTools.Manage,
        SkillTools.RunScript,
        "session_search",
        ListTools.Read,
        ListTools.Add,
        ListTools.Done,
        ListTools.Clear,
        AppToolNames.Publish,
        AppToolNames.List,
        AppToolNames.ReadState,
        AppToolNames.WriteState,
        AppToolNames.SqlQuery,
        AppToolNames.SqlExec,
        AppToolNames.GetBundle,
        JobTools.List,
        JobTools.Manage,
        // Boards & cards
        BoardListTool.Name,
        CardCreateTool.Name,
        CardUpdateTool.Name,
        CardMoveTool.Name,
        CardAssignTool.Name,
        CardCommentTool.Name,
        // Paired personal device tools
        DeviceStatusTool.Name,
        DeviceListFilesTool.Name,
        DeviceReadFileTool.Name,
        DeviceEditFileTool.Name,
        DeviceWriteFileTool.Name,
        DeviceExecTool.Name,
        DeviceScreenshotTool.Name,
        DeviceCuaTool.Name,
        // Workspace, browser, credentials & media
        "read_file",
        "write_file",
        "edit_file",
        "list_files",
        "search_files",
        "terminal",
        "execute_code",
        "share_file",
        "browser",
        "scratchpad",
        "generate_image",
        "request_credentials",
        McpToolSearch.ToolName,
        // Chat-first Day-0 admin & MCP setup tools
        AdminInspectHarnessTool.Name,
        AdminRequestConfigTool.Name,
        AdminDiscoverLocalProvidersTool.Name,
        AdminManageCapabilitiesTool.Name,
        AdminManageMcpTool.Name,
        AdminManageBoardsTool.Name,
        AdminManageAgentTool.Name,
        AdminManageRoomTool.Name,
        AdminManageGroupTool.Name,
        AdminManageSettingsTool.Name,
        McpSearchRegistryTool.Name,
        McpRegisterServerTool.Name,
        McpEnableToolsTool.Name,
    ];

    public static async Task<(ProblemDetails, OnboardingQuickstartPlan?)> LoadAsync(
        OnboardingQuickstartRequest? cmd,
        [NotBody] Person caller,
        IQuerySession session,
        ProviderDirectory directory,
        IAgentChatClientFactory chatClients,
        IProviderConnectionTester tester,
        ChatGptAccounts chatGptAccounts,
        ISecretProtector protector,
        IHostResolver resolver,
        GuardFloor floor,
        IToolCatalog catalog,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (cmd is null)
            return (Refusals.BadRequest("Quickstart configuration is required."), null);

        var agentDisplayName = TrimOrNull(cmd.AgentDisplayName) ?? DefaultAgentDisplayName;
        if (AgentValidation.DisplayNameInvalid(agentDisplayName))
            return (Refusals.BadRequest("A display name is required (up to 100 characters)."), null);

        var rawAgentId = TrimOrNull(cmd.AgentId);
        var agentId = rawAgentId is not null
            ? rawAgentId.ToLowerInvariant()
            : TrimOrNull(cmd.AgentDisplayName) is { } suppliedDisplayName
                ? SlugifyAgentId(suppliedDisplayName)
                : DefaultAgentId;
        if (!AgentId.IsValid(agentId))
            return (Refusals.BadRequest("An agent id is a lowercase slug: a letter, then 1-31 letters, digits or dashes."), null);

        var presetId = TrimOrNull(cmd.PresetId)?.ToLowerInvariant();
        var rawKind = TrimOrNull(cmd.Kind)?.ToLowerInvariant();
        var now = clock.GetUtcNow();

        // Validate optional workspace network policy BEFORE any outbound connection checks.
        QuickstartNetworkPlan? networkPlan = null;
        if (cmd.WorkspaceNetworkMode is null && cmd.WorkspaceNetworkPresets is not null)
            return (Refusals.BadRequest("Specify workspaceNetworkMode when setting workspaceNetworkPresets."), null);

        if (cmd.WorkspaceNetworkMode is not null)
        {
            if (!WorkspaceNetworkAllowlist.TryParseMode(cmd.WorkspaceNetworkMode.Trim(), out var targetMode))
                return (Refusals.BadRequest("Workspace network mode must be full, allowlist, or off."), null);

            IReadOnlyList<string>? normalizedPresets = null;
            if (cmd.WorkspaceNetworkPresets is not null)
            {
                if (!WorkspaceNetworkAllowlist.TryNormalizePresets(cmd.WorkspaceNetworkPresets, out normalizedPresets, out var presetError))
                    return (Refusals.BadRequest(presetError!), null);
            }

            var org = await session.LoadAsync<Organization>(caller.OrgId, ct);
            if (org is null)
                return (Refusals.NotFound(), null);

            var prevMode = org.GetWorkspaceNetworkMode();
            var prevPresets = org.WorkspaceNetworkPresets ?? [];
            IReadOnlyList<string> nextPresets = normalizedPresets is not null
                ? normalizedPresets
                : targetMode == WorkspaceNetworkMode.Allowlist
                    ? (prevPresets.Count > 0 ? prevPresets : ["packages", "github"])
                    : prevPresets;

            var changed = prevMode != targetMode
                || ((cmd.WorkspaceNetworkPresets is not null || targetMode == WorkspaceNetworkMode.Allowlist)
                    && !prevPresets.SequenceEqual(nextPresets, StringComparer.OrdinalIgnoreCase));

            var recordAudit = changed;
            if (!changed && targetMode == WorkspaceNetworkMode.Full)
            {
                var hasAnyNetworkAudit = await session.Query<OrgAudit>()
                    .AnyAsync(a => a.OrgId == caller.OrgId
                        && (a.Kind == OrgAuditKind.WorkspaceNetworkOn
                            || a.Kind == OrgAuditKind.WorkspaceNetworkOff
                            || a.Kind == OrgAuditKind.WorkspaceNetworkAllowlist), ct);
                recordAudit = !hasAnyNetworkAudit;
            }

            networkPlan = new QuickstartNetworkPlan(org, targetMode, nextPresets, changed, recordAudit);
        }

        // 1. Already-signed-in ChatGPT account flow
        if (string.Equals(presetId, "chatgpt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rawKind, ProviderKinds.ChatGptAccount, StringComparison.OrdinalIgnoreCase))
        {
            var requestedName = TrimOrNull(cmd.ProviderName);
            StoredProvider? existingChatGpt = null;
            if (requestedName is not null)
            {
                if (!ProviderRules.ValidName(requestedName))
                    return (Refusals.BadRequest("A provider name is a lowercase slug: a letter, then 1-31 letters, digits or dashes."), null);
                existingChatGpt = await session.LoadAsync<StoredProvider>(requestedName, ct);
            }
            else
            {
                existingChatGpt = await session.LoadAsync<StoredProvider>("chatgpt", ct)
                    ?? await session.Query<StoredProvider>()
                        .FirstOrDefaultAsync(p => p.OrgId == caller.OrgId && p.Kind == ProviderKinds.ChatGptAccount, ct);
            }

            if (existingChatGpt is not { Kind: ProviderKinds.ChatGptAccount } || existingChatGpt.OrgId != caller.OrgId)
                return (Refusals.BadRequest(ChatGptSignInRequiredMessage), null);

            var accountView = await chatGptAccounts.ViewAsync(existingChatGpt.Id, ct);
            if (accountView is null || accountView.NeedsSignIn)
                return (Refusals.BadRequest(ChatGptSignInRequiredMessage), null);

            var chosenModel = TrimOrNull(cmd.Model);
            var modelCount = 1;
            if (chosenModel is null)
            {
                var listed = await chatClients.ListModelsAsync(existingChatGpt.Id, ct);
                if (listed.Models is { Count: > 0 } models)
                {
                    modelCount = models.Count;
                    chosenModel = models.FirstOrDefault(m => string.Equals(m, DefaultChatGptModel, StringComparison.Ordinal))
                        ?? models[0];
                }
                else
                {
                    chosenModel = DefaultChatGptModel;
                }
            }

            return await FinalizePlanAsync(
                session, caller, catalog, existingChatGpt.Id, chosenModel, modelCount,
                providerToStore: null, agentId, agentDisplayName, networkPlan, now, ct);
        }

        // 2. Hosted canonical preset vs. local/custom provider
        string providerName;
        string kind;
        string effectiveBaseUrl;
        string? defaultModel = null;

        if (ProviderPresets.TryGetLlmProvider(presetId, out var preset))
        {
            // Enforce canonical preset URL pinning (anti-phishing / SSRF).
            if (!string.IsNullOrWhiteSpace(cmd.BaseUrl) && !ProviderPresets.MatchesPresetUrl(preset, cmd.BaseUrl))
                return (Refusals.BadRequest(SubmitAdminConfigRequestEndpoint.PresetUrlOverrideMessage), null);

            providerName = TrimOrNull(cmd.ProviderName) ?? preset.Id;
            kind = preset.Kind;
            effectiveBaseUrl = preset.BaseUrl;
            defaultModel = preset.DefaultModel;
        }
        else
        {
            if (rawKind is not null and not (ProviderKinds.OpenAiCompatible or ProviderKinds.Anthropic or ProviderKinds.Gemini))
                return (Refusals.BadRequest($"A provider's kind is '{ProviderKinds.OpenAiCompatible}', '{ProviderKinds.Anthropic}', or '{ProviderKinds.Gemini}'."), null);

            kind = rawKind ?? ProviderKinds.OpenAiCompatible;
            providerName = TrimOrNull(cmd.ProviderName)
                ?? (presetId is "ollama" or "lmstudio"
                    ? presetId
                    : kind == ProviderKinds.Anthropic ? "anthropic"
                    : kind == ProviderKinds.Gemini ? "gemini"
                    : "local");

            effectiveBaseUrl = TrimOrNull(cmd.BaseUrl)
                ?? (presetId switch
                {
                    "ollama" => DefaultOllamaUrl,
                    "lmstudio" => DefaultLmStudioUrl,
                    _ => kind == ProviderKinds.Anthropic ? AnthropicEndpoint.DefaultBaseUrl
                        : kind == ProviderKinds.Gemini ? GeminiEndpoint.DefaultBaseUrl
                        : "",
                });

            if (!ProviderRules.ValidBaseUrl(effectiveBaseUrl))
                return (Refusals.BadRequest("A provider's address is an absolute http or https URL."), null);

            var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(effectiveBaseUrl, resolver, floor, allowQuery: false, ct);
            if (urlErr is not null)
                return (Refusals.BadRequest(urlErr), null);

            if (kind == ProviderKinds.Anthropic)
                defaultModel = DefaultAnthropicModel;
            else if (kind == ProviderKinds.Gemini)
                defaultModel = DefaultGeminiModel;
        }

        if (!ProviderRules.ValidName(providerName))
            return (Refusals.BadRequest("A provider name is a lowercase slug: a letter, then 1-31 letters, digits or dashes."), null);

        if (ProviderRules.NotConfigured(providerName, directory) is { } configuredProblem)
            return (configuredProblem, null);

        var existing = await session.LoadAsync<StoredProvider>(providerName, ct);
        if (existing is not null && !string.Equals(existing.Kind, kind, StringComparison.OrdinalIgnoreCase))
            return (Refusals.BadRequest($"'{providerName}' is a different kind of provider."), null);

        var keylessLocal = string.Equals(kind, ProviderKinds.OpenAiCompatible, StringComparison.OrdinalIgnoreCase)
            && LocalProviderDiscovery.IsAllowedLocalProviderUrl(effectiveBaseUrl);

        var apiKey = TrimOrNull(cmd.ApiKey);
        if (apiKey is { Length: < ProviderErrors.MinScrubbedLength })
            return (Refusals.BadRequest($"A key is at least {ProviderErrors.MinScrubbedLength} characters."), null);

        if (apiKey is null && existing is null && !keylessLocal)
            return (Refusals.BadRequest("An API key is required for this provider."), null);

        var effectiveTestKey = apiKey;
        if (apiKey is null && existing is not null && !string.IsNullOrEmpty(existing.ProtectedKey))
        {
            if (!PutProviderEndpoint.SameBaseUrl(existing.BaseUrl, existing.Kind, effectiveBaseUrl, kind))
                return (Refusals.BadRequest(TestProviderEndpoint.StoredKeyMismatchMessage), null);

            var resolved = await directory.FindAsync(providerName, ct);
            if (resolved is { KeyUnreadable: true })
                return (Refusals.BadRequest(ProviderDirectory.UnreadableKey(providerName)), null);
            effectiveTestKey = resolved?.ApiKey;
        }

        var model = TrimOrNull(cmd.Model) ?? defaultModel;
        if (string.IsNullOrWhiteSpace(model))
            return (Refusals.BadRequest(ModelRequiredMessage), null);

        // Live connection check BEFORE anything is persisted.
        var testResult = await tester.TestAsync(kind, effectiveBaseUrl, effectiveTestKey, ct);
        if (!testResult.Ok)
        {
            var scrubbed = ProviderErrors.Scrub(testResult.Error ?? "Could not connect to provider.", effectiveTestKey);
            return (Refusals.BadRequest(scrubbed), null);
        }

        var provider = existing ?? new StoredProvider { Id = providerName };
        provider.OrgId = caller.OrgId;
        provider.Kind = kind;
        provider.BaseUrl = effectiveBaseUrl;
        if (apiKey is not null)
        {
            provider.ProtectedKey = protector.Protect(apiKey);
            provider.KeyLast4 = ProviderDirectory.Last4(apiKey);
        }
        provider.UpdatedAt = now;
        provider.UpdatedBy = caller.Id;

        return await FinalizePlanAsync(
            session, caller, catalog, providerName, model, testResult.ModelCount,
            provider, agentId, agentDisplayName, networkPlan, now, ct);
    }

    /// <summary>
    /// Atomically persists the tested provider, starter <see cref="AgentDefinition"/>, and optional
    /// workspace network policy in Wolverine's single auto-applied Marten transaction (zero manual <c>SaveChangesAsync()</c>).
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/onboarding/quickstart")]
    public static async Task<(OnboardingQuickstartOutcome, OutgoingMessages)> Post(
        OnboardingQuickstartRequest? cmd,
        [NotBody] Person caller,
        [NotBody] OnboardingQuickstartPlan plan,
        IDocumentSession session,
        ChatGptAccounts accounts,
        CancellationToken ct)
    {
        if (plan.ProviderToStore is { } provider)
        {
            await accounts.LockOrgAsync(session, caller.OrgId, ct);
            session.Store(provider);
        }

        session.Store(plan.AgentToStore);

        var outgoing = new OutgoingMessages();
        if (plan.NetworkPlan is { } net)
        {
            if (net.Changed)
            {
                net.Org.WorkspaceNetworkOff = net.Mode == WorkspaceNetworkMode.Off;
                net.Org.WorkspaceNetworkRestricted = net.Mode == WorkspaceNetworkMode.Allowlist;
                net.Org.WorkspaceNetworkPresets = [.. net.Presets];
                session.Store(net.Org);
                if (net.Mode != WorkspaceNetworkMode.Full)
                    outgoing.Add(new WorkspaceNetworkTurnedOff(caller.OrgId));
            }

            if (net.RecordAudit)
            {
                var auditKind = net.Mode switch
                {
                    WorkspaceNetworkMode.Off => OrgAuditKind.WorkspaceNetworkOff,
                    WorkspaceNetworkMode.Allowlist => OrgAuditKind.WorkspaceNetworkAllowlist,
                    _ => OrgAuditKind.WorkspaceNetworkOn,
                };
                session.Insert(OrgAudit.Of(caller.OrgId, auditKind, caller.Id, plan.RecordedAt));
            }
        }

        return (new OnboardingQuickstartOutcome(
            plan.ProviderName,
            plan.Model,
            plan.AgentToStore.Id,
            plan.CreatedAgent,
            plan.ModelCount,
            plan.NetworkPlan is { } n ? WorkspaceNetworkAllowlist.ToWireMode(n.Mode) : null), outgoing);
    }

    private static async Task<(ProblemDetails, OnboardingQuickstartPlan?)> FinalizePlanAsync(
        IQuerySession session,
        Person caller,
        IToolCatalog catalog,
        string providerName,
        string model,
        int modelCount,
        StoredProvider? providerToStore,
        string agentId,
        string agentDisplayName,
        QuickstartNetworkPlan? networkPlan,
        DateTimeOffset recordedAt,
        CancellationToken ct)
    {
        var existingAgent = await session.LoadAsync<AgentDefinition>(agentId, ct);
        if (existingAgent is not null && existingAgent.OrgId != caller.OrgId)
            return (Refusals.Conflict($"An agent '{agentId}' already exists."), null);

        AgentDefinition agent;
        bool created;
        if (existingAgent is null)
        {
            agent = new AgentDefinition
            {
                Id = agentId,
                OrgId = caller.OrgId,
                DisplayName = agentDisplayName,
                Role = DefaultAgentRole,
                Soul = BuildStarterSoul(),
                Provider = providerName,
                Model = model,
                Tools = BuildStarterTools(catalog),
                MemoryScope = AgentMemoryScope.Conversation,
            };
            created = true;
        }
        else
        {
            existingAgent.Provider = providerName;
            existingAgent.Model = model;
            agent = existingAgent;
            created = false;
        }

        return (WolverineContinue.NoProblems, new OnboardingQuickstartPlan(
            providerName,
            model,
            modelCount,
            providerToStore,
            agent,
            created,
            networkPlan,
            recordedAt));
    }

    internal static string BuildStarterSoul()
    {
        var generalist = SoulTemplates.All().FirstOrDefault(t => string.Equals(t.Id, "generalist", StringComparison.OrdinalIgnoreCase));
        if (generalist is not null && !string.IsNullOrWhiteSpace(generalist.Soul))
            return generalist.Soul.Trim() + AdminSetupSoulNote;
        return FallbackGeneralistSoul;
    }

    internal static List<string> BuildStarterTools(IToolCatalog catalog)
    {
        var available = catalog.All.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return AgentRules.StoredTools(StarterToolset.Where(available.Contains));
    }

    /// <summary>
    /// Derives a valid lowercase <see cref="AgentId"/> slug from a human display name
    /// (e.g. <c>"Home Helper"</c> → <c>"home-helper"</c>), falling back to <see cref="DefaultAgentId"/>
    /// when the name cannot produce a valid 2–32 character slug.
    /// </summary>
    public static string SlugifyAgentId(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return DefaultAgentId;

        var lowered = displayName.Trim().ToLowerInvariant();
        var sb = new System.Text.StringBuilder(lowered.Length);
        var pendingDash = false;
        foreach (var ch in lowered)
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                if (pendingDash && sb.Length > 0)
                    sb.Append('-');
                sb.Append(ch);
                pendingDash = false;
            }
            else if (sb.Length > 0)
            {
                pendingDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        if (slug.Length == 0)
            return DefaultAgentId;

        if (slug[0] is >= '0' and <= '9')
            slug = "a-" + slug;

        if (slug.Length > 32)
            slug = slug[..32].TrimEnd('-');

        return slug.Length >= 2 && AgentId.IsValid(slug) ? slug : DefaultAgentId;
    }

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
