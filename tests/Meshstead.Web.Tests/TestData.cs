using System.Net.Http.Json;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

public sealed record SetupResult(Guid PersonId, string InviteCode);
public sealed record PersonCreated(Guid PersonId, string InviteCode);

/// <summary>Builds orgs and people through the public API, the same way a user would.</summary>
public static class TestData
{
    public static async Task<SetupResult> SetupOrgAsync(this MeshsteadFixture f, string admin = "Jeff", string org = "Johnsons")
    {
        var result = await f.Host.Scenario(s =>
        {
            s.Post.Json(new { token = MeshsteadFixture.SetupToken, orgName = org, adminDisplayName = admin }).ToUrl("/api/setup");
            s.StatusCodeShouldBe(201);
        });
        return (await result.ReadAsJsonAsync<SetupResult>())!;
    }

    /// <summary>
    /// Adds a person to <paramref name="adminId"/>'s org through <c>POST /api/people</c>, with their first invite. A guest can no
    /// longer be added through the API (remove-guests Task 1); tests that still exercise guest rules store one directly until Task 4
    /// removes them: the same person and invite the route writes, stamped by the fixture's clock.
    /// </summary>
    public static async Task<PersonCreated> AddPersonAsync(this MeshsteadFixture f, Guid adminId, string displayName, OrgRole role = OrgRole.Member)
    {
        if (role == OrgRole.Guest)
        {
            await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
            var admin = (await session.LoadAsync<Person>(adminId))!;
            var now = f.Clock.GetUtcNow();
            var guest = new Person { Id = Guid.NewGuid(), OrgId = admin.OrgId, DisplayName = displayName.Trim(), Role = role, CreatedAt = now };
            var invite = Invite.Issue(guest.Id, now);
            session.Insert(guest);
            session.Insert(invite);
            await session.SaveChangesAsync();
            return new PersonCreated(guest.Id, invite.Id);
        }

        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(adminId);
            s.Post.Json(new { displayName, role = role.ToString() }).ToUrl("/api/people");
            s.StatusCodeShouldBe(201);
        });
        return (await result.ReadAsJsonAsync<PersonCreated>())!;
    }

    /// <summary>
    /// Test-only, until a job's run posts it (scheduling S1, Task 4): appends job <paramref name="job"/>'s message to the
    /// thread, as acting for <paramref name="owner"/>, with a queued turn for <paramref name="agent"/>, as a post does, then
    /// sends <see cref="RunTurn"/> and waits for everything it sets going. A part other than the trigger is appended the same
    /// way, so a test can see that it starts no turn. Returns the message's id.
    /// </summary>
    public static async Task<Guid> PostJobTriggerAsync(this MeshsteadFixture f, Guid thread, Guid owner, Guid job, string text,
        string name = "Weekly summary", JobPart part = JobPart.Trigger, string agent = "jules")
    {
        var id = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var chat = (await session.LoadAsync<ConversationThread>(thread))!;
            session.Events.Append(thread,
                new MessagePosted(id, thread, chat.RoomId, chat.OrgId, AuthorKind.Job, job.ToString(), text, $"room:{chat.RoomId}", [], [], false,
                    DateTimeOffset.UtcNow, null, Job: new JobPost(part, owner, name)),
                new TurnQueued(TurnIds.ForTrigger(id, agent).Value, agent, id, TurnMode.Required));
            await session.SaveChangesAsync();
        }
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).SendMessageAndWaitAsync(new RunTurn(thread, id, agent));
        return id;
    }

    /// <summary>
    /// Test-only, until a job's run posts it (scheduling S1, Tasks 4 and 6): appends job <paramref name="job"/>'s message to the
    /// thread, as acting for <paramref name="owner"/>, and nothing else: no turn is queued or sent, as for a post a job makes with
    /// no model. A null <paramref name="part"/> leaves the message with no <see cref="JobPost"/> at all. Returns the message's id.
    /// </summary>
    public static async Task<Guid> SeedJobPostAsync(this MeshsteadFixture f, Guid thread, Guid owner, Guid job, string text,
        JobPart? part = JobPart.Output, string name = "Page check")
    {
        var id = Guid.NewGuid();
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var chat = (await session.LoadAsync<ConversationThread>(thread))!;
        session.Events.Append(thread,
            new MessagePosted(id, thread, chat.RoomId, chat.OrgId, AuthorKind.Job, job.ToString(), text, $"room:{chat.RoomId}", [], [], false,
                DateTimeOffset.UtcNow, null, Job: part is { } p ? new JobPost(p, owner, name) : null));
        await session.SaveChangesAsync();
        return id;
    }

    public static IQuerySession Query(this MeshsteadFixture f) =>
        f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
}
