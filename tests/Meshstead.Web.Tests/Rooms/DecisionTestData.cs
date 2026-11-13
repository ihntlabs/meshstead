using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Meshstead.Web.Tests.Rooms;

/// <summary>What the room and thread endpoint decision tests build their cases from: a fixed clock, people and a shared room.</summary>
internal static class DecisionTestData
{
    public static readonly DateTimeOffset Now = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    public sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public static Room SharedRoom(Person owner, params Guid[] people) => new()
    {
        Id = Guid.NewGuid(), OrgId = owner.OrgId, Kind = RoomKind.Shared, Name = "Room", Owner = owner.Id, People = [.. people],
    };

    public static Person Owner() => new() { Id = Guid.NewGuid(), OrgId = Guid.NewGuid() };

    /// <summary>An admin of the owner's org who is not the owner (nor in the room): the caller who changes a room they do not own.</summary>
    public static Person AdminOf(Person owner) => new() { Id = Guid.NewGuid(), OrgId = owner.OrgId, Role = OrgRole.Admin };

    /// <summary>A member of the room who is not its owner: the caller who starts, hides or dismisses (every actor is recorded as them).</summary>
    public static Person MemberOf(Person owner) => new() { Id = Guid.NewGuid(), OrgId = owner.OrgId, Role = OrgRole.Member };

    public static string? Title(IResult result) => (result as ProblemHttpResult)?.ProblemDetails.Title;
}
