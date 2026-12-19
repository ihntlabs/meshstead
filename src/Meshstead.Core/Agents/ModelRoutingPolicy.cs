using System.Text.Json.Serialization;

namespace Meshstead.Agents;

/// <summary>
/// Verification-gated local-first model routing policy for an agent.
/// When enabled, turns start on the primary model (typically fast/local) and escalate to
/// <see cref="AgentDefinition.EscalationModel"/> only for the current turn when enabled triggers fire.
/// </summary>
public sealed record ModelRoutingPolicy
{
    public bool Enabled { get; init; }
    public bool EscalateOnHighEffort { get; init; } = true;
    public bool EscalateOnDoomLoop { get; init; } = true;
    public bool EscalateOnVerificationFailure { get; init; } = true;
    public bool EscalateOnContextOverflow { get; init; } = true;
    public bool EscalateOnComplexTask { get; init; } = true;

    public static readonly ModelRoutingPolicy Disabled = new();

    [JsonIgnore]
    public bool HasAnyTrigger => Enabled
        && (EscalateOnHighEffort || EscalateOnDoomLoop || EscalateOnVerificationFailure || EscalateOnContextOverflow || EscalateOnComplexTask);

    public bool Allows(FallbackReason reason) => Enabled && reason switch
    {
        FallbackReason.HighEffort => EscalateOnHighEffort,
        FallbackReason.DoomLoop => EscalateOnDoomLoop,
        FallbackReason.VerificationFailed => EscalateOnVerificationFailure,
        FallbackReason.ContextOverflow => EscalateOnContextOverflow,
        FallbackReason.ClassifiedComplex => EscalateOnComplexTask,
        _ => false,
    };

    public static ModelRoutingPolicy? Normalize(ModelRoutingPolicy? policy) =>
        policy is { Enabled: true } ? policy : null;
}
