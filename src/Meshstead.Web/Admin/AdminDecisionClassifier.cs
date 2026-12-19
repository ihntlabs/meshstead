using Marten;
using Meshstead.Decisions;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's opt-in System-One decision classifier setting for an admin. Never returns the API key or its encrypted form.
/// </summary>
public sealed record DecisionClassifierView(
    string Kind,
    string? Provider,
    string? Url,
    string? Model,
    int TimeoutMs,
    double ConfidenceThreshold,
    bool TriageOptionalTurns,
    bool RouteModelComplexity,
    bool GateBackgroundLearners,
    bool KeySet,
    string? KeyLast4,
    DateTimeOffset? UpdatedAt,
    bool AutoAdjustReasoningEffort = true);

public static class AdminDecisionClassifierEndpoint
{
    public static Task<DecisionClassifierSetting?> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.LoadAsync<DecisionClassifierSetting>(caller.OrgId, ct);

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/decision-classifier")]
    public static DecisionClassifierView Get([NotBody] DecisionClassifierSetting? setting)
    {
        if (setting is null || !DecisionClassifierSetting.IsValidKind(setting.Kind))
        {
            return new DecisionClassifierView(
                DecisionClassifierSetting.Off,
                Provider: null,
                Url: null,
                Model: null,
                TimeoutMs: DecisionClassifierSetting.DefaultTimeoutMs,
                ConfidenceThreshold: DecisionClassifierSetting.DefaultConfidenceThreshold,
                TriageOptionalTurns: true,
                RouteModelComplexity: true,
                GateBackgroundLearners: true,
                KeySet: false,
                KeyLast4: null,
                UpdatedAt: null,
                AutoAdjustReasoningEffort: true);
        }

        return new DecisionClassifierView(
            setting.Kind,
            setting.ProviderName,
            setting.Url,
            setting.Model,
            setting.TimeoutMs,
            setting.ConfidenceThreshold,
            setting.TriageOptionalTurns,
            setting.RouteModelComplexity,
            setting.GateBackgroundLearners,
            !string.IsNullOrEmpty(setting.ProtectedKey),
            setting.KeyLast4,
            setting.UpdatedAt,
            setting.AutoAdjustReasoningEffort);
    }
}
