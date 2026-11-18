using System.Text.Json.Nodes;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Npgsql;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A person whose stored role this build does not know is not in the org (remove-guests plan, Decided 3). <see cref="OrgRole"/> keeps 0 and
/// 1; 2 was the guest role, removed and reserved, so a person the old build stored as a guest holds a 2 that names no role here (as would a
/// role a later build added, after a rollback). Such a row still loads, and it fails closed: the fallback policy refuses them every route,
/// no room can be given them, and the org's snapshot leaves them out, so the visibility rule shows them nothing of a room that still lists
/// them.
/// <para>
/// The row is the one the old build wrote (<c>TestData/removed-guest-role</c>, frozen with the role still defined; its ids are placeholders
/// swapped for the test's own), inserted raw into the person table: not a round trip through today's type. The control row is the same row
/// with role 1, which answers as a member. These rows stay plain xUnit (docs/testing.md): the Given is a stored shape, not a typed value.
/// </para>
/// </summary>
[Collection("meshstead")]
public class UnknownRoleTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // The placeholders the frozen file was written with (see the first commit of remove-guests PR 3).
    private const string PersonSlot = "0b000000-0000-4000-8000-000000000001";
    private const string OrgSlot = "0b000000-0000-4000-8000-000000000002";

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task a_person_with_a_role_this_build_does_not_know_is_refused_by_every_route(int storedRole)
    {
        var fam = await f.FamilyAsync();
        var person = await StoreAsync(fam, storedRole);
        var expected = storedRole == 1 ? 200 : 403;

        foreach (var url in new[] { "/api/me", "/api/rooms" })
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.IgnoreStatusCode(); });
            r.Context.Response.StatusCode.ShouldBe(expected, $"{url}, stored role {storedRole}");
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task a_person_with_a_role_this_build_does_not_know_is_not_in_the_org_snapshot(int storedRole)
    {
        var fam = await f.FamilyAsync();
        var person = await StoreAsync(fam, storedRole);
        var known = storedRole == 1;
        // No route puts them in a room: the room's people are checked against the org's (RoomRules.OrgPersonIdsAsync).
        var put = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new[] { fam.Jeff, fam.Amanda, person }).ToUrl($"/api/rooms/{fam.G}/people");
            s.IgnoreStatusCode();
        });
        put.Context.Response.StatusCode.ShouldBe(known ? 204 : 400, "the owner lists them in the room");
        // The shared room lists them anyway, beside its two members (as a room from before a rollback might).
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var room = (await session.LoadAsync<Room>(fam.G)).ShouldNotBeNull();
            room.People = [fam.Jeff, fam.Amanda, person];
            session.Store(room);
            await session.SaveChangesAsync();
        }

        await using var q = f.Query();
        var org = await new MartenOrgSnapshotSource(q).GetAsync(new OrgId(await f.OrgOfAsync(fam.Jeff)), default);

        var id = new PersonId(person);
        org.People.ContainsKey(id).ShouldBe(known, "in the org's people");
        org.RoomMembers[new RoomId(fam.G)].Contains(id).ShouldBe(known, "among the room's members");
        VisibilityPolicy.CanSee(id, Visibility.Of(Scope.Room(new RoomId(fam.G))), org).ShouldBe(known, "sees what the room holds");
        // The room's members are untouched either way.
        VisibilityPolicy.CanSee(new PersonId(fam.Amanda), Visibility.Of(Scope.Room(new RoomId(fam.G))), org).ShouldBeTrue("the member still sees it");
    }

    /// <summary>
    /// Inserts the frozen row (its slots filled; for the control, with role 1) for a new person of the family's org, as a raw row, and checks
    /// what is stored and that it loads with the number it holds. Returns the person's id.
    /// </summary>
    private async Task<Guid> StoreAsync(Family fam, int storedRole)
    {
        var person = Guid.NewGuid();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var frozen = (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "removed-guest-role", "person_stored_with_role_2.json")))
            .Replace(PersonSlot, person.ToString()).Replace(OrgSlot, orgId.ToString());
        var node = JsonNode.Parse(frozen)!.AsObject();
        node["Role"].ShouldNotBeNull("the frozen row holds the role").GetValue<int>().ShouldBe(2);
        if (storedRole != 2) node["Role"] = storedRole;
        var data = storedRole == 2 ? frozen : node.ToJsonString();

        var table = $"{f.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_person";
        await using (var connection = new NpgsqlConnection(f.ConnectionString))
        {
            await connection.OpenAsync();
            string dotnetType;
            await using (var type = new NpgsqlCommand($"select mt_dotnet_type from {table} where id = @id", connection))
            {
                type.Parameters.AddWithValue("id", fam.Jeff);
                dotnetType = (string)(await type.ExecuteScalarAsync())!;
            }
            await using var insert = new NpgsqlCommand(
                $"insert into {table} (id, data, mt_last_modified, mt_version, mt_dotnet_type) values (@id, @data::jsonb, now(), @version, @type)",
                connection);
            insert.Parameters.AddWithValue("id", person);
            insert.Parameters.AddWithValue("data", data);
            insert.Parameters.AddWithValue("version", Guid.NewGuid());
            insert.Parameters.AddWithValue("type", dotnetType);
            (await insert.ExecuteNonQueryAsync()).ShouldBe(1);

            await using var stored = new NpgsqlCommand($"select (data->'Role')::text from {table} where id = @id", connection);
            stored.Parameters.AddWithValue("id", person);
            ((string)(await stored.ExecuteScalarAsync())!).ShouldBe(storedRole.ToString(System.Globalization.CultureInfo.InvariantCulture), "the stored row's role");
        }

        await using var q = f.Query();
        var loaded = (await q.LoadAsync<Person>(person)).ShouldNotBeNull("the stored row loads");
        ((int)loaded.Role, loaded.OrgId, loaded.DisplayName).ShouldBe((storedRole, orgId, "A person stored before the role was removed"));
        Enum.IsDefined(loaded.Role).ShouldBe(storedRole == 1);
        return person;
    }
}
