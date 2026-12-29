using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Admin;

public sealed record UpdateGroup(
    string Name,
    string? Description = null,
    List<Guid>? Members = null,
    List<Guid>? Managers = null,
    string? ExternalClaim = null);

public sealed record UpdateGroupContext(
    IReadOnlySet<string> OtherSlugs,
    IReadOnlySet<Guid> OrgPersonIds,
    IReadOnlyList<Room> OpenToGroupRooms);

public static class UpdateGroupEndpoint
{
    public static async Task<(ProblemDetails, OrgGroup?, UpdateGroupContext?)> LoadAsync(
        Guid groupId, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var group = await session.LoadAsync<OrgGroup>(groupId, ct);
        if (group is null || group.OrgId != caller.OrgId)
            return (Refusals.NotFound(), null, null);

        var isAdmin = caller.Role == OrgRole.Admin;
        var isManager = group.IsManager(caller.Id);
        if (!isAdmin && !isManager)
            return (Refusals.Forbidden(), null, null);

        var batch = session.CreateBatchQuery();
        var slugsRead = batch.Query<OrgGroup>()
            .Where(g => g.OrgId == caller.OrgId && g.Id != groupId)
            .Select(g => g.Slug)
            .ToList();
        var peopleRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId)
            .ToList();
        var roomsRead = batch.Query<Room>()
            .Where(r => r.OrgId == caller.OrgId && r.Kind == RoomKind.Shared && r.OpenToGroup && r.GroupId == groupId && r.DeletingAt == null)
            .ToList();
        await batch.Execute(ct);

        var ctx = new UpdateGroupContext(
            (await slugsRead).ToHashSet(StringComparer.Ordinal),
            (await peopleRead).Where(p => Enum.IsDefined(p.Role) && p.ErasedAt == null).Select(p => p.Id).ToHashSet(),
            await roomsRead);

        return (WolverineContinue.NoProblems, group, ctx);
    }

    public static ProblemDetails Validate(
        UpdateGroup cmd, [NotBody] OrgGroup group, [NotBody] UpdateGroupContext ctx, [NotBody] Person caller)
    {
        var isAdmin = caller.Role == OrgRole.Admin;
        if (!isAdmin)
        {
            if (cmd.Managers is not null && !cmd.Managers.ToHashSet().SetEquals(group.Managers))
                return new ProblemDetails { Status = 403, Title = "Only an org admin can modify group managers." };
            if (cmd.ExternalClaim is not null && !string.Equals(GroupRules.NormalizeClaim(cmd.ExternalClaim), group.ExternalClaim, StringComparison.Ordinal))
                return new ProblemDetails { Status = 403, Title = "Only an org admin can modify the external OIDC claim." };
        }

        if (GroupRules.CheckFields(cmd.Name, cmd.Description?.Trim(), GroupRules.NormalizeClaim(cmd.ExternalClaim), out var slug) is { } fieldError)
            return Refusals.BadRequest(fieldError);
        if (ctx.OtherSlugs.Contains(slug))
            return Refusals.Conflict($"A group with slug '{slug}' already exists.");
        if (cmd.Members is { Count: > 0 } members && !members.All(ctx.OrgPersonIds.Contains))
            return Refusals.BadRequest(RoomRules.PeopleTitle);
        if (cmd.Managers is { Count: > 0 } managers && !managers.All(ctx.OrgPersonIds.Contains))
            return Refusals.BadRequest(RoomRules.PeopleTitle);

        return WolverineContinue.NoProblems;
    }

    [WolverinePut("/api/groups/{groupId}")]
    public static (GroupView, IEnumerable<IMartenOp>, OutgoingMessages) Put(
        UpdateGroup cmd,
        [NotBody] OrgGroup group,
        [NotBody] UpdateGroupContext ctx,
        [NotBody] Person caller,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var isAdmin = caller.Role == OrgRole.Admin;
        var name = cmd.Name.Trim();

        group.Name = name;
        group.Slug = GroupRules.Slugify(name);
        if (cmd.Description is not null)
            group.Description = cmd.Description.Trim();
        if (cmd.Members is not null)
        {
            group.Members = cmd.Members.Distinct().ToList();
            group.ExternalMembers.RemoveAll(id => !group.Members.Contains(id));
        }
        if (isAdmin)
        {
            if (cmd.Managers is not null)
                group.Managers = cmd.Managers.Distinct().ToList();
            if (cmd.ExternalClaim is not null)
                group.ExternalClaim = GroupRules.NormalizeClaim(cmd.ExternalClaim);
        }
        group.UpdatedAt = now;

        List<IMartenOp> ops = [MartenOps.Store(group)];
        var cascade = new OutgoingMessages();
        GroupRules.SyncOpenToGroupRooms(group, ctx.OpenToGroupRooms, caller.Id, now, ops, cascade);

        return (GroupView.From(group), ops, cascade);
    }
}
