using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// The org snapshot carries each shared room's guests and when they joined (<see cref="OrgSnapshot.GuestJoins"/>), so a read of a
/// thread learns the join times without another query; and a turn's witness is read from its record.
/// </summary>
[Collection("meshstead")]
public class GuestSnapshotTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<OrgSnapshot> SnapshotAsync(Guid orgId)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(orgId), default);
    }

    private async Task<Guid> OrgOfAsync(Guid room)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Room>(room))!.OrgId;
    }

    [Fact]
    public async Task the_snapshot_holds_each_shared_rooms_guests_and_when_they_joined()
    {
        var fam = await f.FamilyAsync();
        var second = await f.SecondGuestAsync(fam.Jeff);

        f.Clock.Advance(TimeSpan.FromHours(1));
        var beforeFirst = f.Clock.GetUtcNow();
        await f.AddGuestToRoomAsync(fam.Jeff, fam.G, fam.Gus);
        var afterFirst = f.Clock.GetUtcNow();
        f.Clock.Advance(TimeSpan.FromHours(1));
        var beforeSecond = f.Clock.GetUtcNow();
        await f.AddGuestToRoomAsync(fam.Jeff, fam.G, second);

        var org = await SnapshotAsync(await OrgOfAsync(fam.G));

        var joins = org.GuestJoins.ShouldNotBeNull()[new RoomId(fam.G)];
        joins.Keys.ShouldBe([new PersonId(fam.Gus), new PersonId(second)], ignoreOrder: true);
        joins[new PersonId(fam.Gus)]!.Value.ShouldBeInRange(beforeFirst, afterFirst);
        joins[new PersonId(second)]!.Value.ShouldBeGreaterThanOrEqualTo(beforeSecond);
        // The admin and the member are not held back by a join time, so they are not in it.
        joins.ContainsKey(new PersonId(fam.Jeff)).ShouldBeFalse();
        joins.ContainsKey(new PersonId(fam.Amanda)).ShouldBeFalse();
        // The admin's private room has no entry.
        org.GuestJoins.ContainsKey(new RoomId(fam.PJ)).ShouldBeFalse();
    }

    [Fact]
    public async Task a_guest_who_left_and_came_back_has_the_new_join_time()
    {
        var fam = await f.FamilyAsync();
        await f.AddGuestToRoomAsync(fam.Jeff, fam.G, fam.Gus);
        var orgId = await OrgOfAsync(fam.G);
        var first = (await SnapshotAsync(orgId)).GuestJoins![new RoomId(fam.G)][new PersonId(fam.Gus)]!.Value;

        f.Clock.Advance(TimeSpan.FromHours(1));
        await f.SetRoomPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda);
        (await SnapshotAsync(orgId)).GuestJoins![new RoomId(fam.G)].ContainsKey(new PersonId(fam.Gus)).ShouldBeFalse();

        f.Clock.Advance(TimeSpan.FromHours(1));
        var beforeReturn = f.Clock.GetUtcNow();
        await f.AddGuestToRoomAsync(fam.Jeff, fam.G, fam.Gus);

        var again = (await SnapshotAsync(orgId)).GuestJoins![new RoomId(fam.G)][new PersonId(fam.Gus)]!.Value;
        again.ShouldBeGreaterThanOrEqualTo(beforeReturn);
        again.ShouldBeGreaterThan(first.AddHours(1));
    }

    [Fact]
    public async Task a_guest_listed_without_a_join_time_reads_as_none()
    {
        var fam = await f.FamilyAsync();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(fam.G))!;
            room.People.Add(fam.Gus); // listed, and never given a join time
            session.Store(room);
            await session.SaveChangesAsync();
        }

        var org = await SnapshotAsync(await OrgOfAsync(fam.G));

        var joins = org.GuestJoins.ShouldNotBeNull()[new RoomId(fam.G)];
        joins.ShouldContainKey(new PersonId(fam.Gus));
        joins[new PersonId(fam.Gus)].ShouldBeNull();
        // The rule reads that as "nothing earlier", whatever the time of the message.
        GuestHistory.MayRead(new PersonId(fam.Gus), new RoomId(fam.G), DateTimeOffset.UtcNow.AddYears(1), null, org).ShouldBeFalse();
    }

    [Fact]
    public async Task a_room_being_deleted_holds_a_guest_back_and_its_private_room_does_not()
    {
        var fam = await f.FamilyAsync();
        await f.AddGuestToRoomAsync(fam.Jeff, fam.G, fam.Gus);
        var orgId = await OrgOfAsync(fam.G);
        var before = await SnapshotAsync(orgId);
        GuestHistory.MayRead(new PersonId(fam.Gus), new RoomId(fam.G), DateTimeOffset.UtcNow.AddDays(1), null, before).ShouldBeTrue();

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(fam.G))!;
            room.DeletingAt = DateTimeOffset.UtcNow;
            session.Store(room);
            await session.SaveChangesAsync();
        }

        // The snapshot leaves a room being deleted out, so the rule must not read that as a private room.
        var org = await SnapshotAsync(orgId);
        GuestHistory.Since(org, new RoomId(fam.G), new PersonId(fam.Gus)).ShouldBe(DateTimeOffset.MaxValue);
        GuestHistory.MayRead(new PersonId(fam.Gus), new RoomId(fam.G), DateTimeOffset.UtcNow.AddDays(1), null, org).ShouldBeFalse();
        // Control: a member of the org is not held back by a join time, and the admin's private room (known to the snapshot) is not either.
        GuestHistory.Since(org, new RoomId(fam.G), new PersonId(fam.Amanda)).ShouldBeNull();
        GuestHistory.Since(org, new RoomId(fam.PJ), new PersonId(fam.Gus)).ShouldBeNull();
    }

    [Fact]
    public async Task an_unknown_org_has_an_empty_join_map_not_a_missing_one()
    {
        var org = await SnapshotAsync(Guid.NewGuid());

        org.GuestJoins.ShouldNotBeNull().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_turns_witness_is_its_audience_and_its_start_and_a_missing_record_is_absent()
    {
        var known = Guid.NewGuid();
        var noAudience = Guid.NewGuid();
        var unknown = Guid.NewGuid();
        var who = Guid.NewGuid();
        var started = new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new TurnRecord { Id = known, Audience = [who], StartedAt = started });
            session.Store(new TurnRecord { Id = noAudience, Audience = null, StartedAt = null });
            await session.SaveChangesAsync();
        }

        await using var q = f.Query();
        var witnesses = await TurnWitnesses.LoadAsync(q, [known, noAudience, unknown], default);

        witnesses.Keys.ShouldBe([known, noAudience], ignoreOrder: true);
        witnesses[known].Audience.ShouldBe([who]);
        witnesses[known].From.ShouldBe(started);
        witnesses[noAudience].Audience.ShouldBeNull();
        witnesses[noAudience].From.ShouldBeNull();
    }
}
