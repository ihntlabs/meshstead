using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record TagRuleInput(string Tag, List<Guid> VisibleOnlyTo);

public static class PutTagRulesEndpoint
{
    public const int MaxTagLength = 64;
    public const string RulesTitle = "Each rule needs a tag (up to 64 characters) and a list of people.";

    /// <summary>
    /// 400 for a rule with no tag, a tag over <see cref="MaxTagLength"/> characters once trimmed, or no list of people. It reads only
    /// the body, and is declared before <see cref="LoadAsync"/> on purpose (Wolverine runs a class's before-methods in declaration
    /// order): a bad body is refused before the org is read, as it always was (plan 2026-11-16, Task 1.3's exception to template
    /// note 18; pinned by <c>AdminCallerTests.the_tag_rules_check_the_body_before_reading_the_org</c>).
    /// </summary>
    public static ProblemDetails Validate(List<TagRuleInput> rules) =>
        rules.Any(r => string.IsNullOrWhiteSpace(r.Tag) || r.Tag.Trim().Length > MaxTagLength || r.VisibleOnlyTo is null)
            ? Refusals.BadRequest(RulesTitle)
            : WolverineContinue.NoProblems;

    /// <summary>
    /// The caller's org, whose rules these are (the caller is the caller middleware's, <c>[NotBody] Person caller</c>). It always
    /// exists for a signed-in caller; were it gone, the request fails (a 500), as it always has.
    /// </summary>
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    /// <summary>
    /// Replaces the org's tag rules, stored in the endpoint's one commit (<see cref="Storage.Store{T}"/>). Tags are stored lowercase;
    /// duplicate tags merge their lists. 204.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/org/tag-rules"), EmptyResponse]
    public static Store<Organization> Put(List<TagRuleInput> rules, [NotBody] Organization org)
    {
        org.TagRules = rules
            .GroupBy(r => r.Tag.Trim().ToLowerInvariant())
            .Select(g => new TagRuleDoc { Tag = g.Key, VisibleOnlyTo = g.SelectMany(r => r.VisibleOnlyTo).Distinct().ToList() })
            .ToList();
        return Storage.Store(org);
    }
}
