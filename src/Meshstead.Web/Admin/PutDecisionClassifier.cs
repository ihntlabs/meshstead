using Marten;
using Meshstead.Decisions;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record PutDecisionClassifier(
    string Kind,
    string? Provider,
    string? Url,
    string? ApiKey,
    string? Model,
    int? TimeoutMs,
    double? ConfidenceThreshold,
    bool TriageOptionalTurns = true,
    bool RouteModelComplexity = true,
    bool GateBackgroundLearners = true,
    bool ClearKey = false,
    bool AutoAdjustReasoningEffort = true)
{
    /// <summary>Leaves the key out, so the record never prints it.</summary>
    public override string ToString() =>
        $"{nameof(PutDecisionClassifier)} {{ Kind = {Kind}, Provider = {Provider}, Url = {Url}, Model = {Model}, TimeoutMs = {TimeoutMs}, ConfidenceThreshold = {ConfidenceThreshold}, TriageOptionalTurns = {TriageOptionalTurns}, RouteModelComplexity = {RouteModelComplexity}, GateBackgroundLearners = {GateBackgroundLearners}, AutoAdjustReasoningEffort = {AutoAdjustReasoningEffort}, ClearKey = {ClearKey} }}";
}

public static class PutDecisionClassifierEndpoint
{
    public const string KindRefused = "Choose off, Gemini provider reuse, Google Gemini Decisions API, or TypeSafe AI Jev.";
    public const string NoKey = "An API key is required for this decision classifier.";
    public static readonly string ShortKey = $"A key must be at least {SecretForms.MinLength} characters.";
    public const string KeyCharacters = "A key holds only letters, digits and symbols, with no spaces.";
    public const string BadAddress = "A custom decision classifier URL must be a full http or https address, with no name, password, query or fragment.";
    public const string StoredKeyUrlMismatch = "Cannot reuse a stored decision classifier API key when the endpoint URL has changed. Re-enter the API key.";
    public const string BadModel = "Model must be 128 characters or fewer, contain no spaces or control characters, and cannot contain '/', '?', '#', or '..'.";
    public static readonly string BadTimeout = $"Timeout must be between {DecisionClassifierSetting.MinTimeoutMs} and {DecisionClassifierSetting.MaxTimeoutMs} ms.";
    public static readonly string BadConfidence = $"Confidence threshold must be between {DecisionClassifierSetting.MinConfidenceThreshold:0.00} and {DecisionClassifierSetting.MaxConfidenceThreshold:0.00}.";

