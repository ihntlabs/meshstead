using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests;

/// <summary>
/// One org for the skill tests: an admin, two members, a guest; the agent <see cref="Agent"/>; a shared room of the two
/// members, a second one, and each person's private room with the agent.
/// </summary>
public sealed record SkillWorld(Guid Org, Guid Admin, Guid MemberA, Guid MemberB, Guid Guest, Guid Shared, Guid OtherShared,
    Guid PrivateA, Guid PrivateB, Guid PrivateAdmin)
{
    public const string Agent = "helper";
    public const string OtherAgent = "other-helper";
}

/// <summary>An <see cref="IBundledSkills"/> a test hands to a <see cref="SkillStore"/> it builds (the host has none until they ship).</summary>
public sealed class TestBundledSkills(params BundledSkill[] skills) : IBundledSkills
{
    public IReadOnlyList<BundledSkill> All { get; } = skills;
}

/// <summary>Helpers for the skill tests: a world, skills seeded straight into the store, and the store's reads.</summary>
public static class SkillTestData
{
    public static async Task<SkillWorld> SkillWorldAsync(this MeshsteadFixture f)
    {
        var setup = await f.SetupOrgAsync("Admin", "Test Org");
        var a = (await f.AddPersonAsync(setup.PersonId, "Member A")).PersonId;
        var b = (await f.AddPersonAsync(setup.PersonId, "Member B")).PersonId;
        var guest = (await f.AddPersonAsync(setup.PersonId, "Guest", OrgRole.Guest)).PersonId;
        await f.CreateAgentAsync(setup.PersonId, SkillWorld.Agent, displayName: "Helper", soul: "# Helper");
        var shared = await f.CreateSharedRoomAsync(setup.PersonId, "Shared", [a, b], [SkillWorld.Agent]);
        var otherShared = await f.CreateSharedRoomAsync(setup.PersonId, "Other shared", [a, b], [SkillWorld.Agent]);
        var privateA = await f.PrivateRoomAsync(a, SkillWorld.Agent);
        var privateB = await f.PrivateRoomAsync(b, SkillWorld.Agent);
        var privateAdmin = await f.PrivateRoomAsync(setup.PersonId, SkillWorld.Agent);
        return new SkillWorld(await f.OrgOfAsync(setup.PersonId), setup.PersonId, a, b, guest, shared, otherShared, privateA, privateB, privateAdmin);
    }

    /// <summary>The reach text of a skill written in <paramref name="room"/>.</summary>
    public static string ReachOf(Guid room) => SkillReach.InRoom(new RoomId(room)).ToString();

    /// <summary>
    /// Test-only: stores a skill's head and its version 1 straight into the store, bypassing the tools. <paramref name="reach"/> is
    /// <c>agent</c> or <see cref="ReachOf"/>. <paramref name="createdAt"/> and <paramref name="id"/> are for the rows that need to
    /// order skills.
    /// </summary>
    public static async Task<Skill> SeedSkillAsync(this MeshsteadFixture f, Guid org, string agent, string reach, string name, string body,
        string description = "A test skill", string note = "", string[]? tags = null, bool writtenWithoutGuest = false, Guid? privateTo = null,
        bool imported = false, DateTimeOffset? createdAt = null, Guid? id = null)
    {
        var at = createdAt ?? DateTimeOffset.UtcNow;
        var versionId = Guid.NewGuid();
        var skill = new Skill
        {
            Id = id ?? Guid.NewGuid(),
            OrgId = org,
            Agent = agent,
            Reach = reach,
            LiveKey = $"{reach}|{name}",
            Name = name,
            Description = description,
            Version = 1,
            CurrentVersion = versionId,
            BodyBytes = System.Text.Encoding.UTF8.GetByteCount(body),
            Tags = [.. tags ?? []],
            WrittenWithoutGuest = writtenWithoutGuest,
            PrivateTo = privateTo,
            Imported = imported,
            CreatedAt = at,
            UpdatedAt = at,
        };
        var version = new SkillVersion
        {
            Id = versionId,
            SkillId = skill.Id,
            OrgId = org,
            Agent = agent,
            Reach = reach,
            Number = 1,
            Kind = SkillChangeKind.Created,
            By = SkillAuthor.Agent,
            At = at,
            Name = name,
            Description = description,
            Body = body,
            Note = note,
        };
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Insert(skill);
        session.Insert(version);
        await session.SaveChangesAsync();
        return skill;
    }

    /// <summary>Test-only: marks a seeded skill deleted the way the store will (the live key gains the id, so the name is free again).</summary>
    public static async Task DeleteSkillAsync(this MeshsteadFixture f, Skill skill)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var head = (await session.LoadAsync<Skill>(skill.Id))!;
        head.DeletedAt = DateTimeOffset.UtcNow;
        head.LiveKey = $"{head.Reach}|{head.Name}|{head.Id:N}";
        session.Store(head);
        await session.SaveChangesAsync();
    }

    /// <summary>Test-only: turns the household setting (members' private-chat skills used in every member's chats) on or off.</summary>
    public static async Task ShareMemberSkillsAsync(this MeshsteadFixture f, Guid org, bool on)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var organization = (await session.LoadAsync<Organization>(org))!;
        organization.ShareMemberSkills = on;
        session.Store(organization);
        await session.SaveChangesAsync();
    }

    /// <summary>A tag rule through the API: records with <paramref name="tag"/> are visible only to <paramref name="visibleOnlyTo"/>.</summary>
    public static async Task TagRuleAsync(this MeshsteadFixture f, Guid admin, string tag, params Guid[] visibleOnlyTo) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new[] { new { tag, visibleOnlyTo } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    public static SkillUse Use(Guid org, string agent, Guid room, params Guid[] audience) =>
        new(new OrgId(org), new AgentId(agent), new RoomId(room), audience.Select(p => new PersonId(p)).ToHashSet());

    /// <summary>The same, with no room (a job that belongs to none).</summary>
    public static SkillUse UseWithoutRoom(Guid org, string agent, params Guid[] audience) =>
        new(new OrgId(org), new AgentId(agent), null, audience.Select(p => new PersonId(p)).ToHashSet());

    /// <summary>The index as a conversation sees it: a query session and the org as it is now, as the prompt build reads them.</summary>
    public static async Task<IReadOnlyList<SkillIndexLine>> SkillIndexAsync(this MeshsteadFixture f, SkillUse use, IBundledSkills? bundled = null)
    {
        await using var q = f.Query();
        var org = await new MartenOrgSnapshotSource(q).GetAsync(use.Org, CancellationToken.None);
        return await SkillStore.IndexAsync(q, bundled ?? new NoBundledSkills(), use, org, CancellationToken.None);
    }

    public static async Task<SkillText?> ViewSkillAsync(this MeshsteadFixture f, SkillUse use, string name, IBundledSkills? bundled = null)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        return await StoreFor(session, bundled).ViewAsync(use, name, CancellationToken.None);
    }

    public static async Task<ResolvedSkill?> ResolveSkillAsync(this MeshsteadFixture f, SkillUse use, string name, IBundledSkills? bundled = null)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        return await StoreFor(session, bundled).ResolveAsync(use, name, CancellationToken.None);
    }

    private static SkillStore StoreFor(IDocumentSession session, IBundledSkills? bundled) =>
        new(session, new MartenOrgSnapshotSource(session), bundled ?? new NoBundledSkills(), TimeProvider.System);
}
