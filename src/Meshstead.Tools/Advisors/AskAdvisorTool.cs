using System.Text.Json;
using Marten;
using Meshstead.Advisors;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Advisors;

/// <summary>
/// Consults the agent's configured read-only, toolless frontier advisor model for architectural plans,
/// security/edge-case second opinions, or debugging root-cause diagnoses without switching models or
/// losing prompt cache. Enforces a hard cap of <see cref="AdvisorLimits.MaxToolCallsPerTurn"/> calls per turn
/// and blocks invocation from inside nested subagent runs.
/// </summary>
public sealed class AskAdvisorTool : ITool
{
    public const string Name = SubagentDelegationPolicy.AskAdvisorToolName;

    private const string Schema =
        """
        {
          "type": "object",
          "properties": {
            "question": {
              "type": "string",
              "minLength": 1,
              "maxLength": 4000,
              "description": "Focused question for your read-only frontier advisor (architectural plan, edge-case/security second opinion, or root-cause diagnosis)."
            },
            "context": {
              "type": "string",
              "maxLength": 12000,
              "description": "Optional relevant code snippet, error output, or constraints to ground the advisor's answer."
            }
          },
          "required": ["question"]
        }
        """;

    public ToolDefinition Definition { get; } = new(
        Name,
        "Ask your configured read-only frontier advisor model for an architectural plan, security or edge-case second opinion, or debugging root-cause diagnosis without switching models or losing your prompt cache. The advisor has no tools and cannot modify state. Limited to 3 calls per turn.",
        Schema,
        ToolEffect.Read,
        TimeSpan.FromSeconds(50),
        Group: ToolGroups.Orchestration);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = Visibility.Of(Scope.Room(ctx.Room));
        var callScope = services.GetService<ToolCallScope>();

        // Belt-and-suspenders guard on top of SubagentDelegationPolicy.IntersectTools.
        if (callScope is { DelegationDepth: > 0 } || callScope?.ParentSubagentRunId is not null)
            return ToolResult.Fail("ask_advisor is not available inside subagent runs.", visibility);

        if (!TryParseArgs(call.ArgumentsJson, out var args, out var parseErr))
            return ToolResult.Fail(parseErr, visibility);

        var store = services.GetRequiredService<IDocumentStore>();
        var currentStep = callScope?.Step ?? 0;
        var callId = !string.IsNullOrEmpty(call.CallId) ? call.CallId : (callScope?.CallId ?? "");
        var priorCalls = await CountPriorAdvisorCallsAsync(store, ctx.Turn.Value, currentStep, callId, ct);
        if (priorCalls >= AdvisorLimits.MaxToolCallsPerTurn)
        {
            return ToolResult.Fail(
                $"Advisor call limit ({AdvisorLimits.MaxToolCallsPerTurn} per turn) reached for this turn. Proceed with the guidance already gathered.",
                visibility);
        }

        var advisor = services.GetService<IAdvisorService>() ?? NoAdvisorService.Instance;
        var request = new AdvisorRequest(
            ctx.Org.Value,
            ctx.Thread.Value,
            ctx.Turn.Value,
            ctx.Agent.Value,
            args.Question,
            args.Context,
            AdvisorLimits.PurposeTool,
            PersonId: ctx.Speaker.Value != Guid.Empty ? ctx.Speaker.Value : null);

        AdvisorResult result;
        try
        {
            result = await advisor.AdviseAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult.Fail($"Advisor consultation failed: {ex.Message}", visibility);
        }

        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Guidance))
        {
            return ToolResult.Fail(
                result.RefusalOrError ?? "The advisor model is unavailable or returned no guidance.",
                visibility);
        }

        var header = !string.IsNullOrWhiteSpace(result.Model)
            ? $"[Advisor: {result.Model}]"
            : "[Advisor]";
        return ToolResult.Ok($"{header}\n{result.Guidance.Trim()}", visibility);
    }

    internal static async Task<int> CountPriorAdvisorCallsAsync(
        IDocumentStore store,
        Guid turnId,
        int currentStep,
        string callId,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var turn = await q.LoadAsync<TurnRecord>(turnId, ct);
        var maxStep = Math.Max(currentStep, turn?.Step ?? 0);
        if (maxStep <= 0)
            return 0;

        var stepIds = Enumerable.Range(1, maxStep)
            .Select(s => TurnStepRecord.IdFor(turnId, s))
            .ToArray();
        var steps = await q.LoadManyAsync<TurnStepRecord>(ct, stepIds);
        return CountPriorCalls(steps, currentStep, callId);
    }

    internal static int CountPriorCalls(IEnumerable<TurnStepRecord?> steps, int currentStep, string callId)
    {
        var prior = 0;
        foreach (var step in steps.Where(s => s is not null).OrderBy(s => s!.Step))
        {
            foreach (var stepCall in step!.Calls)
            {
                if (!string.Equals(stepCall.Tool, Name, StringComparison.Ordinal))
                    continue;
                if ((currentStep <= 0 || step.Step == currentStep)
                    && !string.IsNullOrEmpty(callId)
                    && string.Equals(stepCall.CallId, callId, StringComparison.Ordinal))
                {
                    return prior;
                }
                prior++;
            }
        }
        return prior;
    }

    internal sealed record Args(string Question, string? Context);

    internal static bool TryParseArgs(string json, out Args args, out string error)
    {
        args = new Args("", null);
        error = "";
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "The arguments were not valid JSON.";
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "The arguments were not a JSON object.";
            return false;
        }

        if (!root.TryGetProperty("question", out var questionEl) || questionEl.ValueKind != JsonValueKind.String)
        {
            error = "\"question\" is required and must be text.";
            return false;
        }

        var question = questionEl.GetString()!.Trim();
        if (question.Length == 0)
        {
            error = "\"question\" cannot be blank.";
            return false;
        }
        if (question.Length > AdvisorLimits.MaxQuestionChars)
        {
            error = $"\"question\" can be at most {AdvisorLimits.MaxQuestionChars} characters.";
            return false;
        }

        string? context = null;
        if (root.TryGetProperty("context", out var contextEl) && contextEl.ValueKind != JsonValueKind.Null)
        {
            if (contextEl.ValueKind != JsonValueKind.String)
            {
                error = "\"context\" must be text.";
                return false;
            }
            var trimmed = contextEl.GetString()!.Trim();
            if (trimmed.Length > AdvisorLimits.MaxContextChars)
            {
                error = $"\"context\" can be at most {AdvisorLimits.MaxContextChars} characters.";
                return false;
            }
            if (trimmed.Length > 0)
                context = trimmed;
        }

        args = new Args(question, context);
        return true;
    }
}
