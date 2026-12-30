namespace Meshstead.Advisors;

/// <summary>
/// Cost, recursion, and context bounds enforced on read-only advisor consultations.
/// </summary>
public static class AdvisorLimits
{
    public const int MaxToolCallsPerTurn = 3;
    public const int MaxQuestionChars = 4_000;
    public const int MaxContextChars = 12_000;
    public const int MaxOutputTokens = 1_200;
    public const int TimeoutSeconds = 45;

    public const string PurposeTool = "tool";
    public const string PurposeInterjection = "interjection";
}

/// <summary>
/// Read-only consultation request sent to an agent's configured escalation/advisor model.
/// </summary>
/// <param name="OrgId">Organization owning the turn.</param>
/// <param name="ThreadId">Thread id for spend-cap and audit attribution.</param>
/// <param name="TurnId">Turn id for spend-cap and audit attribution.</param>
/// <param name="AgentId">Agent whose configured escalation/advisor model is consulted.</param>
/// <param name="Question">Focused question for the advisor.</param>
/// <param name="Context">Optional relevant snippet or harness summary.</param>
/// <param name="Purpose">Call origin: <c>"tool"</c> or <c>"interjection"</c>.</param>
/// <param name="PersonId">Person whose turn triggered the consultation, when known (null for unattributed calls).</param>
public sealed record AdvisorRequest(
    Guid OrgId,
    Guid ThreadId,
    Guid TurnId,
    string AgentId,
    string Question,
    string? Context,
    string Purpose,
    Guid? PersonId = null);

/// <summary>
/// Outcome of a read-only advisor consultation.
/// </summary>
public sealed record AdvisorResult(
    bool Succeeded,
    string? Guidance,
    string? Provider = null,
    string? Model = null,
    string? RefusalOrError = null,
    long LatencyMs = 0)
{
    public static AdvisorResult Ok(string guidance, string? provider = null, string? model = null, long latencyMs = 0) =>
        new(true, guidance, provider, model, null, latencyMs);

    public static AdvisorResult NotConfigured(string message) =>
        new(false, null, null, null, message, 0);

    public static AdvisorResult Failed(string error, string? provider = null, string? model = null, long latencyMs = 0) =>
        new(false, null, provider, model, error, latencyMs);
}

/// <summary>
/// Provider-agnostic seam for strictly read-only, toolless advisor consultations.
/// Implemented in <c>Meshstead.Agent</c> using the agent's <c>EscalationModel</c>.
/// </summary>
public interface IAdvisorService
{
    Task<AdvisorResult> AdviseAsync(AdvisorRequest request, CancellationToken ct = default);
}

/// <summary>
/// Fallback registered when no host advisor implementation is wired up.
/// </summary>
public sealed class NoAdvisorService : IAdvisorService
{
    public static readonly NoAdvisorService Instance = new();

    public Task<AdvisorResult> AdviseAsync(AdvisorRequest request, CancellationToken ct = default) =>
        Task.FromResult(AdvisorResult.NotConfigured("No escalation/advisor model is configured for this agent."));
}
