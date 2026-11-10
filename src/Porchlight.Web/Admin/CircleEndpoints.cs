using System.Security.Claims;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Porchlight.Circles;
using Porchlight.Web.Auth;
using Wolverine.Http;

namespace Porchlight.Web.Admin;

public sealed record TagRuleInput(string Tag, List<Guid> VisibleOnlyTo);

public static class PutTagRulesEndpoint
{
    public const int MaxTagLength = 64;

    public static ProblemDetails Validate(List<TagRuleInput> rules)
    {
        if (rules.Any(r => string.IsNullOrWhiteSpace(r.Tag) || r.Tag.Trim().Length > MaxTagLength || r.VisibleOnlyTo is null))
            return new ProblemDetails { Status = 400, Title = "Each rule needs a tag (up to 64 characters) and a list of people." };
        return WolverineContinue.NoProblems;
    }

    /// <summary>Replaces the circle's tag rules. Tags are stored lowercase; duplicate tags merge their lists.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/circle/tag-rules"), EmptyResponse]
    public static async Task Put(List<TagRuleInput> rules, ClaimsPrincipal user, IDocumentSession session, CancellationToken ct)
    {
        var caller = await session.LoadCallerAsync(user, ct);
        var circle = await session.LoadAsync<Circle>(caller.CircleId, ct)
            ?? throw new InvalidOperationException("The caller's circle does not exist.");

        circle.TagRules = rules
            .GroupBy(r => r.Tag.Trim().ToLowerInvariant())
            .Select(g => new TagRuleDoc { Tag = g.Key, VisibleOnlyTo = g.SelectMany(r => r.VisibleOnlyTo).Distinct().ToList() })
            .ToList();
        session.Store(circle);
    }
}
