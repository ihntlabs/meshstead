using System.Net;

namespace Meshstead.Decisions;

/// <summary>Base record for a single closed-set System-One classification question.</summary>
public abstract record DecisionQuestion(string Type, string Instructions);

/// <summary>Binary yes/no probability question (<c>noul</c>).</summary>
public sealed record NoulQuestion(
    string Instructions,
    string? TrueDescription = null,
    string? FalseDescription = null) : DecisionQuestion("noul", Instructions);

/// <summary>Single-select classification question across mutually exclusive criteria (<c>choice</c>).</summary>
public sealed record ChoiceQuestion(
    string Instructions,
    IReadOnlyDictionary<string, string> Criteria) : DecisionQuestion("choice", Instructions);

/// <summary>Ordered rubric scoring question (<c>score</c>).</summary>
public sealed record ScoreQuestion(
    string Instructions,
    IReadOnlyList<string> Criteria) : DecisionQuestion("score", Instructions);

/// <summary>Batch of System-One classification questions evaluated against one shared input.</summary>
public sealed record DecisionRequest(
    string Input,
    IReadOnlyDictionary<string, DecisionQuestion> Questions,
    string Purpose,
    IReadOnlyList<string>? UncutTexts = null);

/// <summary>Calibrated answer for one question in a <see cref="DecisionResult"/>.</summary>
public sealed record DecisionQuestionAnswer(
    string Type,
    double? Noul,
    string? Choice,
    double? Score,
    double Confidence,
    IReadOnlyDictionary<string, double>? Probabilities);

public enum DecisionFault
{
    NotConfigured,
    ScrubbedSecret,
    KeyRefused,
    Limit,
    Down,
    BadRequest,
    InvalidResponse,
    Timeout,
}

public sealed record DecisionResult(
    bool Succeeded,
    IReadOnlyDictionary<string, DecisionQuestionAnswer> Answers,
    DecisionFault? Fault = null,
    int? StatusCode = null,
    string? Diagnostic = null,
    long LatencyMs = 0,
    string? Provider = null,
    string? Model = null,
    long? InputTokens = null)
{
    private static readonly IReadOnlyDictionary<string, DecisionQuestionAnswer> EmptyAnswers =
        new Dictionary<string, DecisionQuestionAnswer>(StringComparer.Ordinal);

    public static DecisionResult Ok(
        IReadOnlyDictionary<string, DecisionQuestionAnswer> answers,
        long latencyMs = 0,
        string? provider = null,
        string? model = null,
        long? inputTokens = null) =>
        new(true, answers, Fault: null, StatusCode: 200, Diagnostic: null, LatencyMs: latencyMs, Provider: provider, Model: model, InputTokens: inputTokens);

    public static DecisionResult Failed(
        DecisionFault fault,
        int? statusCode = null,
        string? diagnostic = null,
        long latencyMs = 0,
        string? provider = null,
        string? model = null) =>
        new(false, EmptyAnswers, fault, statusCode, diagnostic, latencyMs, provider, model);

    public static DecisionResult NotConfigured() => Failed(DecisionFault.NotConfigured);
}

/// <summary>Effective decision classifier configuration for an org, safe to pass into turn/learner evaluators.</summary>
public sealed record DecisionClassifierPolicy(
    string Kind,
    string Model,
    int TimeoutMs,
    double ConfidenceThreshold,
    bool TriageOptionalTurns,
    bool RouteModelComplexity,
    bool GateBackgroundLearners,
    bool AutoAdjustReasoningEffort = true);

