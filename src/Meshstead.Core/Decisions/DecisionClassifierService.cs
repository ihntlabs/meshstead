using Marten;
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
    ILogger<DecisionClassifierService> logger) : IDecisionClassifier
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
            setting.GateBackgroundLearners);
    }

    public async Task<DecisionResult> ClassifyAsync(Guid orgId, DecisionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        DecisionClassifierSetting? setting;
        await using (var q = store.QuerySession())
            setting = await q.LoadAsync<DecisionClassifierSetting>(orgId, ct);

        if (setting is null || !DecisionClassifierSetting.IsValidKind(setting.Kind))
            return DecisionResult.NotConfigured();

        var scrubbed = await DecisionInputScrubber.ScrubAsync(request.Input, request.UncutTexts, secrets, ct);
        if (scrubbed is null)
        {
            logger.LogInformation("Decision classifier skipped for org {OrgId} ({Purpose}): input was empty or contained held secrets.", orgId, request.Purpose);
            return DecisionResult.Failed(DecisionFault.ScrubbedSecret, diagnostic: "Input could not be scrubbed safely.");
        }

        var access = await ResolveAccessAsync(setting, ct);
        if (access is null)
            return DecisionResult.Failed(DecisionFault.KeyRefused, diagnostic: "Decision classifier credentials are unavailable.");

        var provider = providers.FirstOrDefault(p => p.Handles(setting.Kind));
        if (provider is null)
            return DecisionResult.Failed(DecisionFault.BadRequest, diagnostic: $"No decision provider handles '{setting.Kind}'.");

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
            return DecisionResult.Failed(DecisionFault.Timeout, diagnostic: "Decision classifier timed out.", provider: setting.Kind, model: access.Model);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning("Decision classifier call failed for org {OrgId} ({Purpose}): {Error}", orgId, request.Purpose, e.GetType().Name);
            return DecisionResult.Failed(DecisionFault.Down, diagnostic: e.GetType().Name, provider: setting.Kind, model: access.Model);
        }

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
}
