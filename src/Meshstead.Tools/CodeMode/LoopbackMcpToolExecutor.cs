using System.Text;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Knowledge;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Subagents;
using Meshstead.UiCards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Tools.CodeMode;

/// <summary>
/// Executes allowlisted Meshstead platform tools invoked by a bridged external ACP agent over the
/// per-turn ephemeral loopback MCP server. Enforces Wall-1 allowlist + approval fail-closed + audience
/// visibility, Wall-2 call/time/byte budgets (24 calls/turn, 15s/call, 64 KiB UTF-8 output), and Wall-3
/// mandatory sanitization (<see cref="CodeModeResultSanitizer"/>).
/// </summary>
public sealed class LoopbackMcpToolExecutor(
    ToolRegistry registry,
    CodeModeResultSanitizer sanitizer,
    IServiceScopeFactory scopes,
    TimeProvider time,
    IPluginCatalog? plugins = null,
    ILogger<LoopbackMcpToolExecutor>? logger = null) : ILoopbackMcpToolExecutor
{
    public const int MaxLoopbackCallsPerTurn = 24;
    public const int MaxResultBytes = 64 * 1024;
    public const string TruncatedMarker = "\n...[truncated at 64 KiB]";
    public static readonly TimeSpan PerCallTimeout = TimeSpan.FromSeconds(15);

    private const int MaxCitationsPerCall = 5;
    private readonly ILogger _log = logger ?? NullLogger<LoopbackMcpToolExecutor>.Instance;

    public IReadOnlyList<NodeAcpLoopbackToolSpecInfo> BuildToolSpecs(AgentDefinition agent, Organization org)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(org);

        if (agent.External is { EnableLoopbackMcp: false })
            return [];

        var specs = new List<NodeAcpLoopbackToolSpecInfo>();
        foreach (var def in registry.All)
        {
            if (!LoopbackMcpToolPolicy.IsAllowed(def.Name, agent, org, def.Group, plugins))
                continue;
            specs.Add(new NodeAcpLoopbackToolSpecInfo(def.Name, def.Description, def.ParametersSchema));
        }

        return specs;
    }

    public async Task<LoopbackMcpToolExecutionResult> ExecuteAsync(
        TurnContext ctx,
        AgentDefinition agent,
        Organization org,
        string toolName,
        string argumentsJson,
        int callCountSoFar,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(org);

        if (agent.External is { EnableLoopbackMcp: false })
            return Fail("Loopback Meshstead MCP is disabled for this agent.");

        if (callCountSoFar >= MaxLoopbackCallsPerTurn)
            return Fail($"Loopback tool call budget exhausted ({MaxLoopbackCallsPerTurn} calls per turn).");

        if (!LoopbackMcpToolPolicy.IsAllowed(toolName, agent, org, group: null, plugins))
            return Fail($"Tool '{toolName}' is not permitted over loopback Meshstead MCP.");

        if (!registry.TryGet(toolName, out var tool))
            return Fail($"Tool '{toolName}' is not registered.");

        if (!LoopbackMcpToolPolicy.IsAllowed(toolName, agent, org, tool.Definition.Group, plugins))
            return Fail($"Tool '{toolName}' is not permitted over loopback Meshstead MCP.");

        var rawSecrets = await sanitizer.ListRawSecretsAsync(leaseToken: "", ct).ConfigureAwait(false);
        if (rawSecrets is null)
            return Fail(SecretForms.NotChecked);

        var heldForContent = await sanitizer.LoadHeldForContentAsync(leaseToken: "").ConfigureAwait(false);
        if (heldForContent is null)
            return Fail(SecretForms.NotChecked);

        var scrubbedArgs = SecretForms.Scrub(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson, rawSecrets);
        if (scrubbedArgs.Contains(SecretForms.Unchecked, StringComparison.Ordinal))
            return Fail(SecretForms.NotChecked);

        var effectiveTimeout = tool.Definition.Timeout < PerCallTimeout
            ? tool.Definition.Timeout
            : PerCallTimeout;

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;

        var callId = $"lb-{Guid.NewGuid():N}"[..16];
        var allowedNames = BuildToolSpecs(agent, org).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        if (services.GetService<ToolCallScope>() is { } callScope)
        {
            callScope.TurnId = ctx.Turn.Value;
            callScope.Context = ctx;
            callScope.Step = 0;
            callScope.CallId = callId;
            callScope.Budget = effectiveTimeout;
            callScope.Approved = false;
            callScope.ApprovedKey = null;
            callScope.IsCodeMode = true;
            callScope.MaxResultChars = MaxResultBytes;
            callScope.DelegationDepth = 0;
            callScope.ParentSubagentRunId = null;
            callScope.EffectiveTools = allowedNames;
        }

        var toolCall = new ToolCall(callId, toolName, scrubbedArgs);
        using var timeoutCts = new CancellationTokenSource(effectiveTimeout, time);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        ApprovalNeed? need;
        try
        {
            need = await tool.ApprovalNeededAsync(toolCall, ctx, services, linkedCts.Token)
                .WaitAsync(linkedCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Fail($"Tool '{toolName}' timed out after {(int)Math.Ceiling(effectiveTimeout.TotalSeconds)}s.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Fail($"Tool '{toolName}' was cancelled.");
        }
        catch (Exception ex)
        {
            var (errText, _) = CodeModeResultSanitizer.CleanWithMaxBytes(ex.Message, heldForContent, MaxResultBytes, TruncatedMarker);
            return Fail(errText);
        }

        if (need is not null)
        {
            if (need.Failure is { } failure)
            {
                var (cleanFailure, _) = CodeModeResultSanitizer.CleanWithMaxBytes(failure, heldForContent, MaxResultBytes, TruncatedMarker);
                return Fail(cleanFailure);
            }
            return Fail($"Tool '{toolName}' requires interactive approval and cannot run over loopback Meshstead MCP.");
        }

        ToolResult result;
        try
        {
            result = await tool.InvokeAsync(toolCall, ctx, services, linkedCts.Token)
                .WaitAsync(linkedCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Fail($"Tool '{toolName}' timed out after {(int)Math.Ceiling(effectiveTimeout.TotalSeconds)}s.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Fail($"Tool '{toolName}' was cancelled.");
        }
        catch (Exception ex)
        {
            var (errText, _) = CodeModeResultSanitizer.CleanWithMaxBytes(ex.Message, heldForContent, MaxResultBytes, TruncatedMarker);
            return Fail(errText);
        }

        if (result.Visibility is null)
            return Fail(SubagentDelegationPolicy.WithheldResult);

        var orgSnapshot = await ResolveOrgSnapshotAsync(ctx.Org, services, ct).ConfigureAwait(false);
        if (orgSnapshot is null || !VisibilityPolicy.UsableFor(ctx.Audience, result.Visibility, orgSnapshot))
            return Fail(SubagentDelegationPolicy.WithheldResult);

        var (cleaned, _) = CodeModeResultSanitizer.CleanWithMaxBytes(result.Content, heldForContent, MaxResultBytes, TruncatedMarker);
        var ok = result.Outcome == ToolOutcome.Succeeded;
        List<TurnPartAdded>? parts = null;
        if (ok && result.Outputs is { Count: > 0 })
            parts = BuildTurnParts(ctx, callId, toolName, result, heldForContent);

        return new LoopbackMcpToolExecutionResult(
            Ok: ok,
            ScrubbedText: cleaned,
            IsError: !ok,
            Parts: parts is { Count: > 0 } ? parts : null);
    }

    private List<TurnPartAdded> BuildTurnParts(
        TurnContext ctx,
        string callId,
        string toolName,
        ToolResult result,
        HeldSecrets heldForContent)
    {
        var parts = new List<TurnPartAdded>();
        var seenCitations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uiCardCount = 0;
        var citationCount = 0;
        var scopeStr = result.Visibility.Scope.ToString();
        var now = time.GetUtcNow();

        foreach (var output in result.Outputs)
        {
            if (output is UiCardOutput uiCard && string.Equals(toolName, RenderCardTool.Name, StringComparison.Ordinal))
            {
                if (uiCardCount >= ToolOutputChecks.MaxUiCardsPerCall)
                    continue;

                if (!UiCardPartData.TryParse(uiCard.Json, out var cardData, out _, forceUntrusted: uiCard.Untrusted ? true : null))
                    continue;

                try
                {
                    var scrubbed = cardData.Scrub(text =>
                    {
                        var noAnsi = SecretForms.WithoutAnsi(text);
                        var pre = InvisibleUnicode.Sanitize(noAnsi);
                        var clean = AnswerText.Clean(pre, heldForContent, out _, out _);
                        return InvisibleUnicode.Sanitize(clean);
                    });
                    var json = scrubbed.ToJson();
                    if (Encoding.UTF8.GetByteCount(json) > UiCardPartData.MaxJsonBytes)
                        continue;

                    parts.Add(new TurnPartAdded(
                        ctx.Turn.Value,
                        Step: 0,
                        "uc-" + Guid.NewGuid().ToString("N")[..12],
                        TurnPartKinds.UiCard,
                        TurnPartKinds.UiCardVersion,
                        callId,
                        scrubbed.Summary(),
                        json,
                        scopeStr,
                        now));
                    uiCardCount++;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Could not scrub loopback UI card for tool {Tool}; omitting part.", toolName);
                }
                continue;
            }

            if (output is KnowledgeCitationOutput citation
                && (string.Equals(toolName, KnowledgeTools.Search, StringComparison.Ordinal)
                    || string.Equals(toolName, KnowledgeTools.Read, StringComparison.Ordinal))
                && citationCount < MaxCitationsPerCall)
            {
                var data = KnowledgeCitationPartData.Create(
                    citation.CollectionId,
                    citation.CollectionSlug,
                    citation.CollectionName,
                    citation.Path,
                    citation.Title,
                    citation.HeadingPath);
                if (data is null)
                    continue;
                var key = $"{data.CollectionId:N}|{data.Path}|{data.HeadingPath}";
                if (!seenCitations.Add(key))
                    continue;

                parts.Add(new TurnPartAdded(
                    ctx.Turn.Value,
                    Step: 0,
                    "kc-" + Guid.NewGuid().ToString("N")[..12],
                    TurnPartKinds.KnowledgeCitation,
                    TurnPartKinds.KnowledgeCitationVersion,
                    callId,
                    data.Summary(),
                    data.ToJson(),
                    scopeStr,
                    now));
                citationCount++;
            }
        }

        return parts;
    }

    private static async Task<OrgSnapshot?> ResolveOrgSnapshotAsync(OrgId orgId, IServiceProvider services, CancellationToken ct)
    {
        var source = services.GetService<IOrgSnapshotSource>();
        if (source is null)
            return null;
        return await source.GetAsync(orgId, ct).ConfigureAwait(false);
    }

    private static LoopbackMcpToolExecutionResult Fail(string message) =>
        new(Ok: false, ScrubbedText: message, IsError: true, Parts: null);
}
