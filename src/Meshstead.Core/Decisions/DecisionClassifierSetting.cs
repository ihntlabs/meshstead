namespace Meshstead.Decisions;

/// <summary>
/// The org's opt-in System-One decision classifier configuration: one document per org, whose <see cref="Id"/>
/// is the org's id. No document means the classifier is off (zero-config default). Keys are stored encrypted
/// (<see cref="Meshstead.Secrets.ISecretProtector"/>) and never returned to any caller.
/// </summary>
public sealed class DecisionClassifierSetting
{
    /// <summary>Disabled state returned by admin read views.</summary>
    public const string Off = "off";

    /// <summary>Reuses a <c>gemini</c> provider configured on the Providers page.</summary>
    public const string GeminiProvider = "gemini-provider";

    /// <summary>Standalone Google Gemini Decisions API (<c>/v1beta/decisions</c>).</summary>
    public const string Gemini = "gemini";

    /// <summary>TypeSafe AI Jev System One API (<c>/v1/systemone</c>).</summary>
    public const string Jev = "jev";

    public const string DefaultGeminiBaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    public const string DefaultJevBaseUrl = "https://api.typesafe.ai/v1";

    public const string DefaultGeminiModel = "gemini-decision-2";
    public const string DefaultJevModel = "jev-latest";

    public const int DefaultTimeoutMs = 1500;
    public const int MinTimeoutMs = 250;
    public const int MaxTimeoutMs = 10_000;

    public const double DefaultConfidenceThreshold = 0.75;
    public const double MinConfidenceThreshold = 0.50;
    public const double MaxConfidenceThreshold = 0.99;

    public static bool IsValidKind(string? kind) =>
        kind is GeminiProvider or Gemini or Jev;

    public static string DefaultModelFor(string? kind) =>
        kind?.Trim().ToLowerInvariant() switch
        {
            Jev => DefaultJevModel,
            _ => DefaultGeminiModel,
        };

    public static string DefaultBaseUrlFor(string? kind) =>
        kind?.Trim().ToLowerInvariant() switch
        {
            Jev => DefaultJevBaseUrl,
            _ => DefaultGeminiBaseUrl,
        };

    /// <summary>The org's id.</summary>
    public Guid Id { get; set; }

    public string Kind { get; set; } = GeminiProvider;

    /// <summary>Name of the <c>ProviderDirectory</c> entry when <see cref="Kind"/> is <see cref="GeminiProvider"/>.</summary>
    public string? ProviderName { get; set; }

    /// <summary>Optional custom base URL when <see cref="Kind"/> is <see cref="Gemini"/> or <see cref="Jev"/>.</summary>
    public string? Url { get; set; }

    /// <summary>API key encrypted by <see cref="Meshstead.Secrets.ISecretProtector"/>; null when <see cref="Kind"/> is <see cref="GeminiProvider"/>.</summary>
    public string? ProtectedKey { get; set; }

    /// <summary>The key's last four characters, kept only for keys of 12 characters or more.</summary>
    public string? KeyLast4 { get; set; }

    public string Model { get; set; } = DefaultGeminiModel;

    public int TimeoutMs { get; set; } = DefaultTimeoutMs;

    public double ConfidenceThreshold { get; set; } = DefaultConfidenceThreshold;

    /// <summary>Triage shared-room <c>TurnMode.Optional</c> listening turns before invoking the full LLM.</summary>
    public bool TriageOptionalTurns { get; set; } = true;

    /// <summary>Classify upfront task complexity for model escalation in <c>ModelRoutingEvaluator</c>.</summary>
    public bool RouteModelComplexity { get; set; } = true;

    /// <summary>Auto-select reasoning effort (Low/Medium/High) via the System-One classifier when no explicit or default effort is set.</summary>
    public bool AutoAdjustReasoningEffort { get; set; } = true;

    /// <summary>Gate quiet-thread <c>MemoryLearner</c> and <c>SkillReviewer</c> no-op passes before invoking the full LLM.</summary>
    public bool GateBackgroundLearners { get; set; } = true;

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The person who last saved this setting.</summary>
    public Guid UpdatedBy { get; set; }

    /// <summary>Leaves the encrypted key out.</summary>
    public override string ToString() =>
        $"{nameof(DecisionClassifierSetting)} {{ Id = {Id}, Kind = {Kind}, ProviderName = {ProviderName}, Url = {Url}, Model = {Model}, TimeoutMs = {TimeoutMs}, ConfidenceThreshold = {ConfidenceThreshold}, TriageOptionalTurns = {TriageOptionalTurns}, RouteModelComplexity = {RouteModelComplexity}, AutoAdjustReasoningEffort = {AutoAdjustReasoningEffort}, GateBackgroundLearners = {GateBackgroundLearners}, KeyLast4 = {KeyLast4}, UpdatedAt = {UpdatedAt}, UpdatedBy = {UpdatedBy} }}";
}
