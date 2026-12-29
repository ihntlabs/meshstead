using Marten;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

public sealed record CreateGroup(
    string Name,
    string? Description = null,
    List<Guid>? Members = null,
    List<Guid>? Managers = null,
    string? ExternalClaim = null);

public sealed record CreateGroupContext(IReadOnlySet<string> ExistingSlugs, IReadOnlySet<Guid> OrgPersonIds);

public static class CreateGroupEndpoint
{
    public static async Task<CreateGroupContext> LoadAsync(
        [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var slugsRead = batch.Query<OrgGroup>().Where(g => g.OrgId == caller.OrgId).Select(g => g.Slug).ToList();
        var peopleRead = batch.Query<Person>().Where(p => p.OrgId == caller.OrgId).ToList();
        await batch.Execute(ct);
        var slugs = (await slugsRead).ToHashSet(StringComparer.Ordinal);
        var personIds = (await peopleRead).Where(p => Enum.IsDefined(p.Role) && p.ErasedAt == null).Select(p => p.Id).ToHashSet();
        return new CreateGroupContext(slugs, personIds);
    }

    public static ProblemDetails Validate(
        CreateGroup cmd, [NotBody] CreateGroupContext ctx)
    {
        if (GroupRules.CheckFields(cmd.Name, cmd.Description?.Trim(), GroupRules.NormalizeClaim(cmd.ExternalClaim), out var slug) is { } fieldError)
            return Refusals.BadRequest(fieldError);
        if (ctx.ExistingSlugs.Contains(slug))
            return Refusals.Conflict($"A group with slug '{slug}' already exists.");
        if (cmd.Members is { Count: > 0 } members && !members.All(ctx.OrgPersonIds.Contains))
            return Refusals.BadRequest(RoomRules.PeopleTitle);
        if (cmd.Managers is { Count: > 0 } managers && !managers.All(ctx.OrgPersonIds.Contains))
            return Refusals.BadRequest(RoomRules.PeopleTitle);
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/groups")]
    public static (GroupView, Insert<OrgGroup>) Post(
        CreateGroup cmd, [NotBody] Person caller, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var name = cmd.Name.Trim();
        var group = new OrgGroup
        {
            Id = Guid.NewGuid(),
            OrgId = caller.OrgId,
            Name = name,
            Slug = GroupRules.Slugify(name),
            Description = cmd.Description?.Trim() ?? "",
            Members = (cmd.Members ?? []).Distinct().ToList(),
            Managers = (cmd.Managers ?? []).Distinct().ToList(),
            ExternalClaim = GroupRules.NormalizeClaim(cmd.ExternalClaim),
            CreatedAt = now,
            UpdatedAt = now,
        };
        return (GroupView.From(group), Storage.Insert(group));
    }
}