    public static Task<DecisionClassifierSetting?> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.LoadAsync<DecisionClassifierSetting>(caller.OrgId, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        PutDecisionClassifier? cmd,
        [NotBody] DecisionClassifierSetting? existing,
        ProviderDirectory providers,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (cmd is null)
            return Refusals.BadRequest("Decision classifier settings payload is required.");

        if (cmd.Kind == DecisionClassifierSetting.Off)
            return WolverineContinue.NoProblems;

        if (!DecisionClassifierSetting.IsValidKind(cmd.Kind))
            return Refusals.BadRequest(KindRefused);

        var model = TrimOrNull(cmd.Model);
        if (model is not null && !ValidModel(model))
            return Refusals.BadRequest(BadModel);

        if (cmd.TimeoutMs is { } t && (t < DecisionClassifierSetting.MinTimeoutMs || t > DecisionClassifierSetting.MaxTimeoutMs))
            return Refusals.BadRequest(BadTimeout);

        if (cmd.ConfidenceThreshold is { } c && (!double.IsFinite(c) || c < DecisionClassifierSetting.MinConfidenceThreshold || c > DecisionClassifierSetting.MaxConfidenceThreshold))
            return Refusals.BadRequest(BadConfidence);

        if (cmd.Kind == DecisionClassifierSetting.GeminiProvider)
        {
            var providerName = TrimOrNull(cmd.Provider);
            if (providerName is null)
                return Refusals.BadRequest("Select a configured Google Gemini provider.");
            var resolved = await providers.FindAsync(providerName, ct);
            if (resolved is null)
                return Refusals.BadRequest($"Provider '{providerName}' was not found.");
            if (!string.Equals(resolved.Kind, ProviderKinds.Gemini, StringComparison.Ordinal))
                return Refusals.BadRequest($"Provider '{providerName}' must be a Google Gemini provider.");
            if (!resolved.KeySet || string.IsNullOrEmpty(resolved.ApiKey))
                return Refusals.BadRequest($"Provider '{providerName}' does not have an API key configured.");
            if (resolved.KeyUnreadable)
                return Refusals.BadRequest(ProviderDirectory.UnreadableKey(providerName));
            return WolverineContinue.NoProblems;
        }

        var customUrl = TrimOrNull(cmd.Url);
        if (customUrl is not null)
        {
            if (!ValidServerAddress(customUrl))
                return Refusals.BadRequest(BadAddress);
            var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(customUrl, resolver, floor, allowQuery: false, ct);
            if (urlErr is not null)
                return Refusals.BadRequest(urlErr);
        }

        var key = TrimOrNull(cmd.ApiKey);
        if (key is null && !cmd.ClearKey && HasKeyForKind(existing, cmd.Kind))
        {
            var oldUrl = ProviderPresets.NormalizeUrlForCompare(existing!.Url ?? DecisionClassifierSetting.DefaultBaseUrlFor(cmd.Kind));
            var newUrl = ProviderPresets.NormalizeUrlForCompare(customUrl ?? DecisionClassifierSetting.DefaultBaseUrlFor(cmd.Kind));
            if (!string.Equals(oldUrl, newUrl, StringComparison.Ordinal))
                return Refusals.BadRequest(StoredKeyUrlMismatch);
        }

        if (key is null && (cmd.ClearKey || !HasKeyForKind(existing, cmd.Kind)))
            return Refusals.BadRequest(NoKey);

        return ValidateOptionalKey(key) ?? WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/decision-classifier"), EmptyResponse]
    public static IStorageAction<DecisionClassifierSetting> Put(
        PutDecisionClassifier cmd,
        [NotBody] DecisionClassifierSetting? existing,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock)
    {
        if (cmd.Kind == DecisionClassifierSetting.Off)
            return existing is null ? Storage.Nothing<DecisionClassifierSetting>() : Storage.Delete(existing);

        var setting = existing ?? new DecisionClassifierSetting { Id = caller.OrgId };
        var previousKind = existing?.Kind;

        setting.Kind = cmd.Kind;
        setting.ProviderName = cmd.Kind == DecisionClassifierSetting.GeminiProvider ? TrimOrNull(cmd.Provider) : null;
        setting.Url = cmd.Kind == DecisionClassifierSetting.GeminiProvider ? null : TrimOrNull(cmd.Url);
        setting.Model = TrimOrNull(cmd.Model) ?? DecisionClassifierSetting.DefaultModelFor(cmd.Kind);
        setting.TimeoutMs = cmd.TimeoutMs ?? DecisionClassifierSetting.DefaultTimeoutMs;
        setting.ConfidenceThreshold = cmd.ConfidenceThreshold ?? DecisionClassifierSetting.DefaultConfidenceThreshold;
        setting.TriageOptionalTurns = cmd.TriageOptionalTurns;
        setting.RouteModelComplexity = cmd.RouteModelComplexity;
        setting.GateBackgroundLearners = cmd.GateBackgroundLearners;
        setting.AutoAdjustReasoningEffort = cmd.AutoAdjustReasoningEffort;

        if (cmd.Kind == DecisionClassifierSetting.GeminiProvider)
        {
            setting.ProtectedKey = null;
            setting.KeyLast4 = null;
        }
        else if (TrimOrNull(cmd.ApiKey) is { } key)
        {
            setting.ProtectedKey = protector.Protect(key);
            setting.KeyLast4 = ProviderDirectory.Last4(key);
        }
        else if (cmd.ClearKey || previousKind != cmd.Kind)
        {
            setting.ProtectedKey = null;
            setting.KeyLast4 = null;
        }

        setting.UpdatedAt = clock.GetUtcNow();
        setting.UpdatedBy = caller.Id;
        return Storage.Store(setting);
    }

    internal static bool ValidModel(string model) =>
        model.Length <= 128
        && model.All(c => c > ' ' && c < '\u007f')
        && !model.Contains('/')
        && !model.Contains('?')
        && !model.Contains('#')
        && !model.Contains("..", StringComparison.Ordinal);

    internal static bool ValidServerAddress(string? url) =>
        url is not null
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && url.IndexOfAny(['@', '?', '#']) < 0
        && string.IsNullOrEmpty(uri.UserInfo);

    internal static ProblemDetails? ValidateOptionalKey(string? key)
    {
        if (key is null)
            return null;
        if (key.Length < SecretForms.MinLength)
            return Refusals.BadRequest(ShortKey);
        if (!key.All(c => c is > ' ' and < '\u007f'))
            return Refusals.BadRequest(KeyCharacters);
        return null;
    }

    internal static bool HasKeyForKind(DecisionClassifierSetting? existing, string kind) =>
        existing is not null
        && string.Equals(existing.Kind, kind, StringComparison.Ordinal)
        && !string.IsNullOrEmpty(existing.ProtectedKey);

    internal static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
