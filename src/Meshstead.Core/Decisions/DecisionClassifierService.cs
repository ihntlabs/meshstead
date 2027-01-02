using System.Diagnostics;
using System.Globalization;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Microsoft.Extensions.Logging;

namespace Meshstead.Decisions;

/// <summary>
/// Runtime <see cref="IDecisionClassifier"/> implementation backed by <see cref="DecisionClassifierSetting"/>,
/// fail-closed secret scrubbing (<see cref="DecisionInputScrubber"/>), and <see cref="IDecisionProvider"/> adapters.
/// Never throws on classification failures so callers always fail open.
/// </summary>
public sealed class DecisionClassifierService(
    IDocumentStore store,
    IEnumerable<IDecisionProvider> providers,
    IDecisionProviderResolver providerResolver,
    IDecisionTransport transport,
    ISecretProtector protector,
    IEnumerable<IKnownSecrets> secrets,
    TimeProvider clock,
    ILogger<DecisionClassifierService> logger,
    ISpendCapEnforcer? spendCaps = null) : IDecisionClassifier
{
    public async Task<DecisionClassifierPolicy?> GetPolicyAsync(Guid orgId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var setting = await q.LoadAsync<DecisionClassifierSetting>(orgId, ct);
        if (setting is null || !DecisionClassifierSetting.IsValidKind(setting.Kind))
            return null;

        return new DecisionClassifierPolicy(
            setting.Kind,
            string.IsNullOrWhiteSpace(setting.Model) ? DecisionClassifierSetting.DefaultModelFor(setting.Kind) : setting.Model,
            Math.Clamp(setting.TimeoutMs, DecisionClassifierSetting.MinTimeoutMs, DecisionClassifierSetting.MaxTimeoutMs),
            Math.Clamp(setting.ConfidenceThreshold, DecisionClassifierSetting.MinConfidenceThreshold, DecisionClassifierSetting.MaxConfidenceThreshold),
            setting.TriageOptionalTurns,
            setting.RouteModelComplexity,
            setting.GateBackgroundLearners,
            setting.AutoAdjustReasoningEffort);
    }

    public async Task<DecisionResult> ClassifyAsync(Guid orgId, DecisionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        DecisionClassifierSetting? setting;
        await using (var q = store.QuerySession())
            setting = await q.LoadAsync<DecisionClassifierSetting>(orgId, ct);

        if (setting is null || !DecisionClassifierSetting.IsValidKind(setting.Kind))
            return DecisionResult.NotConfigured();

        var providerLabel = setting.Kind == DecisionClassifierSetting.GeminiProvider
            ? setting.ProviderName ?? setting.Kind
            : setting.Kind;
        var modelLabel = string.IsNullOrWhiteSpace(setting.Model)
            ? DecisionClassifierSetting.DefaultModelFor(setting.Kind)
            : setting.Model;
        var sw = Stopwatch.StartNew();

        var scrubbed = await DecisionInputScrubber.ScrubAsync(request.Input, request.UncutTexts, secrets, ct);
        if (scrubbed is null)
        {
            var scrubbedResult = DecisionResult.Failed(DecisionFault.ScrubbedSecret, diagnostic: "Input could not be scrubbed safely.", latencyMs: sw.ElapsedMilliseconds, provider: providerLabel, model: modelLabel);
            await TryLogDecisionAsync(orgId, providerLabel, modelLabel, request.Purpose, scrubbedResult, sw.ElapsedMilliseconds);
            return scrubbedResult;
        }

        var access = await ResolveAccessAsync(setting, ct);
        if (access is null)
        {
            var refusedResult = DecisionResult.Failed(DecisionFault.KeyRefused, diagnostic: "Decision classifier credentials are unavailable.", latencyMs: sw.ElapsedMilliseconds, provider: providerLabel, model: modelLabel);
            await TryLogDecisionAsync(orgId, providerLabel, modelLabel, request.Purpose, refusedResult, sw.ElapsedMilliseconds);
            return refusedResult;
        }

        if (spendCaps is not null)
        {
            var capVerdict = await spendCaps.CheckAsync(
                orgId, null, providerLabel, access.Model, ct,
                providerKind: setting.Kind,
                providerBaseUrl: access.BaseUrl);
            if (capVerdict.Blocked)
            {
                var capResult = DecisionResult.Failed(
                    DecisionFault.Limit,
                    diagnostic: "Skipped: organization spend cap active.",
                    latencyMs: sw.ElapsedMilliseconds,
                    provider: providerLabel,
                    model: access.Model);
                await TryLogDecisionAsync(orgId, providerLabel, access.Model, request.Purpose, capResult, sw.ElapsedMilliseconds);
                return capResult;
            }
        }

        var provider = providers.FirstOrDefault(p => p.Handles(setting.Kind));
        if (provider is null)
        {
            var badReqResult = DecisionResult.Failed(DecisionFault.BadRequest, diagnostic: $"No decision provider handles '{setting.Kind}'.", latencyMs: sw.ElapsedMilliseconds, provider: providerLabel, model: access.Model);
            await TryLogDecisionAsync(orgId, providerLabel, access.Model, request.Purpose, badReqResult, sw.ElapsedMilliseconds);
            return badReqResult;
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(access.TimeoutMs), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        DecisionResult result;
        try
        {
            result = await provider.EvaluateAsync(request with { Input = scrubbed }, access, transport.Create(), linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            logger.LogWarning("Decision classifier timed out after {TimeoutMs}ms for org {OrgId} ({Purpose}).", access.TimeoutMs, orgId, request.Purpose);
            var timeoutResult = DecisionResult.Failed(DecisionFault.Timeout, diagnostic: "Decision classifier timed out.", latencyMs: sw.ElapsedMilliseconds, provider: providerLabel, model: access.Model);
            await TryLogDecisionAsync(orgId, providerLabel, access.Model, request.Purpose, timeoutResult, sw.ElapsedMilliseconds);
            return timeoutResult;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning("Decision classifier call failed for org {OrgId} ({Purpose}): {Error}", orgId, request.Purpose, e.GetType().Name);
            var downResult = DecisionResult.Failed(DecisionFault.Down, diagnostic: e.GetType().Name, latencyMs: sw.ElapsedMilliseconds, provider: providerLabel, model: access.Model);
            await TryLogDecisionAsync(orgId, providerLabel, access.Model, request.Purpose, downResult, sw.ElapsedMilliseconds);
            return downResult;
        }

        var latencyMs = result.LatencyMs > 0 ? result.LatencyMs : sw.ElapsedMilliseconds;
        await TryLogDecisionAsync(orgId, providerLabel, result.Model ?? access.Model, request.Purpose, result, latencyMs);

        if (result.Succeeded && result.InputTokens is > 0)
        {
            await TryRecordUsageAsync(orgId, setting, request.Purpose, result);
        }

        return result;
    }

    private async Task<DecisionAccess?> ResolveAccessAsync(DecisionClassifierSetting setting, CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(setting.Model)
            ? DecisionClassifierSetting.DefaultModelFor(setting.Kind)
            : setting.Model;
        var timeoutMs = Math.Clamp(setting.TimeoutMs, DecisionClassifierSetting.MinTimeoutMs, DecisionClassifierSetting.MaxTimeoutMs);

        if (setting.Kind == DecisionClassifierSetting.GeminiProvider)
        {
            if (string.IsNullOrWhiteSpace(setting.ProviderName))
                return null;
            var resolved = await providerResolver.ResolveGeminiProviderAsync(setting.ProviderName, ct);
            if (!resolved.Found || !resolved.SupportedKind || resolved.KeyUnreadable || string.IsNullOrEmpty(resolved.ApiKey))
                return null;

            var baseUrl = string.IsNullOrWhiteSpace(resolved.BaseUrl)
                ? DecisionClassifierSetting.DefaultGeminiBaseUrl
                : resolved.BaseUrl;
            return new DecisionAccess(setting.Kind, baseUrl, resolved.ApiKey, model, timeoutMs);
        }

        if (string.IsNullOrEmpty(setting.ProtectedKey)
            || !protector.TryUnprotect(setting.ProtectedKey, out var apiKey)
            || string.IsNullOrEmpty(apiKey))
        {
            return null;
        }

        var url = string.IsNullOrWhiteSpace(setting.Url)
            ? DecisionClassifierSetting.DefaultBaseUrlFor(setting.Kind)
            : setting.Url;
        return new DecisionAccess(setting.Kind, url, apiKey, model, timeoutMs);
    }

    private async Task TryRecordUsageAsync(Guid orgId, DecisionClassifierSetting setting, string purpose, DecisionResult result)
    {
        try
        {
            await using var session = store.LightweightSession();
            session.Store(new BackgroundProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                ThreadId = Guid.Empty,
                Agent = "system-one",
                Purpose = $"decision:{purpose}",
                Provider = setting.Kind == DecisionClassifierSetting.GeminiProvider
                    ? setting.ProviderName ?? setting.Kind
                    : setting.Kind,
                Model = result.Model ?? setting.Model,
                InputTokens = result.InputTokens,
                OutputTokens = 0,
                At = clock.GetUtcNow(),
            });
            await session.SaveChangesAsync();
        }
        catch (Exception e)
        {
            logger.LogDebug("Could not record decision classifier usage for org {OrgId}: {Error}", orgId, e.GetType().Name);
        }
    }

    internal static (string? Verdict, double? Confidence) SummarizeVerdict(DecisionResult result)
    {
        if (!result.Succeeded || result.Answers.Count == 0)
            return (null, null);

        var ordered = result.Answers.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        if (ordered.Count == 1)
        {
            var single = ordered[0].Value;
            return (FormatAnswer(single), single.Confidence);
        }

        var parts = ordered
            .Select(kv => FormatAnswer(kv.Value) is { } formatted ? $"{kv.Key}={formatted}" : null)
            .Where(p => p is not null)
            .Cast<string>()
            .ToList();
        var verdict = parts.Count > 0 ? string.Join("; ", parts) : null;
        var confidence = ordered.Min(kv => kv.Value.Confidence);
        return (verdict, confidence);
    }

    private static string? FormatAnswer(DecisionQuestionAnswer answer) =>
        answer.Choice is { Length: > 0 } choice
            ? choice
            : answer.Noul is { } noul
                ? (noul >= 0.5 ? $"yes ({noul.ToString("0.00", CultureInfo.InvariantCulture)})" : $"no ({noul.ToString("0.00", CultureInfo.InvariantCulture)})")
                : answer.Score is { } score
                    ? score.ToString("0.00", CultureInfo.InvariantCulture)
                    : null;

    private async Task TryLogDecisionAsync(Guid orgId, string provider, string model, string purpose, DecisionResult result, long latencyMs)
    {
        var (verdict, confidence) = SummarizeVerdict(result);
        logger.LogInformation(
            "Decision classifier {Purpose} for org {OrgId} via {Provider}/{Model}: succeeded={Succeeded}, fault={Fault}, verdict={Verdict}, confidence={Confidence}, latencyMs={LatencyMs}.",
            purpose, orgId, provider, model, result.Succeeded, result.Fault, verdict, confidence, latencyMs);

        try
        {
            await using var session = store.LightweightSession();
            // Prune rows beyond (MaxPerOrg - 1) before SaveChanges so the newly stored row keeps total <= MaxPerOrg.
            var staleIds = await session.Query<DecisionLogRecord>()
                .Where(r => r.OrgId == orgId)
                .OrderByDescending(r => r.At)
                .ThenByDescending(r => r.Id)
                .Skip(DecisionLogRecord.MaxPerOrg - 1)
                .Select(r => r.Id)
                .ToListAsync();
            foreach (var staleId in staleIds)
                session.Delete<DecisionLogRecord>(staleId);

            session.Store(new DecisionLogRecord
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                At = clock.GetUtcNow(),
                Purpose = purpose,
                Provider = provider,
                Model = model,
                Succeeded = result.Succeeded,
                Fault = result.Fault,
                Verdict = verdict,
                Confidence = confidence,
                LatencyMs = latencyMs,
            });
            await session.SaveChangesAsync();
        }
        catch (Exception e)
        {
            logger.LogDebug("Could not persist decision log record for org {OrgId}: {Error}", orgId, e.GetType().Name);
        }
    }
}
