using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Tests.Api;

/// <summary>The startup upgrade that gives rooms from before ownership an owner, and the creation date that picks the fallback.</summary>
[Collection("meshstead")]
public class RoomOwnershipApiTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IDocumentStore Store => f.Host.Services.GetRequiredService<IDocumentStore>();

    private async Task<Guid> StoreRoomAsync(Guid org, RoomKind kind, params Guid[] people)
    {
        var room = new Room { Id = Guid.NewGuid(), OrgId = org, Kind = kind, Name = "Old room", People = [.. people], Agents = [] };
        await using var session = Store.LightweightSession();
        session.Store(room);
        await session.SaveChangesAsync();
        return room.Id;
    }

    private async Task<Room> RoomAsync(Guid id)
    {
        await using var session = Store.QuerySession();
        return (await session.LoadAsync<Room>(id))!;
    }

    private async Task<Guid> OrgOfAsync(Guid person)
    {
        await using var session = Store.QuerySession();
        return (await session.LoadAsync<Person>(person))!.OrgId;
    }

    [Fact]
    public async Task an_upgraded_room_gets_an_admin_owner()
    {
        var first = await f.SetupOrgAsync("Admin one");
        var org = await OrgOfAsync(first.PersonId);
        f.Clock.Advance(TimeSpan.FromDays(1));
        var second = (await f.AddPersonAsync(first.PersonId, "Admin two", OrgRole.Admin)).PersonId;
        var member = (await f.AddPersonAsync(first.PersonId, "Member", OrgRole.Member)).PersonId;
        var (low, high) = first.PersonId.CompareTo(second) < 0 ? (first.PersonId, second) : (second, first.PersonId);

        // The member is listed first and the higher admin id before the lower: only the admin with the lowest id may win.
        var room = await StoreRoomAsync(org, RoomKind.Shared, member, high, low);

        (await RoomUpgrade.RunAsync(Store, f.Clock, CancellationToken.None)).ShouldBe(1);

        var after = await RoomAsync(room);
        after.Owner.ShouldBe(low);
        after.People.ShouldBe([member, high, low]);

        // List order is seniority: each person joined later than the one before.
        var dates = after.People.Select(p => after.JoinedAt[p]).ToList();
        dates.ShouldBe(dates.Order().ToList());
        dates.Distinct().Count().ShouldBe(3);

        // A second run finds nothing to do and moves no date.
        (await RoomUpgrade.RunAsync(Store, f.Clock, CancellationToken.None)).ShouldBe(0);
        (await RoomAsync(room)).JoinedAt.ShouldBe(after.JoinedAt);
    }

    [Fact]
    public async Task an_upgraded_room_with_no_admin_member_goes_to_the_orgs_fallback_admin()
    {
        var first = await f.SetupOrgAsync("Admin one");
        var org = await OrgOfAsync(first.PersonId);
        f.Clock.Advance(TimeSpan.FromDays(1));
        var later = (await f.AddPersonAsync(first.PersonId, "Admin two", OrgRole.Admin)).PersonId;
        var member = (await f.AddPersonAsync(first.PersonId, "Member", OrgRole.Member)).PersonId;
        var second = (await f.AddPersonAsync(first.PersonId, "Member two", OrgRole.Member)).PersonId;
        var room = await StoreRoomAsync(org, RoomKind.Shared, member, second);

        (await RoomUpgrade.RunAsync(Store, f.Clock, CancellationToken.None)).ShouldBe(1);

        var after = await RoomAsync(room);
        after.Owner.ShouldBe(first.PersonId); // created before the other admin
        after.Owner.ShouldNotBe(later);
        after.People.ShouldBe([member, second]); // the fallback owns the room without joining it
        after.JoinedAt.Keys.ShouldBe([member, second], ignoreOrder: true);

        (await RoomUpgrade.RunAsync(Store, f.Clock, CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task a_room_in_an_org_with_no_admin_is_skipped_and_logged_by_id_without_stopping_the_others()
    {
        var healthyAdmin = await f.SetupOrgAsync("Admin");
        var healthy = await StoreRoomAsync(await OrgOfAsync(healthyAdmin.PersonId), RoomKind.Shared, healthyAdmin.PersonId);

        // An org with no admin at all, written straight to the store (the API can't make one).
        var orphanOrg = Guid.NewGuid();
        var member = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            session.Store(new Organization { Id = orphanOrg, Name = "Orphan org name" });
            session.Store(new Person { Id = member, OrgId = orphanOrg, DisplayName = "Orphan member name", Role = OrgRole.Member });
            await session.SaveChangesAsync();
        }
        var orphan = new Room { Id = Guid.NewGuid(), OrgId = orphanOrg, Kind = RoomKind.Shared, Name = "Orphan room name", People = [member], Agents = [] };
        await using (var session = Store.LightweightSession())
        {
            session.Store(orphan);
            await session.SaveChangesAsync();
        }

        f.Logs.Clear();
        var log = f.Host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("RoomUpgradeTest");
        (await RoomUpgrade.RunAsync(Store, f.Clock, CancellationToken.None, log)).ShouldBe(1);

        var after = await RoomAsync(orphan.Id);
        after.Owner.ShouldBeNull();
        after.JoinedAt.ShouldBeEmpty();
        (await RoomAsync(healthy)).Owner.ShouldBe(healthyAdmin.PersonId); // control: the healthy room was upgraded

        var warnings = f.Logs.Entries.Where(e => e.StartsWith("Warning")).ToList();
        warnings.ShouldContain(e => e.Contains(orphan.Id.ToString()));
        f.Logs.Entries.ShouldNotContain(e => e.Contains("Orphan room name") || e.Contains("Orphan member name") || e.Contains("Orphan org name"));

        // The orphan is tried again (logged again, still not counted); the healthy room is not touched.
        var healthyDates = (await RoomAsync(healthy)).JoinedAt;
        f.Logs.Clear();
        (await RoomUpgrade.RunAsync(Store, f.Clock, CancellationToken.None, log)).ShouldBe(0);
        f.Logs.Entries.ShouldContain(e => e.StartsWith("Warning") && e.Contains(orphan.Id.ToString()));
        (await RoomAsync(healthy)).JoinedAt.ShouldBe(healthyDates);
    }

    [Fact]
    public async Task an_upgrade_leaves_private_rooms_without_an_owner()
    {
        var admin = await f.SetupOrgAsync("Admin");
        var org = await OrgOfAsync(admin.PersonId);
        var priv = await StoreRoomAsync(org, RoomKind.Private, admin.PersonId);
        var shared = await StoreRoomAsync(org, RoomKind.Shared, admin.PersonId); // control: the same upgrade did run

        (await RoomUpgrade.RunAsync(Store, f.Clock, CancellationToken.None)).ShouldBe(1);

        var privateAfter = await RoomAsync(priv);
        privateAfter.Owner.ShouldBeNull();
        privateAfter.JoinedAt.ShouldBeEmpty();
        (await RoomAsync(shared)).Owner.ShouldBe(admin.PersonId);
    }

    [Fact]
    public async Task an_upgrade_leaves_a_room_that_already_has_an_owner_alone()
    {
        var admin = await f.SetupOrgAsync("Admin");
        var org = await OrgOfAsync(admin.PersonId);
        var member = (await f.AddPersonAsync(admin.PersonId, "Member", OrgRole.Member)).PersonId;
        var dated = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var id = Guid.NewGuid();
        await using (var session = Store.LightweightSession())
        {
            session.Store(new Room
            {
                Id = id, OrgId = org, Kind = RoomKind.Shared, Name = "Owned", People = [member, admin.PersonId],
                Owner = member, JoinedAt = new() { [member] = dated, [admin.PersonId] = dated },
            });
            await session.SaveChangesAsync();
        }

        (await RoomUpgrade.RunAsync(Store, f.Clock, CancellationToken.None)).ShouldBe(0);

        var after = await RoomAsync(id);
        after.Owner.ShouldBe(member);
        after.JoinedAt[member].ShouldBe(dated);
    }

    [Fact]
    public async Task a_room_saved_from_a_stale_copy_is_refused()
    {
        var admin = await f.SetupOrgAsync("Admin");
        var room = await StoreRoomAsync(await OrgOfAsync(admin.PersonId), RoomKind.Shared, admin.PersonId);

        await using var first = Store.LightweightSession();
        await using var second = Store.LightweightSession();
        var a = (await first.LoadAsync<Room>(room))!;
        var b = (await second.LoadAsync<Room>(room))!;

        a.Name = "First";
        first.Store(a);
        await first.SaveChangesAsync(); // control: the first writer succeeds

        b.Name = "Second";
        second.Store(b);
        await Should.ThrowAsync<JasperFx.ConcurrencyException>(() => second.SaveChangesAsync());

        (await RoomAsync(room)).Name.ShouldBe("First");
    }

    [Fact]
    public async Task people_get_a_creation_date_when_they_are_added()
    {
        var admin = await f.SetupOrgAsync("Admin");
        var added = (await f.AddPersonAsync(admin.PersonId, "Member")).PersonId;

        await using var session = Store.QuerySession();
        var founder = (await session.LoadAsync<Person>(admin.PersonId))!;
        var member = (await session.LoadAsync<Person>(added))!;
        founder.CreatedAt.ShouldNotBeNull();
        member.CreatedAt.ShouldNotBeNull();
        member.CreatedAt.Value.ShouldBeGreaterThanOrEqualTo(founder.CreatedAt.Value);
    }
}
