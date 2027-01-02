using System.Collections.Concurrent;
using Marten;
using Meshstead.Rooms;

namespace Meshstead.Orgs;

public enum SpendCapScope
{
    OrgDaily,
    OrgMonthly,
    PersonMonthly,
}

public sealed record SpendCapVerdict(
    bool Allowed,
    SpendCapScope? Scope = null,
    string? UserMessage = null,
    string? ApiMessage = null,
    string? FailureReason = null)
{
    public static readonly SpendCapVerdict Permit = new(true);

    public bool Blocked => !Allowed;
}

public sealed record OrgHardCapStatus(
    bool Blocked,
    SpendCapScope? Scope = null,
    string? MemberNotice = null)
{
    public static readonly OrgHardCapStatus Clear = new(false);
}

public sealed record ProviderPricingHint(string? Kind, string? BaseUrl);

public interface IProviderPricingHints
{
    Task<ProviderPricingHint> GetProviderHintAsync(string provider, CancellationToken ct = default);

    /// <summary>Case-insensitive map of configured provider slug -> (Kind, BaseUrl) for accurate per-row historical pricing.</summary>
    Task<IReadOnlyDictionary<string, ProviderPricingHint>> GetProviderHintsAsync(CancellationToken ct = default);
}

public sealed class NullProviderPricingHints : IProviderPricingHints
{
    public static readonly NullProviderPricingHints Instance = new();
    private static readonly IReadOnlyDictionary<string, ProviderPricingHint> Empty =
        new Dictionary<string, ProviderPricingHint>(StringComparer.OrdinalIgnoreCase);

    public Task<ProviderPricingHint> GetProviderHintAsync(string provider, CancellationToken ct = default) =>
        Task.FromResult(new ProviderPricingHint(null, null));

    public Task<IReadOnlyDictionary<string, ProviderPricingHint>> GetProviderHintsAsync(CancellationToken ct = default) =>
        Task.FromResult(Empty);
}

public interface ISpendCapEnforcer
{
    Task<SpendCapVerdict> CheckAsync(
        Guid orgId,
        Guid? personId,
        string? provider,
        string? model,
        CancellationToken ct = default,
        string? providerKind = null,
        string? providerBaseUrl = null);

    /// <summary>
    /// Evaluates <paramref name="chain"/> starting at <paramref name="startIndex"/>:
    /// - If <paramref name="chain"/> is empty or <c>startIndex &lt; 0 || startIndex &gt;= chain.Count</c>: returns <c>(null, SpendCapVerdict.Permit)</c>.
    /// - Picks <c>firstCandidate</c> = first index <c>&gt;= startIndex</c> where <c>isSkipped?.Invoke(p, m) != true</c>
    ///   (falling back to <c>startIndex</c> if every entry is health-skipped, matching <c>ProviderChain.Pick</c>).
    /// - When caps are inactive (<c>NoSpendCapEnforcer</c> or <c>!config.IsHardCapActive</c>) or <c>chain[firstCandidate]</c> is allowed:
    ///   returns <c>(firstCandidate, SpendCapVerdict.Permit)</c>.
    /// - When <c>chain[firstCandidate]</c> is blocked by a spend cap (<c>primaryVerdict.Blocked == true</c>):
    ///   scans non-skipped entries in <c>startIndex .. chain.Count - 1</c> for the first <c>$0</c> free entry;
    ///   if found, returns <c>(freeIndex, SpendCapVerdict.Permit)</c>;
    ///   otherwise returns <c>(null, primaryVerdict)</c> where <c>primaryVerdict.Blocked == true</c> and
    ///   <c>UserMessage</c>/<c>ApiMessage</c>/<c>FailureReason</c> are all non-null.
    /// Callers MUST test <c>primaryVerdict.Blocked</c> before treating <c>AllowedEntry is null</c> as a cap refusal.
    /// </summary>
    Task<(int? AllowedEntry, SpendCapVerdict PrimaryVerdict)> FindFirstAllowedChainEntryAsync(
        Guid orgId,
        Guid? personId,
        IReadOnlyList<(string Provider, string Model)> chain,
        int startIndex = 0,
        Func<string, string, bool>? isSkipped = null,
        CancellationToken ct = default);

