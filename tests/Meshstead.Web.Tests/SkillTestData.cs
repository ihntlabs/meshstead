using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests;

/// <summary>
/// One org for the skill tests: an admin, two members, and a third member in none of its rooms (<see cref="Guest"/>, named for the
/// role it had before that role was removed); the agent <see cref="Agent"/>; a shared room of the two members, a second one, and
/// each person's private room with the agent.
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
    /// <summary><paramref name="provider"/> and <paramref name="tools"/> are the agent's (echo, and no tools, by default).</summary>
    public static async Task<SkillWorld> SkillWorldAsync(this MeshsteadFixture f, string provider = "echo", string[]? tools = null)
    {
        var setup = await f.SetupOrgAsync("Admin", "Test Org");
        var a = (await f.AddPersonAsync(setup.PersonId, "Member A")).PersonId;
        var b = (await f.AddPersonAsync(setup.PersonId, "Member B")).PersonId;
        var guest = (await f.AddPersonAsync(setup.PersonId, "Guest")).PersonId;
        await f.CreateAgentAsync(setup.PersonId, SkillWorld.Agent, provider: provider, displayName: "Helper", soul: "# Helper", tools: tools);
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
    /// Test-only: stores a library skill head and its version 1 straight into the store.
    /// </summary>
    public static async Task<Skill> SeedLibrarySkillAsync(this MeshsteadFixture f, Guid org, string name, string body,
        string description = "A test skill", bool allAgents = false, string[]? sharedAgents = null,
        bool imported = false, DateTimeOffset? createdAt = null, Guid? id = null, IReadOnlyList<SkillFile>? files = null)
    {
        files ??= [];
        var at = createdAt ?? DateTimeOffset.UtcNow;
        var versionId = Guid.NewGuid();
        var reach = SkillReach.Library.ToString();
        var skill = new Skill
        {
            Id = id ?? Guid.NewGuid(),
            OrgId = org,
            Agent = "",
            Reach = reach,
            LiveKey = $"{reach}|{name}",
            Name = name,
            Description = description,
            Version = 1,
            CurrentVersion = versionId,
            BodyBytes = System.Text.Encoding.UTF8.GetByteCount(body),
            FilesBytes = files.Sum(x => (long)System.Text.Encoding.UTF8.GetByteCount(x.Text)),
            AllAgents = allAgents,
            SharedAgents = allAgents ? [] : [.. sharedAgents ?? []],
            Imported = imported,
            CreatedAt = at,
            UpdatedAt = at,
        };
        var version = new SkillVersion
        {
            Id = versionId,
            SkillId = skill.Id,
            OrgId = org,
            Agent = "",
            Reach = reach,
            Number = 1,
            Kind = SkillChangeKind.Created,
            By = SkillAuthor.Person,
            At = at,
            Name = name,
            Description = description,
            Body = body,
            Files = [.. files],
        };
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Insert(skill);
        session.Insert(version);
        await session.SaveChangesAsync();
        return skill;
    }

    /// <summary>Test-only: <paramref name="count"/> live library skills in one save, straight into the store (the 200 limit).</summary>
    public static async Task SeedManyLibraryAsync(this MeshsteadFixture f, Guid org, int count, string prefix = "seeded",
        bool allAgents = true, string[]? sharedAgents = null)
    {
        var reach = SkillReach.Library.ToString();
        await using var session = f.Host.DocumentStore().LightweightSession();
        for (var i = 0; i < count; i++)
        {
            var version = Guid.NewGuid();
            var name = $"{prefix}-{i:000}";
            var skill = new Skill
            {
                Id = Guid.NewGuid(), OrgId = org, Agent = "", Reach = reach, Name = name, LiveKey = $"{reach}|{name}", Description = "Seeded",
                AllAgents = allAgents, SharedAgents = allAgents ? [] : [.. sharedAgents ?? []],
                Version = 1, CurrentVersion = version, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            };
            session.Insert(skill);
            session.Insert(new SkillVersion
            {
                Id = version, SkillId = skill.Id, OrgId = org, Agent = "", Reach = reach, Number = 1, Name = name,
                Description = "Seeded", Body = "body", At = DateTimeOffset.UtcNow,
            });
        }
        await session.SaveChangesAsync();
    }

    /// <summary>
    /// Test-only: stores a skill's head and its version 1 straight into the store, bypassing the tools. <paramref name="reach"/> is
    /// <c>agent</c> or <see cref="ReachOf"/>. <paramref name="createdAt"/> and <paramref name="id"/> are for the rows that need to
    /// order skills.
    /// </summary>
    public static async Task<Skill> SeedSkillAsync(this MeshsteadFixture f, Guid org, string agent, string reach, string name, string body,
        string description = "A test skill", Guid? privateTo = null,
        bool imported = false, DateTimeOffset? createdAt = null, Guid? id = null, IReadOnlyList<SkillFile>? files = null)
    {
        files ??= [];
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
            FilesBytes = files.Sum(x => (long)System.Text.Encoding.UTF8.GetByteCount(x.Text)),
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
            Files = [.. files],
        };
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Insert(skill);
        session.Insert(version);
        await session.SaveChangesAsync();
        return skill;
    }

    /// <summary>Test-only: <paramref name="count"/> live skills of one agent and reach in one save, straight into the store (the 200 limit).</summary>
    public static async Task SeedManyAsync(this MeshsteadFixture f, Guid org, string agent, string reach, int count, string prefix = "seeded")
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        for (var i = 0; i < count; i++)
        {
            var version = Guid.NewGuid();
            var name = $"{prefix}-{i:000}";
            var skill = new Skill
            {
                Id = Guid.NewGuid(), OrgId = org, Agent = agent, Reach = reach, Name = name, LiveKey = $"{reach}|{name}", Description = "Seeded",
                Version = 1, CurrentVersion = version, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            };
            session.Insert(skill);
            session.Insert(new SkillVersion
            {
                Id = version, SkillId = skill.Id, OrgId = org, Agent = agent, Reach = reach, Number = 1, Name = name,
                Description = "Seeded", Body = "body", At = DateTimeOffset.UtcNow,
            });
        }
        await session.SaveChangesAsync();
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

    /// <summary>
    /// Test-only: a change to a stored skill straight into the store, as a later write (the reviewer's, Task 10's, included) leaves
    /// it: version <c>n + 1</c> holding the current content (or <paramref name="body"/>), made current on the head. The reviewer's own
    /// changes are seeded this way until the reviewer exists.
    /// </summary>
    public static async Task<SkillVersion> SeedChangeAsync(this MeshsteadFixture f, Guid skillId, SkillAuthor by,
        SkillChangeKind kind = SkillChangeKind.Patched, string? body = null, SkillEvidence evidence = SkillEvidence.Unstated,
        Guid[]? evidenceMessages = null, Guid? thread = null, Guid? turn = null, string? callId = null, Guid? person = null,
        DateTimeOffset? at = null)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var head = (await session.LoadAsync<Skill>(skillId))!;
        var current = (await session.LoadAsync<SkillVersion>(head.CurrentVersion))!;
        var when = at ?? DateTimeOffset.UtcNow;
        var version = new SkillVersion
        {
            Id = Guid.NewGuid(), SkillId = head.Id, OrgId = head.OrgId, Agent = head.Agent, Reach = head.Reach, Number = head.Version + 1,
            Kind = kind, By = by, Person = person, ThreadId = thread, TurnId = turn, CallId = callId, At = when, Name = head.Name,
            Description = head.Description, Body = body ?? current.Body, Files = [.. current.Files],
            Evidence = evidence, EvidenceMessages = [.. evidenceMessages ?? []],
        };
        head.Version = version.Number;
        head.CurrentVersion = version.Id;
        head.UpdatedAt = when;
        session.Update(head);
        session.Insert(version);
        await session.SaveChangesAsync();
        return version;
    }

    /// <summary>Test-only: changes a stored skill's head in place (its review mark), as a later write leaves it.</summary>
    public static async Task<Skill> UpdateSkillAsync(this MeshsteadFixture f, Guid skillId, Action<Skill> change)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        var head = (await session.LoadAsync<Skill>(skillId))!;
        change(head);
        session.Update(head);
        await session.SaveChangesAsync();
        return head;
    }

    /// <summary>Test-only: records that <paramref name="person"/> last read an agent's recent changes at <paramref name="seenAt"/> (Task 13 writes it).</summary>
    public static async Task SeenSkillChangesAsync(this MeshsteadFixture f, Guid person, string agent, DateTimeOffset seenAt)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Store(new Meshstead.Web.Skills.SkillDigestRead
        {
            Id = Meshstead.Web.Skills.SkillDigestRead.IdFor(person, agent), PersonId = person, Agent = agent, SeenAt = seenAt,
        });
        await session.SaveChangesAsync();
    }

    /// <summary>
    /// A call of <paramref name="tool"/> by the agent in <paramref name="room"/>, heard by <paramref name="audience"/> (the first is the
    /// speaker), as the agent module sends it, started by <paramref name="initiatedBy"/> (null: the speaker's message). <paramref name="args"/>
    /// is sent as it is when it is a string, else as its JSON.
    /// </summary>
    public static ExecuteTool SkillCall(this SkillWorld w, string tool, object args, Guid room, Guid[] audience, Guid? thread = null,
        Guid? turn = null, string callId = "call_1",
        List<Initiator>? initiatedBy = null)
    {
        var t = turn ?? Guid.NewGuid();
        var wire = new TurnContextWire(w.Org, room, thread ?? Guid.NewGuid(), audience[0], [.. audience], SkillWorld.Agent, t, initiatedBy);
        return new ExecuteTool(wire.Thread, t, 1, new ToolCall(callId, tool, args as string ?? JsonSerializer.Serialize(args)), wire,
            DateTimeOffset.UtcNow.AddMinutes(1));
    }

    /// <summary>Every skill head in the store, deleted ones included.</summary>
    public static async Task<List<Skill>> AllSkillsAsync(this MeshsteadFixture f)
    {
        await using var q = f.Query();
        return [.. await q.Query<Skill>().ToListAsync()];
    }

    /// <summary>Every skill version in the store (of <paramref name="skill"/> only, when given), by number.</summary>
    public static async Task<List<SkillVersion>> AllSkillVersionsAsync(this MeshsteadFixture f, Guid? skill = null)
    {
        await using var q = f.Query();
        var all = await q.Query<SkillVersion>().ToListAsync();
        return [.. all.Where(v => skill is null || v.SkillId == skill).OrderBy(v => v.Number)];
    }

    public static SkillUse Use(Guid org, string agent, Guid room, params Guid[] audience) =>
        new(new OrgId(org), new AgentId(agent), new RoomId(room), audience.Select(p => new PersonId(p)).ToHashSet());

    /// <summary>The index as a conversation sees it: a query session and the org as it is now, as the prompt build reads them.</summary>
    public static async Task<IReadOnlyList<SkillIndexLine>> SkillIndexAsync(this MeshsteadFixture f, SkillUse use, IBundledSkills? bundled = null)
    {
        await using var q = f.Query();
        var org = await new MartenOrgSnapshotSource(q).GetAsync(use.Org, CancellationToken.None);
        return (await SkillStore.IndexAsync(q, bundled ?? new NoBundledSkills(), use, org, CancellationToken.None)).Lines;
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
        new(session, new MartenOrgSnapshotSource(session), bundled ?? new NoBundledSkills(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SkillStore>.Instance);
}
