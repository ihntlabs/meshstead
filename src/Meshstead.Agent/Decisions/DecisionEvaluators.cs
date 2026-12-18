using System.Text;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Rooms;

namespace Meshstead.Decisions;

public sealed record ComplexityAssessment(
    bool Confident,
    bool IsComplex,
    ReasoningEffort? RecommendedEffort);

/// <summary>
/// Pure, zero-I/O request builders and fail-open result interpreters for the three
/// <see cref="IDecisionClassifier"/> call sites: shared-room optional listening triage,
/// upfront complexity/auto-effort routing, and quiet-thread learner/reviewer no-op gating.
/// </summary>
public static class DecisionEvaluators
{
    public const string ShouldRespondQuestionId = "should_respond";
    public const string TaskComplexityQuestionId = "task_complexity";
    public const string HasLastingFactsQuestionId = "has_lasting_facts";
    public const string WorthSkillReviewQuestionId = "worth_skill_review";

    public const string QuietPassReason = "classifier-quiet";

    private const int MaxRecentMessages = 6;
    private const int MaxMessageSnippetChars = 600;
    public const int MaxGateTranscriptChars = 10_000;

    public static bool CanGateTranscript(string? transcriptText) =>
        !string.IsNullOrWhiteSpace(transcriptText) && transcriptText.Length <= MaxGateTranscriptChars;

    public static DecisionRequest BuildTurnStepRequest(
        AgentDefinition agent,
        MessageRecord trigger,
        IReadOnlyList<MessageRecord> recentMessages,
        IReadOnlyDictionary<PersonId, string> names,
        IReadOnlyDictionary<string, string> agentNames,
        IReadOnlyList<AgentDefinition> roomAgents,
        IReadOnlyDictionary<string, TurnStatus> onTrigger,
        bool includeOptionalTriage,
        bool includeComplexity)
    {
        var sb = new StringBuilder();
        sb.Append("Agent: ").Append(agent.DisplayName).Append(" (@").Append(agent.Id).Append(')');
        if (!string.IsNullOrWhiteSpace(agent.Role))
            sb.Append(" — ").Append(TruncateSingleLine(agent.Role, 200));
        sb.AppendLine();

        if (includeOptionalTriage && roomAgents.Count > 0)
        {
            sb.Append("Other agents in room: ");
            sb.AppendJoin(", ", roomAgents.Select(mate =>
            {
                var status = onTrigger.TryGetValue(mate.Id, out var st) ? st.ToString() : "None";
                return $"{mate.DisplayName} (@{mate.Id}: {status})";
            }));
            sb.AppendLine();
        }

        sb.AppendLine("Recent messages:");
        var visible = recentMessages
            .Where(m => !m.OffRecord)
            .TakeLast(MaxRecentMessages)
            .ToList();
        if (visible.Count == 0 || visible[^1].Id != trigger.Id)
            visible.Add(trigger);

        var uncutTexts = new List<string>(visible.Count + 1);
        if (!string.IsNullOrWhiteSpace(agent.Role))
            uncutTexts.Add(agent.Role);

        foreach (var msg in visible)
        {
            uncutTexts.Add(msg.Text);
            var author = FormatAuthor(msg, names, agentNames);
            var marker = msg.Id == trigger.Id ? " [TRIGGER]" : "";
            sb.Append("- ").Append(author).Append(marker).Append(": ")
              .AppendLine(TruncateSingleLine(msg.Text, MaxMessageSnippetChars));
        }

        var questions = new Dictionary<string, DecisionQuestion>(StringComparer.Ordinal);
        if (includeOptionalTriage)
        {
            questions[ShouldRespondQuestionId] = new NoulQuestion(
                $"Should agent '{agent.DisplayName}' (@{agent.Id}) respond to the [TRIGGER] message in this shared room, or stay silent?",
                TrueDescription: "The message asks for help, addresses this agent's role/expertise, or expects an assistant reply and another agent has not already answered it.",
                FalseDescription: "People are talking to each other, sending casual chatter/acknowledgements, or another agent already handled the message.");
        }

        if (includeComplexity)
        {
            questions[TaskComplexityQuestionId] = new ChoiceQuestion(
                "How complex is the [TRIGGER] request for an AI assistant?",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["simple"] = "Greeting, short factual lookup, simple rewording, or quick single-step answer.",
                    ["moderate"] = "Standard multi-step explanation, moderate editing, or routine tool usage.",
                    ["complex"] = "Deep architectural design, multi-file debugging/refactoring, complex synthesis, or high-stakes reasoning.",
                });
        }

        var purpose = (includeOptionalTriage, includeComplexity) switch
        {
            (true, true) => "turn-triage-and-routing",
            (true, false) => "optional-turn-triage",
            _ => "model-routing",
        };