    /// <summary>
    /// Wall-1 safe check for GET /api/me/usage: returns ONLY whether an enforced org-level cap (daily or monthly)
    /// is currently pausing paid models. Callers map only <c>Blocked</c> and <c>MemberNotice</c> onto member DTOs.
    /// </summary>
    Task<OrgHardCapStatus> CheckOrgHardCapStatusAsync(Guid orgId, CancellationToken ct = default);

    /// <summary>
    /// In-memory 60-second per-org throttle for <c>CheckOrgSpendAlert</c> outbox publication from turn failures,
    /// preventing repeated blocked turns from running full org usage scans on every turn while still alerting promptly.
    /// </summary>
    bool ShouldPublishSpendAlert(Guid orgId);
}

public static class SpendCapMessages
{
    public const string ReasonPrefix = "spend_cap:";

    public const string OrgDailyTurn =
        "This organization's daily AI spend cap has been reached. Paid models are paused until 00:00 UTC tomorrow; free local models remain available.";

    public const string OrgMonthlyTurn =
        "This organization's monthly AI spend cap has been reached. Paid models are paused until the 1st of next month (UTC); free local models remain available.";

    // Safe in shared rooms, subagents, advisors, jobs, and board cards (does not name the person or leak dollar figures).
    public const string PersonMonthlyTurn =
        "The monthly per-member AI spend cap for this request has been reached. Paid models are paused until the 1st of next month (UTC); free local models remain available.";

    // Returned privately to the authenticated API / voice caller.
    public const string PersonMonthlyPrivate =
        "Your monthly AI spend cap has been reached. Paid models are paused until the 1st of next month (UTC); free local models remain available.";

    public const string OrgDailyMemberBanner =
        "Paid models are paused because the organization's daily spend cap has been reached (resets at 00:00 UTC tomorrow). Free local models remain available.";

    public const string OrgMonthlyMemberBanner =
        "Paid models are paused because the organization's monthly spend cap has been reached (resets on the 1st of next month, UTC). Free local models remain available.";

    public static string FailureReasonFor(SpendCapScope scope) => scope switch
    {
        SpendCapScope.OrgDaily => $"{ReasonPrefix}org_daily: {OrgDailyTurn}",
        SpendCapScope.OrgMonthly => $"{ReasonPrefix}org_monthly: {OrgMonthlyTurn}",
        _ => $"{ReasonPrefix}person_monthly: {PersonMonthlyTurn}",
    };

    public static SpendCapVerdict VerdictFor(SpendCapScope scope) => scope switch
    {
        SpendCapScope.OrgDaily => new(false, scope, OrgDailyTurn, OrgDailyTurn, FailureReasonFor(scope)),
        SpendCapScope.OrgMonthly => new(false, scope, OrgMonthlyTurn, OrgMonthlyTurn, FailureReasonFor(scope)),
        _ => new(false, scope, PersonMonthlyTurn, PersonMonthlyPrivate, FailureReasonFor(scope)),
    };

    public static bool IsSpendCapReason(string? reason) =>
        reason is not null && reason.StartsWith(ReasonPrefix, StringComparison.Ordinal);

    public static string StripPrefix(string reason)
    {
        if (!IsSpendCapReason(reason)) return reason;
        var colon = reason.IndexOf(": ", ReasonPrefix.Length, StringComparison.Ordinal);
        return colon >= 0 ? reason[(colon + 2)..] : reason;
    }
}

public static class SpendCapChain
{
    public static int? PickFirstCandidate(
        IReadOnlyList<(string Provider, string Model)> chain,
        int startIndex,
        Func<string, string, bool>? isSkipped)
    {
        if (chain.Count == 0 || startIndex < 0 || startIndex >= chain.Count)
            return null;
        for (var i = startIndex; i < chain.Count; i++)
        {
            if (isSkipped?.Invoke(chain[i].Provider, chain[i].Model) != true)
                return i;
        }
        return startIndex;
    }
}

public sealed class NoSpendCapEnforcer : ISpendCapEnforcer
{
    public static readonly NoSpendCapEnforcer Instance = new();

    public Task<SpendCapVerdict> CheckAsync(
        Guid orgId,
        Guid? personId,
        string? provider,
        string? model,
        CancellationToken ct = default,
        string? providerKind = null,
        string? providerBaseUrl = null) =>
        Task.FromResult(SpendCapVerdict.Permit);

