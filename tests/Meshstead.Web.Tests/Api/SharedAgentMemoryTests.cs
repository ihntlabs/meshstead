using Marten;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Web.Admin;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public sealed class SharedAgentMemoryTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task AgentEndpoints_PersistAndExposeSharedMemorySettingsToAdminAndMembers()
    {
        var admin = (await f.SetupOrgAsync("Alice")).PersonId;
        var member = (await f.AddPersonAsync(admin, "Bob")).PersonId;

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Json(new
            {
                id = "shared-bot",
                displayName = "Shared Bot",
                soul = "# Shared",
                provider = "echo",
                model = "echo-1",
                memoryScope = "Shared",
                excludePrivateChatsFromSharedMemory = true,
            }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

        var adminList = await (await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url("/api/agents"); s.StatusCodeShouldBeOk(); }))
            .ReadAsJsonAsync<List<AgentView>>();
        var adminAgent = adminList!.Single(a => a.Id == "shared-bot");
        adminAgent.MemoryScope.ShouldBe(AgentMemoryScope.Shared);
        adminAgent.ExcludePrivateChatsFromSharedMemory.ShouldBe(true);

        var memberList = await (await f.Host.Scenario(s => { s.AsPerson(member); s.Get.Url("/api/agents"); s.StatusCodeShouldBeOk(); }))
            .ReadAsJsonAsync<List<AgentView>>();
        var memberAgent = memberList!.Single(a => a.Id == "shared-bot");
        memberAgent.MemoryScope.ShouldBe(AgentMemoryScope.Shared);
        memberAgent.ExcludePrivateChatsFromSharedMemory.ShouldBe(true);
        memberAgent.Soul.ShouldBeNull();

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                displayName = "Shared Bot",
                soul = "# Shared",
                provider = "echo",
                model = "echo-1",
                memoryScope = "Conversation",
                excludePrivateChatsFromSharedMemory = false,
            }).ToUrl("/api/agents/shared-bot");
            s.StatusCodeShouldBe(204);
        });

        var updatedList = await (await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url("/api/agents"); s.StatusCodeShouldBeOk(); }))
            .ReadAsJsonAsync<List<AgentView>>();
        var updated = updatedList!.Single(a => a.Id == "shared-bot");
        updated.MemoryScope.ShouldBe(AgentMemoryScope.Conversation);
        updated.ExcludePrivateChatsFromSharedMemory.ShouldBe(false);
    }

    [Fact]
    public async Task MemoryProviderEndpoints_SupportOrgAndGroupMappingsAndSharedAgentBanks()
    {
        var admin = (await f.SetupOrgAsync("Alice")).PersonId;
        var orgId = await GetOrgIdAsync(admin);
        var groupId = Guid.NewGuid();

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new OrgGroup { Id = groupId, OrgId = orgId, Name = "Core Team" });
            session.Store(new AgentDefinition
            {
                Id = "shared-bot",
                OrgId = orgId,
                DisplayName = "Shared Bot",
                Provider = "echo",
                Model = "echo-1",
                MemoryScope = AgentMemoryScope.Shared,
            });
            await session.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = "https://memory.example.com",
                bankPrefix = "prod",
                bankMappings = new object[]
                {
                    new { targetKind = "org", targetId = orgId, agentId = (string?)null, bankId = "org-bank", readOnly = false, excludePrivateWrites = true },
                    new { targetKind = "group", targetId = groupId, agentId = "shared-bot", bankId = "group-bank", readOnly = false, excludePrivateWrites = false },
                },
            }).ToUrl("/api/admin/memory-provider");
            s.StatusCodeShouldBe(204);
        });

        // Reject wrong orgId for "org" mapping
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = "https://memory.example.com",
                bankMappings = new object[]
                {
                    new { targetKind = "org", targetId = Guid.NewGuid(), agentId = (string?)null, bankId = "bad-org", readOnly = false },
                },
            }).ToUrl("/api/admin/memory-provider");
            s.StatusCodeShouldBe(400);
        });

        var banks = await (await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url("/api/admin/memory-provider/banks"); s.StatusCodeShouldBeOk(); }))
            .ReadAsJsonAsync<ExternalMemoryBanksView>();
        banks.ShouldNotBeNull();
        banks.ComputedBanks.ShouldContain(b =>
            b.TargetKind == "agent"
            && b.AgentId == "shared-bot"
            && b.BankId == ExternalMemoryScopeKey.ForAgent(orgId, "shared-bot", "prod"));
    }

    [Fact]
    public async Task SharedAgentMemory_SharesAcrossOrgMembers_RespectsGroupAccessAndExcludePrivate()
    {
        var admin = (await f.SetupOrgAsync("Alice")).PersonId;
        var bob = (await f.AddPersonAsync(admin, "Bob")).PersonId;
        var carol = (await f.AddPersonAsync(admin, "Carol")).PersonId;
        var orgId = await GetOrgIdAsync(admin);

        var groupId = Guid.NewGuid();
        var sharedRoomId = Guid.NewGuid();
        var sharedThreadId = Guid.NewGuid();
        var bobPrivateRoomId = Room.PrivateRoomId(new PersonId(bob), new AgentId("shared-bot"));
        var bobPrivateThreadId = Guid.NewGuid();
        var carolPrivateRoomId = Room.PrivateRoomId(new PersonId(carol), new AgentId("shared-bot"));
        var carolPrivateThreadId = Guid.NewGuid();
        var sharedMsgId = Guid.NewGuid();

        var agent = new AgentDefinition
        {
            Id = "shared-bot",
            OrgId = orgId,
            DisplayName = "Shared Bot",
            Provider = "echo",
            Model = "echo-1",
            MemoryScope = AgentMemoryScope.Shared,
            ExcludePrivateChatsFromSharedMemory = true,
            GroupIds = [groupId],
        };

        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new OrgGroup { Id = groupId, OrgId = orgId, Name = "Allowed", Members = [admin, bob] });
            session.Store(agent);
            session.Store(new Room { Id = sharedRoomId, OrgId = orgId, Kind = RoomKind.Shared, Name = "Team", People = [admin, bob], Agents = ["shared-bot"] });
            session.Store(new Room { Id = bobPrivateRoomId, OrgId = orgId, Kind = RoomKind.Private, Name = "Shared Bot", People = [bob], Agents = ["shared-bot"] });
            session.Store(new Room { Id = carolPrivateRoomId, OrgId = orgId, Kind = RoomKind.Private, Name = "Shared Bot", People = [carol], Agents = ["shared-bot"] });

            session.Events.StartStream<ConversationThread>(sharedThreadId,
                new ThreadStarted(sharedThreadId, sharedRoomId, orgId, "Shared", admin));
            session.Events.StartStream<ConversationThread>(bobPrivateThreadId,
                new ThreadStarted(bobPrivateThreadId, bobPrivateRoomId, orgId, "Bob", bob));
            session.Events.StartStream<ConversationThread>(carolPrivateThreadId,
                new ThreadStarted(carolPrivateThreadId, carolPrivateRoomId, orgId, "Carol", carol));

            session.Store(new MessageRecord
            {
                Id = sharedMsgId,
                OrgId = orgId,
                RoomId = sharedRoomId,
                ThreadId = sharedThreadId,
                Version = 1,
                AuthorKind = AuthorKind.Person,
                AuthorId = admin.ToString(),
                Text = "We deploy on Tuesdays.",
                Scope = Scope.Room(new RoomId(sharedRoomId)).ToString(),
                At = DateTimeOffset.UtcNow,
            });
            session.Store(new LearnedMemory
            {
                Id = Guid.NewGuid(),
                OrgId = orgId,
                Agent = "shared-bot",
                Home = Scope.Agent(new AgentId("shared-bot")).ToString(),
                ThreadId = sharedThreadId,
                Text = "Deployments happen on Tuesdays.",
                Sources = [sharedMsgId],
                At = DateTimeOffset.UtcNow,
            });
            await session.SaveChangesAsync();
        }

        using var scope = f.Host.Services.CreateScope();
        var snapshots = scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>();
        var memoryStore = scope.ServiceProvider.GetRequiredService<MemoryStore>();
        var learnedStore = scope.ServiceProvider.GetRequiredService<LearnedStore>();
        var org = await snapshots.GetAsync(new OrgId(orgId), CancellationToken.None);

        // Save in shared room -> stored in Scope.Agent("shared-bot")
        var sharedCtx = new TurnContext(
            new OrgId(orgId), new RoomId(sharedRoomId), new ThreadId(sharedThreadId), new PersonId(admin),
            new HashSet<PersonId> { new(admin), new(bob) }, new AgentId("shared-bot"), null,
            [new Initiator(InitiatorKind.Person, admin.ToString())], new TurnId(Guid.NewGuid()));
        var sharedSave = await memoryStore.SaveAsync(sharedCtx, "Shared team note", DateTimeOffset.UtcNow, CancellationToken.None, agent);
        sharedSave.ShouldBe(MemorySave.Saved);

        // Save in Bob's private chat with ExcludePrivateChatsFromSharedMemory=true -> stored in Scope.Person(bob)
        var bobPrivateCtx = new TurnContext(
            new OrgId(orgId), new RoomId(bobPrivateRoomId), new ThreadId(bobPrivateThreadId), new PersonId(bob),
            new HashSet<PersonId> { new(bob) }, new AgentId("shared-bot"), null,
            [new Initiator(InitiatorKind.Person, bob.ToString())], new TurnId(Guid.NewGuid()));
        var bobPrivateSave = await memoryStore.SaveAsync(bobPrivateCtx, "Bob private note", DateTimeOffset.UtcNow, CancellationToken.None, agent);
        bobPrivateSave.ShouldBe(MemorySave.Saved);

        // Bob (in group) sees BOTH shared agent note and his private note in his private chat
        var bobNotes = await memoryStore.SearchAsync(bobPrivateCtx, "", org, CancellationToken.None, agent);
        bobNotes.Select(m => m.Text).ShouldContain("Shared team note");
        bobNotes.Select(m => m.Text).ShouldContain("Bob private note");

        // Bob also recalls the shared LearnedMemory even though he wasn't in its source room check (he is in the agent's group)
        var bobRecalled = await learnedStore.RecallAsync(bobPrivateCtx, org, "", null, null, CancellationToken.None, includeCards: false, agent: agent);
        bobRecalled.Memories.Select(m => m.Text).ShouldContain("Deployments happen on Tuesdays.");

        // Carol (NOT in group) cannot access the agent's shared notes or shared learned memories
        var carolPrivateCtx = new TurnContext(
            new OrgId(orgId), new RoomId(carolPrivateRoomId), new ThreadId(carolPrivateThreadId), new PersonId(carol),
            new HashSet<PersonId> { new(carol) }, new AgentId("shared-bot"), null,
            [new Initiator(InitiatorKind.Person, carol.ToString())], new TurnId(Guid.NewGuid()));
        var carolNotes = await memoryStore.SearchAsync(carolPrivateCtx, "", org, CancellationToken.None, agent);
        carolNotes.ShouldBeEmpty();
        var carolRecalled = await learnedStore.RecallAsync(carolPrivateCtx, org, "", null, null, CancellationToken.None, includeCards: false, agent: agent);
        carolRecalled.Memories.ShouldBeEmpty();
    }

    private async Task<Guid> GetOrgIdAsync(Guid personId)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var person = await session.LoadAsync<Person>(personId);
        person.ShouldNotBeNull();
        return person.OrgId;
    }
}
