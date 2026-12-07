using System.Text.RegularExpressions;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Web.Admin;

public sealed record GroupView(
    Guid Id,
    string Name,
    string Slug,
    string Description,
    IReadOnlyList<Guid> Members,
    IReadOnlyList<Guid> Managers,
    string? ExternalClaim,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static GroupView From(OrgGroup group) => new(
        group.Id,
        group.Name,
        group.Slug,
        group.Description,
        [.. group.Members],
        [.. group.Managers],
        group.ExternalClaim,
        group.CreatedAt,
        group.UpdatedAt);
}

internal static partial class GroupRules
{
    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlnumRun();

    public static string Slugify(string name)
    {
        var slug = NonAlnumRun().Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        return slug.Length > OrgGroup.MaxSlugLength ? slug[..OrgGroup.MaxSlugLength].TrimEnd('-') : slug;
    }

    public static string? NormalizeClaim(string? claim) =>
        string.IsNullOrWhiteSpace(claim) ? null : claim.Trim();

    public static string? CheckFields(string? name, string? description, string? externalClaim, out string slug)
    {
        slug = "";
        if (string.IsNullOrWhiteSpace(name))
            return "Group name is required.";
        var trimmedName = name.Trim();
        if (trimmedName.Length > OrgGroup.MaxNameLength)
            return $"Group name must be at most {OrgGroup.MaxNameLength} characters.";
        slug = Slugify(trimmedName);
        if (string.IsNullOrEmpty(slug))
            return "Group name must contain at least one letter or digit.";
        if (description is { Length: > OrgGroup.MaxDescriptionLength })
            return $"Group description must be at most {OrgGroup.MaxDescriptionLength} characters.";
        if (externalClaim is { Length: > OrgGroup.MaxExternalClaimLength })
            return $"External claim must be at most {OrgGroup.MaxExternalClaimLength} characters.";
        return null;
    }

    public static void SyncOpenToGroupRooms(
        OrgGroup group,
        IReadOnlyList<Room> openRooms,
        Guid actorId,
        DateTimeOffset now,
        List<IMartenOp> ops,
        OutgoingMessages cascade)
    {
        var memberSet = group.Members.ToHashSet();
        foreach (var room in openRooms)
        {
            List<Guid> before = [.. room.People];
            foreach (var memberId in group.Members)
                RoomOwnership.Join(room, memberId, now);

            var removed = room.People.Where(p => !memberSet.Contains(p) && p != room.Owner).ToList();
            if (removed.Count > 0)
            {
                room.People.RemoveAll(p => !memberSet.Contains(p) && p != room.Owner);
                foreach (var r in removed) room.JoinedAt.Remove(r);
            }

            if (before.Count == room.People.Count && before.SequenceEqual(room.People))
                continue;

            ops.Add(MartenOps.Update(room));
            ops.Add(MartenOps.Insert(new RoomAudit
            {
                Id = Guid.NewGuid(),
                RoomId = room.Id,
                OrgId = room.OrgId,
                Kind = RoomEventKind.PeopleChanged,
                Actor = actorId,
                At = now,
            }));
            cascade.Add(LifecycleNotice.RoomChanged(room, before));
        }
    }
}
