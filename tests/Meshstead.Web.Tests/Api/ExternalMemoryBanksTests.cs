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
public sealed class ExternalMemoryBanksTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string ProviderRoute = "/api/admin/memory-provider";
    private const string BanksRoute = "/api/admin/memory-provider/banks";

    [Fact]
    public async Task PutAndGet_PersistsIsolatePrivateByAgentAndBankMappings()
    {
        var admin = (await f.SetupOrgAsync("Alice")).PersonId;
        var orgId = await GetOrgIdAsync(admin);
        var roomId = await SeedSharedRoomAsync(orgId, "Engineering");
        var agentId = await SeedAgentAsync(orgId, "jules", "Jules");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = "https://memory.example.com",
                bankPrefix = "prod",
                mode = "Augment",
                timeoutSeconds = 5,
                isolatePrivateByAgent = true,
                bankMappings = new object[]
                {
                    new
                    {
                        targetKind = "private",
                        targetId = admin,
                        agentId = (string?)null,
                        bankId = "legacy-alice",
                        readOnly = true,
                    },
                    new
                    {
                        targetKind = "room",
                        targetId = roomId,
                        agentId,
                        bankId = "eng-jules-primary",
                        readOnly = false,
                    },
                },
            }).ToUrl(ProviderRoute);
            s.StatusCodeShouldBe(204);
        });

        var getRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url(ProviderRoute);
            s.StatusCodeShouldBeOk();
        });
        var view = await getRes.ReadAsJsonAsync<ExternalMemoryProviderView>();
        view.ShouldNotBeNull();
        view.IsolatePrivateByAgent.ShouldBeTrue();
        view.BankMappings.ShouldNotBeNull();
        view.BankMappings.Count.ShouldBe(2);
        view.BankMappings[0].TargetKind.ShouldBe("private");
        view.BankMappings[0].TargetId.ShouldBe(admin);
        view.BankMappings[0].BankId.ShouldBe("legacy-alice");
        view.BankMappings[0].ReadOnly.ShouldBeTrue();
        view.BankMappings[1].TargetKind.ShouldBe("room");
        view.BankMappings[1].TargetId.ShouldBe(roomId);
        view.BankMappings[1].AgentId.ShouldBe(agentId);
        view.BankMappings[1].BankId.ShouldBe("eng-jules-primary");
        view.BankMappings[1].ReadOnly.ShouldBeFalse();
    }

    [Fact]
    public async Task GetBanks_ReturnsComputedBanksPerAgentWhenIsolated_AndMappings()
    {
        var admin = (await f.SetupOrgAsync("Alice")).PersonId;
        var orgId = await GetOrgIdAsync(admin);
        var roomId = await SeedSharedRoomAsync(orgId, "General");
        await SeedAgentAsync(orgId, "jules", "Jules");
        await SeedAgentAsync(orgId, "scout", "Scout");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = "https://memory.example.com",
                bankPrefix = "dev",
                isolatePrivateByAgent = true,
                bankMappings = new object[]
                {
                    new { targetKind = "private", targetId = admin, agentId = (string?)null, bankId = "legacy-alice", readOnly = true },
                },
            }).ToUrl(ProviderRoute);
            s.StatusCodeShouldBe(204);
        });

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Get.Url(BanksRoute);
            s.StatusCodeShouldBeOk();
        });
        var banks = await res.ReadAsJsonAsync<ExternalMemoryBanksView>();
        banks.ShouldNotBeNull();
        banks.IsolatePrivateByAgent.ShouldBeTrue();
        banks.Mappings.Count.ShouldBe(1);
        banks.ComputedBanks.ShouldContain(b =>
            b.TargetKind == "private"
            && b.TargetId == admin
            && b.AgentId == "jules"
            && b.BankId == ExternalMemoryScopeKey.ForPrivateAgent(orgId, admin, "jules", "dev"));
        banks.ComputedBanks.ShouldContain(b =>
            b.TargetKind == "private"
            && b.TargetId == admin
            && b.AgentId == "scout"
            && b.BankId == ExternalMemoryScopeKey.ForPrivateAgent(orgId, admin, "scout", "dev"));
        banks.ComputedBanks.ShouldContain(b =>
            b.TargetKind == "room"
            && b.TargetId == roomId
            && b.AgentId == null
            && b.BankId == ExternalMemoryScopeKey.ForRoom(orgId, roomId, "dev"));
    }

    [Fact]
    public async Task Put_RejectsInvalidMappingsAndCrossOrgTargets()
    {
        var admin = (await f.SetupOrgAsync("Alice")).PersonId;
        var otherPerson = await SeedOtherOrgPersonAsync();

        // Cross-org person
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = "https://memory.example.com",
                bankMappings = new[] { new { targetKind = "private", targetId = otherPerson, agentId = (string?)null, bankId = "bank-1", readOnly = true } },
            }).ToUrl(ProviderRoute);
            s.StatusCodeShouldBe(400);
        });

        // Invalid bankId with '..'
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = "https://memory.example.com",
                bankMappings = new[] { new { targetKind = "private", targetId = admin, agentId = (string?)null, bankId = "../escape", readOnly = true } },
            }).ToUrl(ProviderRoute);
            s.StatusCodeShouldBe(400);
        });

        // Conflicting primary overrides
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new
            {
                providerKind = "Hindsight",
                baseUrl = "https://memory.example.com",
                bankMappings = new[]
                {
                    new { targetKind = "private", targetId = admin, agentId = (string?)null, bankId = "bank-a", readOnly = false },
                    new { targetKind = "private", targetId = admin, agentId = (string?)null, bankId = "bank-b", readOnly = false },
                },
            }).ToUrl(ProviderRoute);
            s.StatusCodeShouldBe(400);
        });
    }

    private async Task<Guid> SeedOtherOrgPersonAsync()
    {
        using var scope = f.Host.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var person = new Person
        {
            Id = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            DisplayName = "Bob",
        };
        session.Store(person);
        await session.SaveChangesAsync();
        return person.Id;
    }

    private async Task<Guid> GetOrgIdAsync(Guid personId)
    {
        using var scope = f.Host.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        return (await session.LoadAsync<Person>(personId))!.OrgId;
    }

    private async Task<Guid> SeedSharedRoomAsync(Guid orgId, string name)
    {
        using var scope = f.Host.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var room = new Room
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Kind = RoomKind.Shared,
            Name = name,
        };
        session.Store(room);
        await session.SaveChangesAsync();
        return room.Id;
    }

    private async Task<string> SeedAgentAsync(Guid orgId, string id, string displayName)
    {
        using var scope = f.Host.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new AgentDefinition
        {
            Id = id,
            OrgId = orgId,
            DisplayName = displayName,
            Soul = "Helpful",
            Provider = "echo",
            Model = "echo-1",
        });
        await session.SaveChangesAsync();
        return id;
    }
}