/// <summary>
/// Bounded per-org audit record for a single System-One decision classifier invocation (contains zero prompt content).
/// <see cref="Fault"/> stays typed as <see cref="DecisionFault"/>? (never a string) to satisfy admin answer hygiene guards.
/// </summary>
public sealed class DecisionLogRecord
{
    public const int MaxPerOrg = 200;

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public DateTimeOffset At { get; set; }
    public string Purpose { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public bool Succeeded { get; set; }
    public DecisionFault? Fault { get; set; }
    public string? Verdict { get; set; }
    public double? Confidence { get; set; }
    public long LatencyMs { get; set; }
}

/// <summary>Resolved credentials and endpoint for one System-One classification call.</summary>
public sealed record DecisionAccess(string Kind, string BaseUrl, string ApiKey, string Model, int TimeoutMs)
{
    /// <summary>Leaves the API key out so logs and debuggers never print it.</summary>
    public override string ToString() =>
        $"{nameof(DecisionAccess)} {{ Kind = {Kind}, BaseUrl = {BaseUrl}, Model = {Model}, TimeoutMs = {TimeoutMs} }}";
}

/// <summary>Gives <see cref="DecisionClassifierService"/> and the admin test route their HTTP invoker. Tests replace it.</summary>
public interface IDecisionTransport
{
    HttpMessageInvoker Create();
}

/// <summary>
/// Production transport for System-One decision calls: redirects disabled so auth headers never leak on 3xx,
/// no cookies, and no response draining past caps.
/// </summary>
public sealed class DecisionTransport : IDecisionTransport, IDisposable
{
    private readonly Lazy<SocketsHttpHandler> _handler = new(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PreAuthenticate = false,
        Credentials = null,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxResponseDrainSize = 0,
    });

    private readonly Lazy<HttpMessageInvoker> _invoker;

    public DecisionTransport()
    {
        _invoker = new(() => new HttpMessageInvoker(_handler.Value, disposeHandler: true));
    }

    public HttpMessageInvoker Create() => _invoker.Value;

    public void Dispose()
    {
        if (_invoker.IsValueCreated) _invoker.Value.Dispose();
        else if (_handler.IsValueCreated) _handler.Value.Dispose();
    }
}

public interface IDecisionProvider
{
    bool Handles(string kind);
    Task<DecisionResult> EvaluateAsync(DecisionRequest request, DecisionAccess access, HttpMessageInvoker http, CancellationToken ct);
}

public sealed record ResolvedDecisionProvider(string? BaseUrl, string? ApiKey, bool Found, bool SupportedKind, bool KeyUnreadable)
{
    /// <summary>Leaves the key out so logs and debuggers never print it.</summary>
    public override string ToString() =>
        $"{nameof(ResolvedDecisionProvider)} {{ BaseUrl = {BaseUrl}, Found = {Found}, SupportedKind = {SupportedKind}, KeyUnreadable = {KeyUnreadable} }}";
}

/// <summary>Resolves a named Gemini model provider from <c>ProviderDirectory</c> without coupling Core to Agent.</summary>
public interface IDecisionProviderResolver
{
    Task<ResolvedDecisionProvider> ResolveGeminiProviderAsync(string providerName, CancellationToken ct);
}

public sealed class NoDecisionProviderResolver : IDecisionProviderResolver
{
    public Task<ResolvedDecisionProvider> ResolveGeminiProviderAsync(string providerName, CancellationToken ct) =>
        Task.FromResult(new ResolvedDecisionProvider(null, null, Found: false, SupportedKind: false, KeyUnreadable: false));
}

/// <summary>
/// Opt-in System-One classification seam (Gemini Decisions API / TypeSafe AI Jev).
/// Callers must always treat failures or missing configuration as fail-open.
/// </summary>
public interface IDecisionClassifier
{
    Task<DecisionClassifierPolicy?> GetPolicyAsync(Guid orgId, CancellationToken ct);
    Task<DecisionResult> ClassifyAsync(Guid orgId, DecisionRequest request, CancellationToken ct);
}

public sealed class NoDecisionClassifier : IDecisionClassifier
{
    public Task<DecisionClassifierPolicy?> GetPolicyAsync(Guid orgId, CancellationToken ct) =>
        Task.FromResult<DecisionClassifierPolicy?>(null);

    public Task<DecisionResult> ClassifyAsync(Guid orgId, DecisionRequest request, CancellationToken ct) =>
        Task.FromResult(DecisionResult.NotConfigured());
}
