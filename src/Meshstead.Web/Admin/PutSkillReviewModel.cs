using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record SkillReviewModelRequest(string? Provider, string? Model);

public sealed record SkillReviewModelView(ProviderChoice? SkillReviewModel);

public static class PutSkillReviewModelEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static async Task<ProblemDetails> ValidateAsync(
        SkillReviewModelRequest? cmd,
        [NotBody] Organization? org,
        IAgentChatClientFactory providers,
        CancellationToken ct)
    {
        if (org is null)
            return Refusals.NotFound();

        var provider = cmd?.Provider?.Trim() ?? "";
        var model = cmd?.Model?.Trim() ?? "";
        if (provider.Length == 0 && model.Length == 0)
            return WolverineContinue.NoProblems;

        if (provider.Length == 0 || model.Length == 0)
            return Refusals.BadRequest("Choose both a provider and a model, or leave both empty to use each agent's own model.");

        if (!await providers.HasProviderAsync(provider, ct))
            return Refusals.BadRequest($"Unknown provider '{provider}'.");

        return await AgentRules.CheckModelAsync(provider, model, providers, ct) ?? WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/skill-review-model")]
    public static (SkillReviewModelView, IStorageAction<Organization>, IStorageAction<OrgAudit>) Put(
        SkillReviewModelRequest cmd,
        [NotBody] Organization org,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var provider = cmd.Provider?.Trim() ?? "";
        var model = cmd.Model?.Trim() ?? "";
        ProviderChoice? next = provider.Length == 0 ? null : new(provider, model);

        if (org.SkillReviewModel == next)
            return (new SkillReviewModelView(org.SkillReviewModel), Storage.Nothing<Organization>(), Storage.Nothing<OrgAudit>());

        org.SkillReviewModel = next;
        var audit = OrgAudit.Of(org.Id, OrgAuditKind.SkillReviewModelUpdated, caller.Id, clock.GetUtcNow());
        return (new SkillReviewModelView(org.SkillReviewModel), Storage.Update(org), Storage.Insert(audit));
    }
}