        return new DecisionRequest(sb.ToString(), questions, purpose, uncutTexts);
    }

    public static bool ShouldStayQuiet(DecisionResult result, double confidenceThreshold)
    {
        if (!result.Succeeded)
            return false;
        if (!result.Answers.TryGetValue(ShouldRespondQuestionId, out var answer))
            return false;
        if (answer.Noul is not { } prob || prob >= 0.5)
            return false;

        var quietProb = 1.0 - prob;
        return quietProb >= confidenceThreshold && answer.Confidence >= confidenceThreshold;
    }

    public static ComplexityAssessment InterpretComplexity(DecisionResult result, double confidenceThreshold)
    {
        if (!result.Succeeded)
            return new ComplexityAssessment(false, false, null);
        if (!result.Answers.TryGetValue(TaskComplexityQuestionId, out var answer))
            return new ComplexityAssessment(false, false, null);
        if (answer.Confidence < confidenceThreshold || string.IsNullOrWhiteSpace(answer.Choice))
            return new ComplexityAssessment(false, false, null);

        return answer.Choice.Trim().ToLowerInvariant() switch
        {
            "complex" => new ComplexityAssessment(true, true, ReasoningEffort.High),
            "moderate" => new ComplexityAssessment(true, false, ReasoningEffort.Medium),
            "simple" => new ComplexityAssessment(true, false, ReasoningEffort.Low),
            _ => new ComplexityAssessment(false, false, null),
        };
    }

    public static DecisionRequest BuildMemoryGateRequest(string transcriptText) =>
        new(
            transcriptText,
            new Dictionary<string, DecisionQuestion>(StringComparer.Ordinal)
            {
                [HasLastingFactsQuestionId] = new NoulQuestion(
                    "Does this conversation excerpt contain lasting personal facts, preferences, decisions, or ongoing projects worth remembering long-term?",
                    TrueDescription: "Contains durable preferences, personal/team facts, decisions, commitments, or recurring context.",
                    FalseDescription: "Transient small talk, one-off troubleshooting noise, or nothing worth saving to long-term memory."),
            },
            "memory-learning-gate");

    public static bool ShouldSkipMemoryLearning(DecisionResult result, double confidenceThreshold)
    {
        if (!result.Succeeded)
            return false;
        if (!result.Answers.TryGetValue(HasLastingFactsQuestionId, out var answer))
            return false;
        if (answer.Noul is not { } prob || prob >= 0.5)
            return false;

        var noFactsProb = 1.0 - prob;
        return noFactsProb >= confidenceThreshold && answer.Confidence >= confidenceThreshold;
    }

    public static DecisionRequest BuildSkillReviewGateRequest(string transcriptText) =>
        new(
            transcriptText,
            new Dictionary<string, DecisionQuestion>(StringComparer.Ordinal)
            {
                [WorthSkillReviewQuestionId] = new NoulQuestion(
                    "Does this conversation excerpt contain reusable procedures, workflows, tool lessons, or user corrections worth creating or updating a skill for?",
                    TrueDescription: "Shows a repeatable multi-step workflow, tool/environment gotcha, or explicit user correction of an agent procedure.",
                    FalseDescription: "Routine Q&A or one-off conversation with no reusable procedural knowledge."),
            },
            "skill-review-gate");

    public static bool ShouldSkipSkillReview(DecisionResult result, double confidenceThreshold)
    {
        if (!result.Succeeded)
            return false;
        if (!result.Answers.TryGetValue(WorthSkillReviewQuestionId, out var answer))
            return false;
        if (answer.Noul is not { } prob || prob >= 0.5)
            return false;

        var skipProb = 1.0 - prob;
        return skipProb >= confidenceThreshold && answer.Confidence >= confidenceThreshold;
    }

    private static string FormatAuthor(
        MessageRecord msg,
        IReadOnlyDictionary<PersonId, string> names,
        IReadOnlyDictionary<string, string> agentNames) => msg.AuthorKind switch
    {
        AuthorKind.Person => Guid.TryParse(msg.AuthorId, out var pid) && names.TryGetValue(new PersonId(pid), out var pName) ? pName : "Person",
        AuthorKind.Agent => agentNames.TryGetValue(msg.AuthorId, out var aName) ? $"@{aName}" : $"@{msg.AuthorId}",
        _ => msg.AuthorKind.ToString(),
    };

    private static string TruncateSingleLine(string text, int maxChars)
    {
        var single = text.ReplaceLineEndings(" ").Trim();
        return single.Length <= maxChars ? single : single[..maxChars] + "…";
    }
}
