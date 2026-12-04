using System.Globalization;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Secrets;
using Meshstead.Subagents;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Subagents;

/// <summary>
/// Executes tool calls for an isolated subagent step, enforcing intersected toolsets,
/// secret scrubbing, and unattended approval denial (subagents never block on interactive cards).
/// </summary>
public sealed class SubagentToolRunner(
    ToolRegistry registry,
    ToolSettings settings,
    IDocumentStore store,
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<SubagentToolRunner> logger) : ISubagentToolRunner
{
    public async Task<SubagentToolExecutionResult> ExecuteAsync(SubagentToolRequest request, CancellationToken ct)
    {
        var roomScope = Scope.Room(request.Context.Room).ToString();
        var name = request.Call.Tool;
        var allowedSet = request.AllowedTools.ToHashSet(StringComparer.Ordinal);
        foreach (var always in registry.AlwaysOffered)
            allowedSet.Add(always);

        if (!allowedSet.Contains(name))
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Refused,
                $"{name} is not in this subagent's allowed toolset.",
                roomScope,
                false);
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;

        var callScope = services.GetRequiredService<ToolCallScope>();
        callScope.TurnId = request.SubagentRunId;
        callScope.Context = request.Context;
        callScope.Step = request.Step;
        callScope.CallId = request.Call.CallId;
        callScope.DelegationDepth = request.DelegationDepth;
        callScope.ParentSubagentRunId = request.SubagentRunId;
        callScope.EffectiveTools = request.AllowedTools;
        var cap = Math.Max(1, Math.Min(settings.MaxResultChars, request.MaxResultChars ?? int.MaxValue));
        callScope.MaxResultChars = cap;

        ITool? tool;
        if (registry.TryGet(name, out var builtIn))
        {
            if (services.GetService<IPluginCatalog>()?.PluginOfTool(name) is { } pluginId)
            {
                await using var orgQ = store.QuerySession();
                var org = await orgQ.LoadAsync<Organization>(request.Context.Org.Value, ct);
                if (org is not null && !org.IsPluginEnabled(pluginId))
                {
                    return new SubagentToolExecutionResult(
                        ToolOutcome.Refused,
                        "This tool's plugin is disabled for your organization.",
                        roomScope,
                        false);
                }
            }
            tool = builtIn;
        }
        else if (name.StartsWith("mcp_", StringComparison.Ordinal)
            && await services.GetRequiredService<McpServerStore>().FindToolAsync(request.Context.Org, name, ct) is { } foundMcp)
        {
            tool = new McpDynamicTool(foundMcp.Server, foundMcp.Spec);
        }
        else
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Refused,
                $"There is no tool named '{name}'.",
                roomScope,
                false);
        }

        if (!IsJsonObject(request.Call.ArgumentsJson))
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Refused,
                "The arguments were not a JSON object. Send the call again with valid JSON.",
                roomScope,
                false);
        }

        // Scrub secrets from arguments before checking or invoking.
        var held = await ListSecretsAsync(services, ct);
        if (held is null)
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Refused,
                SecretForms.NotChecked,
                roomScope,
                false);
        }

        var scrubbedCall = request.Call with { ArgumentsJson = SecretForms.Scrub(request.Call.ArgumentsJson, held) };

        if (tool.Definition.Effect == ToolEffect.Destructive)
        {
            return new SubagentToolExecutionResult(
                ToolOutcome.Denied,
                $"{tool.Definition.Name} is destructive and cannot run inside an unattended subagent.",
                roomScope,
                false);
        }

        var need = await tool.ApprovalNeededAsync(scrubbedCall, request.Context, services, ct);
        if (need is not null)
        {
            if (need.Failure is { } failure)
            {
                return new SubagentToolExecutionResult(ToolOutcome.Failed, failure, roomScope, false);
            }
            return new SubagentToolExecutionResult(
                ToolOutcome.Denied,
                $"Action requires human approval ({need.Reason}) and cannot be approved inside an unattended subagent.",
                roomScope,
                false);
        }

        var budget = await ResolveBudgetAsync(tool.Definition, request.Context.Agent.Value, ct);
        callScope.Budget = budget;

        using var timeout = new CancellationTokenSource(budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        ToolResult? result;
        try
        {
            result = await tool.InvokeAsync(scrubbedCall, request.Context, services, linked.Token).WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SubagentToolExecutionResult(ToolOutcome.Failed, $"{tool.Definition.Name} was stopped before it finished.", roomScope, false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            var seconds = budget.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            return new SubagentToolExecutionResult(ToolOutcome.Failed, $"{tool.Definition.Name} did not finish within {seconds} seconds.", roomScope, false);
        }
        catch (Exception e)
        {
            var cleanErr = await CleanAsync(e.Message, services);
            var msg = Cut(cleanErr.Text, ExecuteToolHandler.MaxErrorChars);
            logger.LogWarning("Subagent tool {Tool} failed on run {RunId}: {Error}", tool.Definition.Name, request.SubagentRunId, e.GetType().Name);
            return new SubagentToolExecutionResult(ToolOutcome.Failed, msg, roomScope, false);
        }

        if (result is null || result.Visibility is null)
            return new SubagentToolExecutionResult(ToolOutcome.Failed, $"{tool.Definition.Name} returned no valid result.", roomScope, false);

        var orgSnapshot = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(request.Context.Org, ct);
        var resultScope = result.Visibility.Scope.ToString();
        if (!VisibilityPolicy.UsableFor(request.Context.Audience, result.Visibility, orgSnapshot))
        {
            return new SubagentToolExecutionResult(
                result.Outcome,
                SubagentDelegationPolicy.WithheldResult,
                resultScope,
                false,
                callScope.LastSpawnedSubagentRunId,
                Withheld: true);
        }

        var (cleaned, windowCut) = await CleanAsync(result.Content ?? "", services);
        var truncated = windowCut || cleaned.Length > cap;
        var finalText = cleaned.Length <= cap ? cleaned : Cut(cleaned, cap) + $"\n[Result cut at {cap.ToString("N0", CultureInfo.InvariantCulture)} characters.]";

        return new SubagentToolExecutionResult(
            result.Outcome,
            finalText,
            resultScope,
            truncated,
            callScope.LastSpawnedSubagentRunId);
    }

    private async Task<TimeSpan> ResolveBudgetAsync(ToolDefinition def, string agentId, CancellationToken ct)
    {
        if (!ToolLimits.IsLong(def)) return def.Timeout;
        await using var q = store.QuerySession();
        var agent = await q.LoadAsync<AgentDefinition>(agentId, ct);
        var seconds = agent?.BudgetSecondsFor(def) ?? (int)ToolRegistry.DefaultLongBudget.TotalSeconds;
        var budget = TimeSpan.FromSeconds(seconds);
        return budget < def.Timeout ? budget : def.Timeout;
    }

    private static async Task<IReadOnlyList<string>?> ListSecretsAsync(IServiceProvider services, CancellationToken ct)
    {
        try
        {
            var all = new List<string>();
            foreach (var source in services.GetServices<IKnownSecrets>())
                all.AddRange(await source.ListAsync(ct));
            return all;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(string Text, bool Cut)> CleanAsync(string raw, IServiceProvider services)
    {
        try
        {
            var listed = new List<string>();
            foreach (var source in services.GetServices<IKnownSecrets>())
                listed.AddRange(source.ForContent(await source.ListAsync(CancellationToken.None)));
            var held = HeldSecrets.Of(listed);
            var clean = AnswerText.Clean(raw, held, out _, out _);
            return (clean, false);
        }
        catch (Exception e)
        {
            logger.LogWarning("Could not scrub subagent tool output ({Error})", e.GetType().Name);
            return (SecretForms.Unchecked, false);
        }
    }

    private static bool IsJsonObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..TextCuts.End(text, max)];
}