    public Task<(int? AllowedEntry, SpendCapVerdict PrimaryVerdict)> FindFirstAllowedChainEntryAsync(
        Guid orgId,
        Guid? personId,
        IReadOnlyList<(string Provider, string Model)> chain,
        int startIndex = 0,
        Func<string, string, bool>? isSkipped = null,
        CancellationToken ct = default) =>
        Task.FromResult((SpendCapChain.PickFirstCandidate(chain, startIndex, isSkipped), SpendCapVerdict.Permit));

    public Task<OrgHardCapStatus> CheckOrgHardCapStatusAsync(Guid orgId, CancellationToken ct = default) =>
        Task.FromResult(OrgHardCapStatus.Clear);

    public bool ShouldPublishSpendAlert(Guid orgId) => false;
}

public sealed class MartenSpendCapEnforcer(
    IDocumentStore store,
    TimeProvider clock,
    IProviderPricingHints? pricingHints = null) : ISpendCapEnforcer
{
    private static readonly TimeSpan AlertCooldown = TimeSpan.FromSeconds(60);
    private readonly IProviderPricingHints _pricingHints = pricingHints ?? NullProviderPricingHints.Instance;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastAlertByOrg = new();

    public async Task<SpendCapVerdict> CheckAsync(
        Guid orgId,
        Guid? personId,
        string? provider,
        string? model,
        CancellationToken ct = default,
        string? providerKind = null,
        string? providerBaseUrl = null)
    {
        if (orgId == Guid.Empty)
            return SpendCapVerdict.Permit;

        await using var session = store.QuerySession();
        var config = await session.LoadAsync<CostGovernanceConfig>(orgId, ct);
        if (config is null || !config.IsHardCapActive)
            return SpendCapVerdict.Permit;

        var (callKind, callBaseUrl) = await ResolveCallHintsAsync(provider, providerKind, providerBaseUrl, _pricingHints, ct);

        if (ModelPricingCatalog.IsFreeCall(provider, model, config.Overrides, callKind, callBaseUrl))
            return SpendCapVerdict.Permit;

        return await EvaluateUsageVerdictAsync(session, orgId, personId, config, ct);
    }

    internal static async Task<(string? Kind, string? BaseUrl)> ResolveCallHintsAsync(
        string? provider,
        string? providerKind,
        string? providerBaseUrl,
        IProviderPricingHints pricingHints,
        CancellationToken ct)
    {
        var callKind = providerKind;
        var callBaseUrl = providerBaseUrl;
        if ((callKind is null || callBaseUrl is null) && !string.IsNullOrWhiteSpace(provider))
        {
            var hint = await pricingHints.GetProviderHintAsync(provider, ct);
            callKind ??= hint.Kind;
            callBaseUrl ??= hint.BaseUrl;
        }
        return (callKind, callBaseUrl);
    }

    public async Task<(int? AllowedEntry, SpendCapVerdict PrimaryVerdict)> FindFirstAllowedChainEntryAsync(
        Guid orgId,
        Guid? personId,
        IReadOnlyList<(string Provider, string Model)> chain,
        int startIndex = 0,
        Func<string, string, bool>? isSkipped = null,
        CancellationToken ct = default)
    {
        var firstCandidate = SpendCapChain.PickFirstCandidate(chain, startIndex, isSkipped);
        if (firstCandidate is null || orgId == Guid.Empty)
            return (firstCandidate, SpendCapVerdict.Permit);

        await using var session = store.QuerySession();
        var config = await session.LoadAsync<CostGovernanceConfig>(orgId, ct);
        if (config is null || !config.IsHardCapActive)
            return (firstCandidate, SpendCapVerdict.Permit);

        var hintsByProvider = await _pricingHints.GetProviderHintsAsync(ct);

        bool IsFree(int index)
        {
            var (p, m) = chain[index];
            hintsByProvider.TryGetValue(p ?? "", out var hint);
            return ModelPricingCatalog.IsFreeCall(p, m, config.Overrides, hint?.Kind, hint?.BaseUrl);
        }

        if (IsFree(firstCandidate.Value))
            return (firstCandidate, SpendCapVerdict.Permit);

        var primaryVerdict = await EvaluateUsageVerdictAsync(session, orgId, personId, config, hintsByProvider, ct);
        if (primaryVerdict.Allowed)
            return (firstCandidate, SpendCapVerdict.Permit);

        for (var i = startIndex; i < chain.Count; i++)
        {
            if (isSkipped?.Invoke(chain[i].Provider, chain[i].Model) == true)
                continue;
            if (IsFree(i))
                return (i, SpendCapVerdict.Permit);
        }

        return (null, primaryVerdict);
    }

    public async Task<OrgHardCapStatus> CheckOrgHardCapStatusAsync(Guid orgId, CancellationToken ct = default)
    {
        if (orgId == Guid.Empty)
            return OrgHardCapStatus.Clear;

        await using var session = store.QuerySession();
        var config = await session.LoadAsync<CostGovernanceConfig>(orgId, ct);
        if (config is null || !config.IsHardCapActive)
            return OrgHardCapStatus.Clear;

        var hasDaily = config.DailyOrgCapUsd is > 0m;
        var hasMonthly = config.MonthlyOrgCapUsd is > 0m;
        if (!hasDaily && !hasMonthly)
            return OrgHardCapStatus.Clear;

        var hintsByProvider = await _pricingHints.GetProviderHintsAsync(ct);
        var (todayOrgUsd, monthOrgUsd, _) = await LoadRoundedSpendAsync(
            session, orgId, null, config, hasOrgCap: true, hasPersonCap: false, hintsByProvider, ct);

        if (config.DailyOrgCapUsd is { } daily and > 0m && todayOrgUsd >= daily)
            return new OrgHardCapStatus(true, SpendCapScope.OrgDaily, SpendCapMessages.OrgDailyMemberBanner);
        if (config.MonthlyOrgCapUsd is { } monthly and > 0m && monthOrgUsd >= monthly)
            return new OrgHardCapStatus(true, SpendCapScope.OrgMonthly, SpendCapMessages.OrgMonthlyMemberBanner);

        return OrgHardCapStatus.Clear;
    }

    public bool ShouldPublishSpendAlert(Guid orgId)
    {
        var now = clock.GetUtcNow();
        while (true)
        {
            if (!_lastAlertByOrg.TryGetValue(orgId, out var last))
            {
                if (_lastAlertByOrg.TryAdd(orgId, now))
                    return true;
                continue;
            }
            if (now - last < AlertCooldown)
                return false;
            if (_lastAlertByOrg.TryUpdate(orgId, now, last))
                return true;
        }
    }

    private async Task<SpendCapVerdict> EvaluateUsageVerdictAsync(
        IQuerySession session,
        Guid orgId,
        Guid? personId,
        CostGovernanceConfig config,
        CancellationToken ct)
    {
        Guid? pid = personId is { } rawPid && rawPid != Guid.Empty ? rawPid : null;
        var hasOrgCap = config.DailyOrgCapUsd is > 0m || config.MonthlyOrgCapUsd is > 0m;
        var hasPersonCap = pid is not null && config.MonthlyPerPersonCapUsd is > 0m;
        if (!hasOrgCap && !hasPersonCap)
            return SpendCapVerdict.Permit;

        var hintsByProvider = await _pricingHints.GetProviderHintsAsync(ct);
        return await EvaluateUsageVerdictAsync(session, orgId, pid, config, hintsByProvider, ct);
    }

    private async Task<SpendCapVerdict> EvaluateUsageVerdictAsync(
        IQuerySession session,
        Guid orgId,
        Guid? personId,
        CostGovernanceConfig config,
        IReadOnlyDictionary<string, ProviderPricingHint> hintsByProvider,
        CancellationToken ct)
    {
        Guid? pid = personId is { } rawPid && rawPid != Guid.Empty ? rawPid : null;
        var hasOrgCap = config.DailyOrgCapUsd is > 0m || config.MonthlyOrgCapUsd is > 0m;
        var hasPersonCap = pid is not null && config.MonthlyPerPersonCapUsd is > 0m;
        if (!hasOrgCap && !hasPersonCap)
            return SpendCapVerdict.Permit;

        var (todayOrgUsd, monthOrgUsd, monthPersonUsd) = await LoadRoundedSpendAsync(
            session, orgId, pid, config, hasOrgCap, hasPersonCap, hintsByProvider, ct);

        if (config.DailyOrgCapUsd is { } daily and > 0m && todayOrgUsd >= daily)
            return SpendCapMessages.VerdictFor(SpendCapScope.OrgDaily);
        if (config.MonthlyOrgCapUsd is { } monthly and > 0m && monthOrgUsd >= monthly)
            return SpendCapMessages.VerdictFor(SpendCapScope.OrgMonthly);
        if (pid is not null && config.MonthlyPerPersonCapUsd is { } personCap and > 0m && monthPersonUsd >= personCap)
            return SpendCapMessages.VerdictFor(SpendCapScope.PersonMonthly);

        return SpendCapVerdict.Permit;
    }

    private async Task<(decimal TodayOrgUsd, decimal MonthOrgUsd, decimal MonthPersonUsd)> LoadRoundedSpendAsync(
        IQuerySession session,
        Guid orgId,
        Guid? pid,
        CostGovernanceConfig config,
        bool hasOrgCap,
        bool hasPersonCap,
        IReadOnlyDictionary<string, ProviderPricingHint> hintsByProvider,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var todayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var monthStart = new DateTimeOffset(new DateTime(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, DateTimeKind.Utc));
        var needMonth = config.MonthlyOrgCapUsd is > 0m || hasPersonCap;
        var since = needMonth ? monthStart : todayStart;

        var batch = session.CreateBatchQuery();
        Task<IReadOnlyList<ProviderCallRecord>> callsTask;
        Task<IReadOnlyList<BackgroundProviderCallRecord>> bgCallsTask;
        Task<IReadOnlyList<ProviderCallDailyRollup>> rollupsTask;

        if (hasOrgCap)
        {
            callsTask = batch.Query<ProviderCallRecord>()
                .Where(c => c.OrgId == orgId && c.At >= since)
                .ToList();
            bgCallsTask = batch.Query<BackgroundProviderCallRecord>()
                .Where(c => c.OrgId == orgId && c.At >= since)
                .ToList();
            rollupsTask = batch.Query<ProviderCallDailyRollup>()
                .Where(r => r.OrgId == orgId && r.DayStartUtc >= since)
                .ToList();
        }
        else
        {
            var targetPersonId = pid!.Value;
            callsTask = batch.Query<ProviderCallRecord>()
                .Where(c => c.OrgId == orgId && c.PersonId == targetPersonId && c.At >= monthStart)
                .ToList();
            bgCallsTask = batch.Query<BackgroundProviderCallRecord>()
                .Where(c => c.OrgId == orgId && c.PersonId == targetPersonId && c.At >= monthStart)
                .ToList();
            rollupsTask = batch.Query<ProviderCallDailyRollup>()
                .Where(r => r.OrgId == orgId && r.PersonId == targetPersonId && r.DayStartUtc >= monthStart)
                .ToList();
        }

        await batch.Execute(ct);

        var calls = await callsTask;
        var bgCalls = await bgCallsTask;
        var rollups = await rollupsTask;

        decimal rawTodayOrg = 0m;
        decimal rawMonthOrg = 0m;
        decimal rawMonthPerson = 0m;

        void Accumulate(string? provider, string? model, long input, long cached, long output, DateTimeOffset at, Guid? rowPersonId)
        {
            hintsByProvider.TryGetValue(provider ?? "", out var rowHint);
            var (rate, _) = ModelPricingCatalog.Resolve(provider, model, config.Overrides, rowHint?.Kind, rowHint?.BaseUrl);
            var usd = ModelPricingCatalog.EstimateUsd(input, cached, output, rate);
            if (usd == 0m) return;

            if (at >= todayStart) rawTodayOrg += usd;
            if (at >= monthStart)
            {
                rawMonthOrg += usd;
                if (pid is not null && rowPersonId == pid)
                    rawMonthPerson += usd;
            }
        }

        foreach (var c in calls)
            Accumulate(c.Provider, c.Model, c.InputTokens ?? 0L, c.CachedInputTokens ?? 0L, c.OutputTokens ?? 0L, c.At, c.PersonId);
        foreach (var b in bgCalls)
            Accumulate(b.Provider, b.Model, b.InputTokens ?? 0L, b.CachedInputTokens ?? 0L, b.OutputTokens ?? 0L, b.At, b.PersonId);
        foreach (var r in rollups)
            Accumulate(r.Provider, r.Model, r.InputTokens, r.CachedInputTokens, r.OutputTokens, r.DayStartUtc, r.PersonId);

        return (
            ModelPricingCatalog.RoundUsd(rawTodayOrg),
            ModelPricingCatalog.RoundUsd(rawMonthOrg),
            ModelPricingCatalog.RoundUsd(rawMonthPerson));
    }
}
