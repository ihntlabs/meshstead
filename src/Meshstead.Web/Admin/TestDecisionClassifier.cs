using System.Diagnostics;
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

namespace Meshstead.Web.Admin;

public sealed record TestDecisionClassifierRequest(
    string Kind,
    string? Provider,
    string? Url,
    string? ApiKey,
    string? Model,
    int? TimeoutMs)
{
    public override string ToString() =>
        $"{nameof(TestDecisionClassifierRequest)} {{ Kind = {Kind}, Provider = {Provider}, Url = {Url}, Model = {Model}, TimeoutMs = {TimeoutMs} }}";
}

public sealed record DecisionClassifierTestView(
    bool Ok,
    int? StatusCode,
    long LatencyMs,
    string? Model,
    double? SampleProbability,
    double? SampleConfidence,
    string? Error);

public static class TestDecisionClassifierEndpoint
{
    private static readonly DecisionRequest ProbeRequest = new(
        "The build failed with exit code 1.",
        new Dictionary<string, DecisionQuestion>(StringComparer.Ordinal)
        {
            ["is_failure"] = new NoulQuestion("Is this message reporting a failure?"),
        },
        "admin-test");

    public static Task<DecisionClassifierSetting?> LoadAsync(
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.LoadAsync<DecisionClassifierSetting>(caller.OrgId, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        TestDecisionClassifierRequest? req,
        [NotBody] DecisionClassifierSetting? existing,
        IHostResolver resolver,
        GuardFloor floor,
        CancellationToken ct)
    {
        if (req is null)
            return Refusals.BadRequest("Decision classifier test payload is required.");

        if (!DecisionClassifierSetting.IsValidKind(req.Kind))
            return Refusals.BadRequest(PutDecisionClassifierEndpoint.KindRefused);

        var model = PutDecisionClassifierEndpoint.TrimOrNull(req.Model);
        if (model is not null && !PutDecisionClassifierEndpoint.ValidModel(model))
            return Refusals.BadRequest(PutDecisionClassifierEndpoint.BadModel);

        if (req.TimeoutMs is { } t && (t < DecisionClassifierSetting.MinTimeoutMs || t > DecisionClassifierSetting.MaxTimeoutMs))
            return Refusals.BadRequest(PutDecisionClassifierEndpoint.BadTimeout);

        if (req.Kind != DecisionClassifierSetting.GeminiProvider)
        {
            var customUrl = PutDecisionClassifierEndpoint.TrimOrNull(req.Url);
            if (customUrl is not null)
            {
                if (!PutDecisionClassifierEndpoint.ValidServerAddress(customUrl))
                    return Refusals.BadRequest(PutDecisionClassifierEndpoint.BadAddress);
                var (_, urlErr) = await AdminUrlGuard.ValidateCustomUrlAsync(customUrl, resolver, floor, allowQuery: false, ct);
                if (urlErr is not null)
                    return Refusals.BadRequest(urlErr);
            }

            var supplied = PutDecisionClassifierEndpoint.TrimOrNull(req.ApiKey);
            if (supplied is null && PutDecisionClassifierEndpoint.HasKeyForKind(existing, req.Kind))
            {
                var oldUrl = ProviderPresets.NormalizeUrlForCompare(existing!.Url ?? DecisionClassifierSetting.DefaultBaseUrlFor(req.Kind));
                var newUrl = ProviderPresets.NormalizeUrlForCompare(customUrl ?? DecisionClassifierSetting.DefaultBaseUrlFor(req.Kind));
                if (!string.Equals(oldUrl, newUrl, StringComparison.Ordinal))
                    return Refusals.BadRequest(PutDecisionClassifierEndpoint.StoredKeyUrlMismatch);
            }

            if (PutDecisionClassifierEndpoint.ValidateOptionalKey(supplied) is { } keyErr)
                return keyErr;
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/decision-classifier/test")]
    public static async Task<DecisionClassifierTestView> Post(
        TestDecisionClassifierRequest req,
        [NotBody] DecisionClassifierSetting? existing,
        IEnumerable<IDecisionProvider> providers,
        IDecisionProviderResolver providerResolver,
        IDecisionTransport transport,
        ISecretProtector protector,
        TimeProvider clock,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (access, resolveError) = await ResolveAccessAsync(req, existing, providerResolver, protector, ct);
        if (access is null)
        {
            sw.Stop();
            return new DecisionClassifierTestView(false, null, sw.ElapsedMilliseconds, null, null, null, resolveError);
        }

        var provider = providers.FirstOrDefault(p => p.Handles(req.Kind));
        if (provider is null)
        {
            sw.Stop();
            return new DecisionClassifierTestView(false, null, sw.ElapsedMilliseconds, null, null, null, "No provider adapter handles this decision classifier kind.");
        }

        using var stalled = new CancellationTokenSource(TimeSpan.FromMilliseconds(access.TimeoutMs), clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, stalled.Token);
        try
        {
            var result = await provider.EvaluateAsync(ProbeRequest, access, transport.Create(), either.Token);
            sw.Stop();
            if (result.Succeeded && result.Answers.TryGetValue("is_failure", out var sample))
            {
                return new DecisionClassifierTestView(
                    true,
                    200,
                    sw.ElapsedMilliseconds,
                    result.Model ?? access.Model,
                    sample.Noul,
                    sample.Confidence,
                    null);
            }

            return new DecisionClassifierTestView(
                false,
                result.StatusCode,
                sw.ElapsedMilliseconds,
                result.Model ?? access.Model,
                null,
                null,
                FormatError(result.Fault ?? DecisionFault.InvalidResponse, result.Diagnostic, access.ApiKey));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stalled.IsCancellationRequested)
        {
            sw.Stop();
            return new DecisionClassifierTestView(false, null, sw.ElapsedMilliseconds, access.Model, null, null, $"Decision classifier timed out after {access.TimeoutMs} ms.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            sw.Stop();
            return new DecisionClassifierTestView(false, null, sw.ElapsedMilliseconds, access.Model, null, null, $"Could not reach the decision classifier ({e.GetType().Name}).");
        }
    }

    private static async Task<(DecisionAccess? Access, string? Error)> ResolveAccessAsync(
        TestDecisionClassifierRequest req,
        DecisionClassifierSetting? existing,
        IDecisionProviderResolver providerResolver,
        ISecretProtector protector,
        CancellationToken ct)
    {
        var model = PutDecisionClassifierEndpoint.TrimOrNull(req.Model) ?? DecisionClassifierSetting.DefaultModelFor(req.Kind);
        var timeoutMs = req.TimeoutMs ?? DecisionClassifierSetting.DefaultTimeoutMs;

        if (req.Kind == DecisionClassifierSetting.GeminiProvider)
        {
            var name = PutDecisionClassifierEndpoint.TrimOrNull(req.Provider);
            if (name is null)
                return (null, "Select a configured Google Gemini provider.");
            var resolved = await providerResolver.ResolveGeminiProviderAsync(name, ct);
            if (!resolved.Found)
                return (null, $"Provider '{name}' was not found.");
            if (!resolved.SupportedKind)
                return (null, $"Provider '{name}' must be a Google Gemini provider.");
            if (resolved.KeyUnreadable)
                return (null, ProviderDirectory.UnreadableKey(name));
            if (string.IsNullOrEmpty(resolved.ApiKey))
                return (null, $"Provider '{name}' does not have an API key configured.");

            var baseUrl = string.IsNullOrWhiteSpace(resolved.BaseUrl)
                ? DecisionClassifierSetting.DefaultGeminiBaseUrl
                : resolved.BaseUrl;
            return (new DecisionAccess(req.Kind, baseUrl, resolved.ApiKey, model, timeoutMs), null);
        }

        var url = PutDecisionClassifierEndpoint.TrimOrNull(req.Url) ?? DecisionClassifierSetting.DefaultBaseUrlFor(req.Kind);
        var supplied = PutDecisionClassifierEndpoint.TrimOrNull(req.ApiKey);
        if (supplied is not null)
            return (new DecisionAccess(req.Kind, url, supplied, model, timeoutMs), null);

        if (PutDecisionClassifierEndpoint.HasKeyForKind(existing, req.Kind))
        {
            if (protector.TryUnprotect(existing!.ProtectedKey!, out var storedKey) && !string.IsNullOrEmpty(storedKey))
                return (new DecisionAccess(req.Kind, url, storedKey, model, timeoutMs), null);
            return (null, "The stored API key could not be decrypted. Enter it again.");
        }

        return (null, PutDecisionClassifierEndpoint.NoKey);
    }

    private static string FormatError(DecisionFault fault, string? diagnostic, string? apiKey)
    {
        var prefix = fault switch
        {
            DecisionFault.KeyRefused => "Authentication failed (key refused).",
            DecisionFault.Limit => "Rate or quota limit reached.",
            DecisionFault.BadRequest => "Provider rejected the request.",
            DecisionFault.Timeout => "Decision classifier timed out.",
            DecisionFault.Down => "Could not reach the decision classifier service.",
            _ => "Invalid response from decision classifier service.",
        };
        if (string.IsNullOrWhiteSpace(diagnostic))
            return prefix;

        var safe = diagnostic.Trim();
        if (!string.IsNullOrEmpty(apiKey) && apiKey.Length >= SecretForms.MinLength)
            safe = safe.Replace(apiKey, "[redacted]", StringComparison.Ordinal);

        return $"{prefix} {safe}";
    }
}
