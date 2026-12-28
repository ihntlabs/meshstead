using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Admin;
using Meshstead.Web.Auth.Oidc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class OrgGroupTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task group_crud_and_delete_cleanup()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var alice = (await f.AddPersonAsync(admin, "Alice")).PersonId;
        var bob = (await f.AddPersonAsync(admin, "Bob")).PersonId;

        // Non-admin cannot create a group.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(alice);
            s.Post.Json(new { name = "Engineering" }).ToUrl("/api/admin/groups");
            s.StatusCodeShouldBe(403);
        });

        // Admin creates two groups: one with Alice, one with Bob.
        var createEng = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                name = "Engineering",
                description = "Core engineers",
                members = new[] { alice },
                managers = new[] { alice },
                externalClaim = "eng-team",
            }).ToUrl("/api/admin/groups");
            s.StatusCodeShouldBe(200);
        });
        var eng = await createEng.ReadAsJsonAsync<GroupView>();
        eng.ShouldNotBeNull();
        eng.Name.ShouldBe("Engineering");
        eng.Slug.ShouldBe("engineering");
        eng.ExternalClaim.ShouldBe("eng-team");

        var createSales = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Sales", members = new[] { bob } }).ToUrl("/api/admin/groups");
            s.StatusCodeShouldBe(200);
        });
        var sales = await createSales.ReadAsJsonAsync<GroupView>();
        sales.ShouldNotBeNull();

        // Admin sees both; Alice sees only Engineering; Bob sees only Sales.
        var adminList = await (await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url("/api/groups"); s.StatusCodeShouldBe(200); }))
            .ReadAsJsonAsync<List<GroupView>>();
        adminList!.Select(g => g.Id).ShouldBe([eng.Id, sales.Id], ignoreOrder: true);

        var aliceList = await (await f.Host.Scenario(s => { s.AsPerson(alice); s.Get.Url("/api/groups"); s.StatusCodeShouldBe(200); }))
            .ReadAsJsonAsync<List<GroupView>>();
        aliceList!.Select(g => g.Id).ShouldBe([eng.Id]);

        // Bind an agent and a room to Engineering, then delete Engineering.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                id = "eng-bot",
                displayName = "Eng Bot",
                soul = "Helpful",
                provider = "echo",
                model = "echo-1",
                groupIds = new[] { eng.Id },
            }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

        var roomRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Eng Room", groupId = eng.Id, openToGroup = true }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        var roomCreated = await roomRes.ReadAsJsonAsync<SharedRoomCreated>();

        // Non-admin cannot delete.
        await f.Host.Scenario(s => { s.AsPerson(alice); s.Delete.Url($"/api/groups/{eng.Id}"); s.StatusCodeShouldBe(403); });

        // Admin deletes Engineering; agent and room are cleaned up.
        await f.Host.Scenario(s => { s.AsPerson(admin); s.Delete.Url($"/api/groups/{eng.Id}"); s.StatusCodeShouldBe(204); });

        await using var q = f.Query();
        (await q.LoadAsync<OrgGroup>(eng.Id)).ShouldBeNull();
        var agent = await q.LoadAsync<AgentDefinition>("eng-bot");
        agent!.GroupIds.ShouldBeEmpty();
        var room = await q.LoadAsync<Room>(roomCreated!.RoomId);
        room!.GroupId.ShouldBeNull();
        room.OpenToGroup.ShouldBeFalse();
    }

    [Fact]
    public async Task group_manager_inline_gate_enforced()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var manager = (await f.AddPersonAsync(admin, "Manager")).PersonId;
        var outsider = (await f.AddPersonAsync(admin, "Outsider")).PersonId;

        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                name = "Analytics",
                description = "Initial",
                members = new[] { manager },
                managers = new[] { manager },
                externalClaim = "analytics-idp",
            }).ToUrl("/api/admin/groups");
            s.StatusCodeShouldBe(200);
        });
        var group = (await createRes.ReadAsJsonAsync<GroupView>())!;

        // Non-manager member/outsider gets 403.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(outsider);
            s.Put.Json(new { name = "Hacked" }).ToUrl($"/api/groups/{group.Id}");
            s.StatusCodeShouldBe(403);
        });

        // Manager CAN update name, description, and members.
        var updateRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(manager);
            s.Put.Json(new
            {
                name = "Enterprise Analytics",
                description = "Updated by manager",
                members = new[] { manager, outsider },
            }).ToUrl($"/api/groups/{group.Id}");
            s.StatusCodeShouldBe(200);
        });
        var updated = (await updateRes.ReadAsJsonAsync<GroupView>())!;
        updated.Name.ShouldBe("Enterprise Analytics");
        updated.Description.ShouldBe("Updated by manager");
        updated.Members.ShouldBe([manager, outsider], ignoreOrder: true);
        updated.Managers.ShouldBe([manager]);
        updated.ExternalClaim.ShouldBe("analytics-idp");

        // Manager CANNOT modify managers or externalClaim.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(manager);
            s.Put.Json(new
            {
                name = "Enterprise Analytics",
                managers = new[] { manager, outsider },
            }).ToUrl($"/api/groups/{group.Id}");
            s.StatusCodeShouldBe(403);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(manager);
            s.Put.Json(new
            {
                name = "Enterprise Analytics",
                externalClaim = "something-else",
            }).ToUrl($"/api/groups/{group.Id}");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task agent_visibility_isolation_across_list_private_room_shared_room_and_turn_context()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var inGroup = (await f.AddPersonAsync(admin, "InGroup")).PersonId;
        var notInGroup = (await f.AddPersonAsync(admin, "NotInGroup")).PersonId;

        var groupRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Platform", members = new[] { inGroup } }).ToUrl("/api/admin/groups");
            s.StatusCodeShouldBe(200);
        });
        var group = (await groupRes.ReadAsJsonAsync<GroupView>())!;

        // Org-wide agent + group-restricted agent.
        await f.CreateAgentAsync(admin, "public-bot", displayName: "Public Bot");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                id = "secret-bot",
                displayName = "Secret Bot",
                soul = "Restricted",
                provider = "echo",
                model = "echo-1",
                groupIds = new[] { group.Id },
            }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

        // GET /api/agents: Admin sees both with groupIds; inGroup sees both; notInGroup sees only public-bot.
        var adminAgents = await (await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url("/api/agents"); s.StatusCodeShouldBe(200); }))
            .ReadAsJsonAsync<List<AgentView>>();
        adminAgents!.First(a => a.Id == "secret-bot").GroupIds.ShouldBe([group.Id]);

        var inGroupAgents = await (await f.Host.Scenario(s => { s.AsPerson(inGroup); s.Get.Url("/api/agents"); s.StatusCodeShouldBe(200); }))
            .ReadAsJsonAsync<List<AgentView>>();
        inGroupAgents!.Select(a => a.Id).ShouldBe(["public-bot", "secret-bot"], ignoreOrder: true);

        var outsiderAgents = await (await f.Host.Scenario(s => { s.AsPerson(notInGroup); s.Get.Url("/api/agents"); s.StatusCodeShouldBe(200); }))
            .ReadAsJsonAsync<List<AgentView>>();
        outsiderAgents!.Select(a => a.Id).ShouldBe(["public-bot"]);

        // Private room: 404 for outsider, 200 for group member.
        await f.Host.Scenario(s => { s.AsPerson(notInGroup); s.Post.Url("/api/agents/secret-bot/private-room"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(inGroup); s.Post.Url("/api/agents/secret-bot/private-room"); s.StatusCodeShouldBe(200); });

        // CreateSharedRoom: outsider cannot add secret-bot (403).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(notInGroup);
            s.Post.Json(new { name = "Sneaky Room", agents = new[] { "secret-bot" } }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(403);
        });

        // SetRoomAgents: outsider owning a shared room cannot add secret-bot (403).
        var ownRoomRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(notInGroup);
            s.Post.Json(new { name = "Own Room", agents = new[] { "public-bot" } }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        var ownRoom = (await ownRoomRes.ReadAsJsonAsync<SharedRoomCreated>())!;
        await f.Host.Scenario(s =>
        {
            s.AsPerson(notInGroup);
            s.Put.Json(new[] { "public-bot", "secret-bot" }).ToUrl($"/api/rooms/{ownRoom.RoomId}/agents");
            s.StatusCodeShouldBe(403);
        });

        // TurnContextBuilder enforces group access when agentDefinition is provided.
        await using var q = f.Query();
        var orgId = (await q.Query<Organization>().SingleAsync()).Id;
        var secretDef = (await q.LoadAsync<AgentDefinition>("secret-bot"))!;
        using var scope = f.Host.Services.CreateScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(orgId), CancellationToken.None);

        var room = new Room
        {
            Id = ownRoom.RoomId,
            OrgId = orgId,
            Kind = RoomKind.Shared,
            People = [notInGroup, inGroup],
            Agents = ["secret-bot"],
        };
        var outsiderMsg = new MessageRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = Guid.NewGuid(),
            RoomId = ownRoom.RoomId,
            OrgId = orgId,
            AuthorKind = AuthorKind.Person,
            AuthorId = notInGroup.ToString(),
            Text = "@secret-bot hi",
        };
        Should.Throw<InvalidOperationException>(() =>
            TurnContextBuilder.Build(outsiderMsg, room, snapshot, new AgentId("secret-bot"), agentDefinition: secretDef));

        var memberMsg = new MessageRecord
        {
            Id = Guid.NewGuid(),
            ThreadId = outsiderMsg.ThreadId,
            RoomId = ownRoom.RoomId,
            OrgId = orgId,
            AuthorKind = AuthorKind.Person,
            AuthorId = inGroup.ToString(),
            Text = "@secret-bot hi",
        };
        var ctx = TurnContextBuilder.Build(memberMsg, room, snapshot, new AgentId("secret-bot"), agentDefinition: secretDef);
        ctx.Agent.Value.ShouldBe("secret-bot");
    }

    [Fact]
    public async Task open_to_group_room_auto_syncs_membership_on_create_and_update()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var alice = (await f.AddPersonAsync(admin, "Alice")).PersonId;
        var bob = (await f.AddPersonAsync(admin, "Bob")).PersonId;

        var groupRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Support", members = new[] { alice } }).ToUrl("/api/admin/groups");
            s.StatusCodeShouldBe(200);
        });
        var group = (await groupRes.ReadAsJsonAsync<GroupView>())!;

        // Create room with openToGroup: true -> includes admin (creator) and alice (group member).
        var roomRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Support Triage", groupId = group.Id, openToGroup = true }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        var roomId = (await roomRes.ReadAsJsonAsync<SharedRoomCreated>())!.RoomId;

        await using (var q1 = f.Query())
        {
            var r1 = (await q1.LoadAsync<Room>(roomId))!;
            r1.People.ShouldBe([admin, alice], ignoreOrder: true);
        }

        // Update group membership: replace Alice with Bob.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { name = "Support", members = new[] { bob } }).ToUrl($"/api/groups/{group.Id}");
            s.StatusCodeShouldBe(200);
        });

        await using (var q2 = f.Query())
        {
            var r2 = (await q2.LoadAsync<Room>(roomId))!;
            r2.People.ShouldContain(admin); // owner stays
            r2.People.ShouldContain(bob);   // newly added group member joined
            r2.People.ShouldNotContain(alice); // removed group member left
        }
    }

    [Fact]
    public async Task oidc_group_claim_syncs_group_and_open_to_group_rooms()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var alice = (await f.AddPersonAsync(admin, "Alice")).PersonId;

        var groupRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Engineering", externalClaim = "Org-Engineering" }).ToUrl("/api/admin/groups");
            s.StatusCodeShouldBe(200);
        });
        var group = (await groupRes.ReadAsJsonAsync<GroupView>())!;

        var roomRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Eng General", groupId = group.Id, openToGroup = true }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        var roomId = (await roomRes.ReadAsJsonAsync<SharedRoomCreated>())!.RoomId;

        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var orgId = (await session.Query<Organization>().SingleAsync()).Id;

        var ops = new List<Wolverine.Marten.IMartenOp>();
        var cascade = new OutgoingMessages();
        await OidcHelpers.SyncGroupsAsync(
            session,
            orgId,
            alice,
            ["org-engineering", "unrelated-claim"], // case-insensitive match
            DateTimeOffset.UtcNow,
            ops,
            cascade,
            CancellationToken.None);

        foreach (var op in ops) op.Execute(session);
        await session.SaveChangesAsync();
        ops.ShouldNotBeEmpty();

        // Commit the ops using IDocumentStore to verify persisted state.
        await using (var tx = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var updatedGroup = await tx.LoadAsync<OrgGroup>(group.Id);
            updatedGroup!.Members.ShouldContain(alice);
            updatedGroup.ExternalMembers.ShouldContain(alice);
            var updatedRoom = await tx.LoadAsync<Room>(roomId);
            updatedRoom!.People.ShouldContain(alice);
        }
    }

    [Fact]
    public async Task oidc_group_sync_removes_stale_external_members_and_preserves_manual_and_omitted_claims()
    {
        var admin = (await f.SetupOrgAsync("Admin")).PersonId;
        var alice = (await f.AddPersonAsync(admin, "Alice")).PersonId;
        var bob = (await f.AddPersonAsync(admin, "Bob")).PersonId;

        var groupRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Engineering", externalClaim = "eng", members = new[] { bob } }).ToUrl("/api/admin/groups");
            s.StatusCodeShouldBe(200);
        });
        var group = (await groupRes.ReadAsJsonAsync<GroupView>())!;

        var roomRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new { name = "Eng General", groupId = group.Id, openToGroup = true }).ToUrl("/api/rooms");
            s.StatusCodeShouldBe(201);
        });
        var roomId = (await roomRes.ReadAsJsonAsync<SharedRoomCreated>())!.RoomId;

        async Task SyncAsync(Guid personId, IReadOnlyList<string>? claims)
        {
            await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
            var orgId = (await session.Query<Organization>().SingleAsync()).Id;
            var ops = new List<Wolverine.Marten.IMartenOp>();
            var cascade = new OutgoingMessages();
            await OidcHelpers.SyncGroupsAsync(session, orgId, personId, claims, DateTimeOffset.UtcNow, ops, cascade, CancellationToken.None);
            foreach (var op in ops) op.Execute(session);
            await session.SaveChangesAsync();
        }

        // Alice joins via OIDC; Bob is already a manual member and signs in with the claim.
        await SyncAsync(alice, ["eng"]);
        await SyncAsync(bob, ["eng"]);

        // Omitted groups claim (null) leaves Alice's OIDC membership untouched.
        await SyncAsync(alice, null);
        await using (var q = f.Query())
        {
            var g = (await q.LoadAsync<OrgGroup>(group.Id))!;
            g.Members.ShouldContain(alice);
            g.ExternalMembers.ShouldContain(alice);
            g.Members.ShouldContain(bob);
            g.ExternalMembers.ShouldNotContain(bob);
        }

        // Explicit empty groups claim removes Alice (OIDC-managed) from group + open room, but keeps Bob (manual).
        await SyncAsync(alice, []);
        await SyncAsync(bob, []);
        await using (var q = f.Query())
        {
            var g = (await q.LoadAsync<OrgGroup>(group.Id))!;
            g.Members.ShouldNotContain(alice);
            g.ExternalMembers.ShouldNotContain(alice);
            g.Members.ShouldContain(bob);

            var r = (await q.LoadAsync<Room>(roomId))!;
            r.People.ShouldNotContain(alice);
            r.People.ShouldContain(bob);
            r.People.ShouldContain(admin);
        }

        // Re-adding Alice via OIDC then manually removing her via UpdateGroup clears ExternalMembers too.
        await SyncAsync(alice, ["eng"]);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { name = "Engineering", externalClaim = "eng", members = new[] { bob } }).ToUrl($"/api/groups/{group.Id}");
            s.StatusCodeShouldBe(200);
        });
        await using (var q = f.Query())
        {
            var g = (await q.LoadAsync<OrgGroup>(group.Id))!;
            g.Members.ShouldNotContain(alice);
            g.ExternalMembers.ShouldNotContain(alice);
        }
    }
}
