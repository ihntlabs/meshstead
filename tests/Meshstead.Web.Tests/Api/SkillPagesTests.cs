using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// What people read of an agent's skills: the list, one skill and its history, one version, recent changes with what is ready to
/// share and what stays where it is, the chat's notices after a reload, and the unread counts. Each answers only what the reader
/// may see (<see cref="SkillReach.Visible"/>); an admin is told how many of an agent's skills are in places they are not in, never where, whose or what.
/// </summary>
[Collection("meshstead")]
public class SkillPagesTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Agent = SkillWorld.Agent;

    // ---- the wire ----

    private sealed record Reply(int Status, string Body)
    {
        public JsonElement Json
        {
            get
            {
                using var doc = JsonDocument.Parse(Body);
                return doc.RootElement.Clone();
            }
        }
    }

    private async Task<Reply> GetAsync(Guid person, string url)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Get.Url(url);
            s.IgnoreStatusCode();
        });
        return new Reply(result.Context.Response.StatusCode, await result.ReadAsTextAsync());
    }

    private async Task<JsonElement> OkAsync(Guid person, string url)
    {
        var reply = await GetAsync(person, url);
        reply.Status.ShouldBe(200, $"{url}: {reply.Body}");
        return reply.Json;
    }

    private Task<JsonElement> ListAsync(Guid person) => OkAsync(person, $"/api/agents/{Agent}/skills");

    private Task<JsonElement> ChangesAsync(Guid person, string query = "") => OkAsync(person, $"/api/agents/{Agent}/skills/changes{query}");

    private static async Task ShouldBeNotFoundAsync(Task<Reply> request, string because)
    {
        var reply = await request;
        reply.Status.ShouldBe(404, because);
        reply.Body.ShouldBe(ProblemBodies.NotFound, because + ": the fixed RFC body, nothing about the skill");
    }

    private static string?[] Names(JsonElement rows) => [.. rows.EnumerateArray().Select(r => r.GetProperty("name").GetString())];

    private static JsonElement Row(JsonElement rows, string name) =>
        rows.EnumerateArray().Single(r => r.GetProperty("name").GetString() == name);

    private static JsonElement Change(JsonElement changes, Guid changeId) =>
        changes.GetProperty("changes").EnumerateArray().Single(r => r.GetProperty("changeId").GetGuid() == changeId);

    private static int Unread(JsonElement changes) => changes.GetProperty("unread").GetInt32();

    // ---- the store, as a tool call would write ----

    private static SkillWrite Write(SkillWorld w, Guid room, params Guid[] audience) =>
        new(Use(w.Org, Agent, room, audience), SkillAuthor.Agent, new PersonId(audience[0]), new ThreadId(Guid.NewGuid()),
            new TurnId(Guid.NewGuid()), "call_1", [], ReadPrivate: false);

    private async Task<SkillOutcome> WithStoreAsync(Func<SkillStore, Task<SkillOutcome>> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var outcome = await act(scope.ServiceProvider.GetRequiredService<SkillStore>());
        outcome.Result.ShouldBe(SkillResult.Done, outcome.Message);
        return outcome;
    }

    // ---- the list ----

    [Fact]
    public async Task people_see_their_own_and_their_rooms_skills()
    {
        var w = await f.SkillWorldAsync();
        // A shared room member A is not in.
        var bRoom = await f.CreateSharedRoomAsync(w.Admin, "B's room", [w.MemberB], [Agent]);
        var own = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-private-steps", "1. A.", privateTo: w.MemberA);
        var room = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.Shared), "shared-steps", "1. Shared.");
        var agents = await f.SeedSkillAsync(w.Org, Agent, "agent", "agent-steps", "1. Everyone.");
        var bPrivate = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateB), "b-private-steps", "1. B.", privateTo: w.MemberB);
        var bOnly = await f.SeedSkillAsync(w.Org, Agent, ReachOf(bRoom), "b-room-steps", "1. B's room.");

        var list = await GetAsync(w.MemberA, $"/api/agents/{Agent}/skills");

        list.Status.ShouldBe(200);
        var rows = list.Json.GetProperty("skills");
        Names(rows).ShouldBe(["a-private-steps", "agent-steps", "shared-steps"]);
        list.Body.ShouldNotContain("b-private-steps");
        list.Body.ShouldNotContain("b-room-steps");
        list.Json.GetProperty("hiddenCount").GetInt32().ShouldBe(0, "a member is told nothing of what they may not see");

        // Where each can be used, and what the reader may do with it.
        var a = Row(rows, "a-private-steps");
        (a.GetProperty("reach").GetString(), a.GetProperty("roomId").GetGuid(), a.GetProperty("private").GetBoolean()).ShouldBe(("room", w.PrivateA, true));
        (a.GetProperty("canShare").GetBoolean(), a.GetProperty("canDelete").GetBoolean()).ShouldBe((true, true), "the person shares and deletes their own");
        var s = Row(rows, "shared-steps");
        (s.GetProperty("reach").GetString(), s.GetProperty("roomName").GetString(), s.GetProperty("private").GetBoolean()).ShouldBe(("room", "Shared", false));
        (s.GetProperty("canShare").GetBoolean(), s.GetProperty("canDelete").GetBoolean()).ShouldBe((false, true), "a member of a room they do not own");
        var g = Row(rows, "agent-steps");
        (g.GetProperty("reach").GetString(), g.GetProperty("roomId").ValueKind).ShouldBe(("agent", JsonValueKind.Null));
        (g.GetProperty("canShare").GetBoolean(), g.GetProperty("canDelete").GetBoolean()).ShouldBe((false, false), "only an admin deletes the agent's own");

        foreach (var hidden in new[] { bPrivate, bOnly })
            await ShouldBeNotFoundAsync(GetAsync(w.MemberA, $"/api/skills/{hidden.Id}"), hidden.Name);
        // Control: each of the reader's own opens, and member B lists the two that A may not see.
        foreach (var seen in new[] { own, room, agents })
            (await GetAsync(w.MemberA, $"/api/skills/{seen.Id}")).Status.ShouldBe(200, seen.Name);
        Names((await ListAsync(w.MemberB)).GetProperty("skills")).ShouldBe(["agent-steps", "b-private-steps", "b-room-steps", "shared-steps"]);
    }

    // What the two admin-total tests share: member A's room (with member B and a second admin in it; the first admin is not), two
    // skills in it, one in member B's private chats, and one in a room being deleted.
    private sealed record Outside(SkillWorld World, Guid Room, Guid Going, Guid OtherAdmin, Skill One, Skill Two);

    private async Task<Outside> SeedOutsideAsync()
    {
        var w = await f.SkillWorldAsync();
        var otherAdmin = (await f.AddPersonAsync(w.Admin, "Other admin", OrgRole.Admin)).PersonId;
        var room = await f.CreateSharedRoomAsync(w.MemberA, "Members' room", [w.MemberB, otherAdmin], [Agent]);
        var one = await f.SeedSkillAsync(w.Org, Agent, ReachOf(room), "quokka-ledger", "1. Open the walnut vault.", description: "tangerine lighthouse");
        var two = await f.SeedSkillAsync(w.Org, Agent, ReachOf(room), "otter-ledger", "1. Climb to the hazel attic.", description: "copper kettle");
        await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateB), "b-private-steps", "1. Down to the pecan cellar.", privateTo: w.MemberB);
        // A room being deleted: what it kept is counted nowhere.
        var going = await f.CreateSharedRoomAsync(w.MemberA, "Going room", [w.MemberB], [Agent]);
        await f.SeedSkillAsync(w.Org, Agent, ReachOf(going), "going-steps", "1. Gone soon.");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var room_ = (await s.LoadAsync<Room>(going))!;
            room_.DeletingAt = DateTimeOffset.UtcNow;
            s.Store(room_);
            await s.SaveChangesAsync();
        }
        return new Outside(w, room, going, otherAdmin, one, two);
    }

    [Fact]
    public async Task an_admin_outside_a_room_is_told_one_total_and_nothing_per_room()
    {
        var o = await SeedOutsideAsync();
        var w = o.World;
        string[] markers = ["quokka-ledger", "otter-ledger", "tangerine lighthouse", "copper kettle", "walnut vault", "hazel attic", "b-private-steps",
            "pecan cellar", "going-steps", "Members", "Going room", "Member B"];

        var list = await GetAsync(w.Admin, $"/api/agents/{Agent}/skills");

        list.Status.ShouldBe(200);
        list.Json.GetProperty("skills").GetArrayLength().ShouldBe(0, "none of the skills is in a room the admin is in");
        // Two in the members' room and one in member B's private chats; the room being deleted is not counted.
        list.Json.GetProperty("hiddenCount").GetInt32().ShouldBe(3);
        list.Json.EnumerateObject().Select(p => p.Name).ShouldBe(["skills", "hiddenCount", "bundled"], "no per-room list and no change time");
        foreach (var marker in markers) list.Body.ShouldNotContain(marker);
        foreach (var id in new[] { o.Room, w.PrivateB, o.Going })
            list.Body.ShouldNotContain(id.ToString(), Case.Insensitive, "not the id of a room either");
        await ShouldBeNotFoundAsync(GetAsync(w.Admin, $"/api/skills/{o.One.Id}"), "an admin outside the room");
        await ShouldBeNotFoundAsync(GetAsync(w.Admin, $"/api/skills/{o.Two.Id}/versions/1"), "an admin outside the room");
    }

    [Fact]
    public async Task an_admin_in_the_room_is_told_the_total_of_the_rest_and_a_member_is_told_none()
    {
        var o = await SeedOutsideAsync();
        // Control: an admin who is in the room lists both, and is still told how many member B's private chat has (the room being deleted
        // is not counted).
        var inside = await ListAsync(o.OtherAdmin);
        Names(inside.GetProperty("skills")).ShouldBe(["otter-ledger", "quokka-ledger"]);
        inside.GetProperty("hiddenCount").GetInt32().ShouldBe(1);
        // A member is never told even that much: member A is in the room and not in member B's private chats.
        (await ListAsync(o.World.MemberA)).GetProperty("hiddenCount").GetInt32().ShouldBe(0);
        // Nor is a member in none of the rooms (the route is open to any person of the org).
        (await ListAsync(o.World.Guest)).GetProperty("hiddenCount").GetInt32().ShouldBe(0, "nor is a member in no room");
    }

    [Fact]
    public async Task an_admin_is_counted_what_a_tag_rule_hides_in_a_room_they_are_in()
    {
        var w = await f.SkillWorldAsync();
        // The admin's own room, with member A; a rule shows "secret" to member A alone.
        var adminsRoom = await f.CreateSharedRoomAsync(w.Admin, "Admin's room", [w.MemberA], [Agent]);
        await f.TagRuleAsync(w.Admin, "secret", w.MemberA);
        await f.SeedSkillAsync(w.Org, Agent, ReachOf(adminsRoom), "hush-steps", "1. Hush.", description: "quiet lantern", tags: ["secret"]);
        await f.SeedSkillAsync(w.Org, Agent, ReachOf(adminsRoom), "open-steps", "1. Open.");
        // The agent's own skill the rule hides is not counted: only skills of rooms are.
        await f.SeedSkillAsync(w.Org, Agent, "agent", "hush-own-steps", "1. Hush.", description: "quiet harbour", tags: ["secret"]);

        var list = await GetAsync(w.Admin, $"/api/agents/{Agent}/skills");

        // Decided (Task 8 review 1, M1): an admin is told how many a room holds that they may not see, in a room they are in as well.
        Names(list.Json.GetProperty("skills")).ShouldBe(["open-steps"]);
        list.Json.GetProperty("hiddenCount").GetInt32().ShouldBe(1);
        list.Body.ShouldNotContain("hush-steps");
        list.Body.ShouldNotContain("quiet lantern");
        list.Body.ShouldNotContain("hush-own-steps");
        list.Body.ShouldNotContain("quiet harbour");
        // A member off the rule in the same room is told nothing of it.
        var b = await f.CreateSharedRoomAsync(w.Admin, "B's room", [w.MemberB], [Agent]);
        await f.SeedSkillAsync(w.Org, Agent, ReachOf(b), "b-hush-steps", "1. Hush.", tags: ["secret"]);
        (await ListAsync(w.MemberB)).GetProperty("hiddenCount").GetInt32().ShouldBe(0);
    }

    [Fact]
    public async Task an_agent_of_another_org_and_an_agent_that_does_not_exist_read_alike()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedSkillAsync(w.Org, Agent, "agent", "agent-steps", "1. Everyone.");
        // A person of another org (a second org cannot be set up through the API), signed in as anyone is.
        var stranger = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new Person { Id = stranger, OrgId = Guid.NewGuid(), Role = OrgRole.Admin, DisplayName = "Stranger" });
            await s.SaveChangesAsync();
        }

        foreach (var path in new[] { "skills", "skills/changes" })
        {
            var elsewhere = await GetAsync(stranger, $"/api/agents/{Agent}/{path}");
            var nowhere = await GetAsync(stranger, $"/api/agents/no-such-agent/{path}");
            (elsewhere.Status, elsewhere.Body).ShouldBe((404, ProblemBodies.NotFound), path);
            (nowhere.Status, nowhere.Body).ShouldBe((elsewhere.Status, elsewhere.Body), path);
            // Control: someone of the agent's own org reads it.
            (await GetAsync(w.MemberA, $"/api/agents/{Agent}/{path}")).Status.ShouldBe(200, path);
        }
        (await OkAsync(stranger, "/api/skills/unread")).GetArrayLength().ShouldBe(0, "no agent of the stranger's org");
        (await OkAsync(w.MemberA, "/api/skills/unread")).EnumerateArray().Select(u => u.GetProperty("agent").GetString()).ShouldBe([Agent]);
    }

    // ---- one skill, its history and a version ----

    [Fact]
    public async Task history_carries_no_content_and_a_version_is_read_only_by_someone_who_may_see_the_skill()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var skill = (await WithStoreAsync(s => s.CreateAsync(write, "vault-steps", "Vault steps", "Marker one: walnut.", CancellationToken.None))).Skill!;
        await WithStoreAsync(s => s.PatchAsync(write, "vault-steps", null, null, "Marker two: hazel.", null, null, CancellationToken.None));
        await WithStoreAsync(s => s.WriteFileAsync(write, "vault-steps", "references/map.md", "Marker file: pecan.", CancellationToken.None));
        await WithStoreAsync(s => s.SplitAsync(write, "vault-steps", "Marker four: general.", "Marker note: attic.", CancellationToken.None));
        string[] earlier = ["Marker one", "Marker two"];

        var page = await GetAsync(w.MemberA, $"/api/skills/{skill.Id}");

        page.Status.ShouldBe(200);
        var json = page.Json;
        (json.GetProperty("body").GetString(), json.GetProperty("note").GetString()).ShouldBe(("Marker four: general.", "Marker note: attic."));
        json.GetProperty("files").EnumerateArray().Select(x => (x.GetProperty("path").GetString(), x.GetProperty("bytes").GetInt64()))
            .ShouldBe([("references/map.md", "Marker file: pecan.".Length)]);
        var history = json.GetProperty("history");
        history.EnumerateArray().Select(h => h.GetProperty("number").GetInt32()).ShouldBe([4, 3, 2, 1], "newest first");
        history.EnumerateArray().Select(h => h.GetProperty("kind").GetString()).ShouldBe(["Split", "FileWritten", "Patched", "Created"]);
        var historyText = history.GetRawText();
        foreach (var marker in new[] { "Marker one", "Marker two", "Marker four", "Marker note", "Marker file" }) historyText.ShouldNotContain(marker);
        foreach (var marker in earlier) page.Body.ShouldNotContain(marker, Case.Sensitive, "an earlier version's content is read only by asking for it");
        page.Body.ShouldNotContain("Marker file", Case.Sensitive, "a file is listed by path and size; its text is read with its version");

        // A version, by number, for someone who may see the skill.
        var first = await OkAsync(w.MemberA, $"/api/skills/{skill.Id}/versions/1");
        (first.GetProperty("number").GetInt32(), first.GetProperty("name").GetString(), first.GetProperty("body").GetString())
            .ShouldBe((1, "vault-steps", "Marker one: walnut."));
        var last = await OkAsync(w.MemberA, $"/api/skills/{skill.Id}/versions/4");
        last.GetProperty("note").GetString().ShouldBe("Marker note: attic.");
        last.GetProperty("files").EnumerateArray().Single().GetProperty("text").GetString().ShouldBe("Marker file: pecan.");

        // Nobody else: another member, an admin outside the room, a member in no room. A number the skill never had, and an id of nothing, alike.
        foreach (var other in new[] { w.MemberB, w.Admin, w.Guest })
        {
            await ShouldBeNotFoundAsync(GetAsync(other, $"/api/skills/{skill.Id}"), "the page, for someone outside the room");
            await ShouldBeNotFoundAsync(GetAsync(other, $"/api/skills/{skill.Id}/versions/1"), "a version, for someone outside the room");
        }
        await ShouldBeNotFoundAsync(GetAsync(w.MemberA, $"/api/skills/{skill.Id}/versions/9"), "a number it never had");
        await ShouldBeNotFoundAsync(GetAsync(w.MemberA, $"/api/skills/{Guid.NewGuid()}/versions/1"), "an id of nothing");
    }

    [Fact]
    public async Task the_page_says_what_was_found()
    {
        var w = await f.SkillWorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.Shared), "mail-steps", "1. Mail bob@example.com.", note: "Ask Member B.");

        var found = (await OkAsync(w.MemberA, $"/api/skills/{skill.Id}")).GetProperty("found").EnumerateArray()
            .Select(x => (x.GetProperty("kind").GetString(), x.GetProperty("place").GetString(), x.GetProperty("text").GetString()));

        found.ShouldBe([("an email address", "body", "bob@example.com"), ("a person's name", "note", "Member B")]);
    }

    [Fact]
    public async Task a_note_someone_may_not_read_gives_no_matches()
    {
        var w = await f.SkillWorldAsync();
        // As another path could leave it: an agent's own skill never shows a note.
        var skill = await f.SeedSkillAsync(w.Org, Agent, "agent", "shared-steps", "the steps", note: "Mail marker@example.com.");

        (await GetAsync(w.MemberA, $"/api/skills/{skill.Id}")).Body.ShouldNotContain("marker@example.com");
    }

    [Fact]
    public async Task a_skill_the_name_rule_now_clears_no_longer_stays()
    {
        var w = await f.SkillWorldAsync();
        await f.AddPersonAsync(w.Admin, "Test Tester");
        var cleared = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "backup-steps", "Then test a restore.", privateTo: w.MemberA);
        var named = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "named-steps", "Ask Tester.", privateTo: w.MemberA);
        foreach (var skill in new[] { cleared, named })
            await f.UpdateSkillAsync(skill.Id, s => (s.FindingKinds, s.ReviewedAt) = ([SpecificKind.PersonName], DateTimeOffset.UtcNow));

        var changes = await ChangesAsync(w.MemberA);

        changes.GetProperty("ready").EnumerateArray().Select(r => r.GetProperty("name").GetString()).ShouldBe(["backup-steps"]);
        changes.GetProperty("stays").EnumerateArray().Select(r => r.GetProperty("name").GetString()).ShouldBe(["named-steps"]);
    }

    [Fact]
    public async Task a_note_is_shown_only_to_people_in_the_skills_own_room()
    {
        var w = await f.SkillWorldAsync();
        // An agent's own skill has no room for a note to be shown in (one stored on it, as another path could leave it, is never shown).
        var agents = await f.SeedSkillAsync(w.Org, Agent, "agent", "shared-steps", "the shared steps", note: "Note marker: the shared attic.");
        var mine = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "own-steps", "my steps", note: "Note marker: my attic.", privateTo: w.MemberA);

        foreach (var reader in new[] { w.MemberA, w.Admin })
        {
            var page = await GetAsync(reader, $"/api/skills/{agents.Id}");
            page.Status.ShouldBe(200);
            (page.Json.GetProperty("body").GetString(), page.Json.GetProperty("note").GetString()).ShouldBe(("the shared steps", ""));
            var version = await GetAsync(reader, $"/api/skills/{agents.Id}/versions/1");
            version.Json.GetProperty("note").GetString().ShouldBe("");
            page.Body.ShouldNotContain("Note marker");
            version.Body.ShouldNotContain("Note marker");
        }
        // Control: in its own room, the note is shown on the page and on the version.
        (await OkAsync(w.MemberA, $"/api/skills/{mine.Id}")).GetProperty("note").GetString().ShouldBe("Note marker: my attic.");
        (await OkAsync(w.MemberA, $"/api/skills/{mine.Id}/versions/1")).GetProperty("note").GetString().ShouldBe("Note marker: my attic.");
    }

    // ---- recent changes ----

    [Fact]
    public async Task recent_changes_list_what_the_viewer_may_see_with_an_unread_count()
    {
        var w = await f.SkillWorldAsync();
        var now = DateTimeOffset.UtcNow;
        var aSkill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA, createdAt: now.AddHours(-4));
        var first = await f.SeedChangeAsync(aSkill.Id, SkillAuthor.Reviewer, at: now.AddHours(-3));
        var second = await f.SeedChangeAsync(aSkill.Id, SkillAuthor.Reviewer, at: now.AddHours(-2));
        var agents = await f.SeedChangeAsync(aSkill.Id, SkillAuthor.Agent, at: now.AddHours(-1), person: w.MemberA);
        // Member B's own skill, changed by the agent: B's list is not empty, it just holds none of A's.
        var bSkill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateB), "b-steps", "1. B.", privateTo: w.MemberB, createdAt: now.AddHours(-4));
        await f.SeedChangeAsync(bSkill.Id, SkillAuthor.Agent, at: now.AddHours(-1));

        var mine = await ChangesAsync(w.MemberA);

        mine.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("changeId").GetGuid())
            .ShouldBe([agents.Id, second.Id, first.Id, aSkill.CurrentVersion], "newest first");
        var row = Change(mine, second.Id);
        (row.GetProperty("skillId").GetGuid(), row.GetProperty("name").GetString(), row.GetProperty("kind").GetString(), row.GetProperty("by").GetString(),
            row.GetProperty("number").GetInt32(), row.GetProperty("undone").GetBoolean()).ShouldBe((aSkill.Id, "a-steps", "Patched", "Reviewer", 3, false));
        Change(mine, agents.Id).GetProperty("personName").GetString().ShouldBe("Member A");
        Unread(mine).ShouldBe(2, "the reviewer's two changes; the agent's in-turn one was noticed in its turn");
        mine.GetProperty("seenAt").ValueKind.ShouldBe(JsonValueKind.Null);
        mine.GetRawText().ShouldNotContain("b-steps");

        // Another member's view of the same agent: their own changes, and nothing to read of A's.
        var theirs = await ChangesAsync(w.MemberB);
        theirs.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("skillId").GetGuid()).Distinct().ShouldBe([bSkill.Id]);
        Unread(theirs).ShouldBe(0);
        theirs.GetRawText().ShouldNotContain("a-steps");

        // Read up to between the two reviewer changes: one is left.
        await f.SeenSkillChangesAsync(w.MemberA, Agent, now.AddMinutes(-150));
        var later = await ChangesAsync(w.MemberA);
        Unread(later).ShouldBe(1);
        later.GetProperty("seenAt").GetDateTimeOffset().ShouldBe(now.AddMinutes(-150), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task recent_changes_cover_the_days_asked_for_and_the_unread_count_does_not_depend_on_them()
    {
        var w = await f.SkillWorldAsync();
        var now = DateTimeOffset.UtcNow;
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA, createdAt: now.AddDays(-50));
        var old = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, at: now.AddDays(-40));
        var tenDays = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, at: now.AddDays(-10));
        var twoDays = await f.SeedChangeAsync(skill.Id, SkillAuthor.Agent, at: now.AddDays(-2));
        var halfADay = await f.SeedChangeAsync(skill.Id, SkillAuthor.Agent, at: now.AddHours(-12));

        static Guid[] Ids(JsonElement view) => [.. view.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("changeId").GetGuid())];

        var week = await ChangesAsync(w.MemberA);
        Ids(week).ShouldBe([halfADay.Id, twoDays.Id], "seven days by default");
        Unread(week).ShouldBe(1, "the reviewer's change of ten days ago is unread, whichever days are shown; the one of forty days ago is past the digest");
        Ids(await ChangesAsync(w.MemberA, "?days=30")).ShouldBe([halfADay.Id, twoDays.Id, tenDays.Id]);
        Ids(await ChangesAsync(w.MemberA, "?days=99")).ShouldBe([halfADay.Id, twoDays.Id, tenDays.Id], "at most thirty days");
        Ids(await ChangesAsync(w.MemberA, "?days=0")).ShouldBe([halfADay.Id], "at least one day");
        Ids(await ChangesAsync(w.MemberA, "?days=3")).ShouldBe([halfADay.Id, twoDays.Id]);
        Ids(await ChangesAsync(w.MemberA, "?days=30")).ShouldNotContain(old.Id);
    }

    [Fact]
    public async Task a_reviewed_clean_skill_is_offered_to_its_owner_to_share_and_a_flagged_one_says_why()
    {
        var w = await f.SkillWorldAsync();
        // Member A's room, with member B in it: A owns it.
        var room = await f.CreateSharedRoomAsync(w.MemberA, "A's room", [w.MemberB], [Agent]);
        var clean = await f.SeedSkillAsync(w.Org, Agent, ReachOf(room), "clean-steps", "1. Build.");
        var noted = await f.SeedSkillAsync(w.Org, Agent, ReachOf(room), "noted-steps", "1. Build.", note: "The attic.");
        var flagged = await f.SeedSkillAsync(w.Org, Agent, ReachOf(room), "flagged-steps", "1. Mail it.");
        await f.UpdateSkillAsync(flagged.Id, s => s.FindingKinds = [SpecificKind.Email]);
        var own = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "own-steps", "1. Mine.", privateTo: w.MemberA);

        // Before the reviewer has looked at them, nothing is offered and nothing is said.
        foreach (var person in new[] { w.MemberA, w.MemberB })
        {
            var before = await ChangesAsync(person);
            before.GetProperty("ready").GetArrayLength().ShouldBe(0, "nothing is offered before a review");
            before.GetProperty("stays").GetArrayLength().ShouldBe(0, "nothing is said before a review");
        }

        var reviewedAt = DateTimeOffset.UtcNow;
        foreach (var skill in new[] { clean, noted, flagged, own }) await f.UpdateSkillAsync(skill.Id, s => s.ReviewedAt = reviewedAt);

        var owner = await ChangesAsync(w.MemberA);
        owner.GetProperty("ready").EnumerateArray().Select(r => (r.GetProperty("skillId").GetGuid(), r.GetProperty("name").GetString(), r.GetProperty("version").GetInt32()))
            .ShouldBe([(clean.Id, "clean-steps", 1), (own.Id, "own-steps", 1)], "the clean ones it may share, by name; never one with a note");
        var stays = owner.GetProperty("stays").EnumerateArray().ShouldHaveSingleItem();
        (stays.GetProperty("skillId").GetGuid(), stays.GetProperty("name").GetString(), stays.GetProperty("holds").GetString())
            .ShouldBe((flagged.Id, "flagged-steps", "an email address"));
        $"{stays.GetProperty("name").GetString()} stays in this conversation: it holds {stays.GetProperty("holds").GetString()}."
            .ShouldEndWith("it holds an email address.");
        Unread(owner).ShouldBe(3, "two ready and one that stays, all reviewed since the owner last looked (never)");

        // Another member of the same room, who does not own it: nothing to share; the flagged one is said to them too.
        var member = await ChangesAsync(w.MemberB);
        member.GetProperty("ready").GetArrayLength().ShouldBe(0, "only the room's owner (or an admin in it) may share its skills");
        member.GetProperty("stays").EnumerateArray().Select(r => r.GetProperty("skillId").GetGuid()).ShouldBe([flagged.Id]);
    }

    [Fact]
    public async Task a_shared_and_unchanged_skill_is_not_offered_again()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var skill = (await WithStoreAsync(s => s.CreateAsync(write, "own-steps", "My steps", "1. Mine.", CancellationToken.None))).Skill!;
        await f.UpdateSkillAsync(skill.Id, s => s.ReviewedAt = DateTimeOffset.UtcNow);
        async Task<(Guid, int)[]> ReadyAsync() =>
            [.. (await ChangesAsync(w.MemberA)).GetProperty("ready").EnumerateArray().Select(r => (r.GetProperty("skillId").GetGuid(), r.GetProperty("version").GetInt32()))];
        async Task<Guid> ShareAsync(int version)
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Json(new { version }).ToUrl($"/api/skills/{skill.Id}/share"); s.StatusCodeShouldBe(200); });
            using var doc = JsonDocument.Parse(await r.ReadAsTextAsync());
            return doc.RootElement.GetProperty("skillId").GetGuid();
        }

        (await ReadyAsync()).ShouldBe([(skill.Id, 1)], "control: reviewed and clean, it is offered");
        var shared = await ShareAsync(1);
        (await ReadyAsync()).ShouldBeEmpty("shared as it is");

        await WithStoreAsync(s => s.PatchAsync(write, "own-steps", null, null, "1. Mine, better.", null, null, CancellationToken.None));
        (await ReadyAsync()).ShouldBeEmpty("no review has seen what it holds now");
        await f.UpdateSkillAsync(skill.Id, s => s.ReviewedAt = DateTimeOffset.UtcNow);
        (await ReadyAsync()).ShouldBe([(skill.Id, 2)], "changed since it was shared, and reviewed again");
        await ShareAsync(2);
        (await ReadyAsync()).ShouldBeEmpty("shared again as it is");

        // The share is undone: the agent's own skill holds the first version again, while the source still says it shared its second.
        var lastShare = (await f.AllSkillVersionsAsync(shared)).Last();
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Url($"/api/skill-changes/{lastShare.Id}/undo"); s.StatusCodeShouldBe(204); });
        await using (var q = f.Query())
            (await q.LoadAsync<Skill>(skill.Id))!.SharedVersion.ShouldBe(2, "control: the source's mark is stale (Ruling 33)");
        (await ReadyAsync()).ShouldBe([(skill.Id, 2)], "what the others use is not this version, whatever the mark says");

        // The list says which version was shared while the agent's own skill of the name is there, and nothing once it is gone.
        async Task<JsonElement> SharedVersionAsync() => (await ListAsync(w.MemberA)).GetProperty("skills").EnumerateArray()
            .Single(r => r.GetProperty("id").GetGuid() == skill.Id).GetProperty("sharedVersion");
        (await SharedVersionAsync()).GetInt32().ShouldBe(2);
        await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Delete.Url($"/api/skills/{shared}"); s.StatusCodeShouldBe(204); });
        (await SharedVersionAsync()).ValueKind.ShouldBe(JsonValueKind.Null, "the source's mark outlives the share; the list does not trust it");
        (await ReadyAsync()).ShouldBe([(skill.Id, 2)]);
    }

    // ---- the chat's notices ----

    [Fact]
    public async Task the_chats_notices_are_read_back_after_a_reload()
    {
        var w = await f.SkillWorldAsync();
        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);
        var turn = Guid.NewGuid();
        Guid[] audience = [w.MemberA, w.MemberB];
        var saved = new List<ToolExecuted>();
        foreach (var (name, call) in new[] { ("alpha-steps", "c1"), ("beta-steps", "c2") })
            saved.Add(await f.ExecutedListAsync(w.SkillCall(SkillTools.Manage,
                new { action = "create", name, description = "Steps", body = "1. Go." }, w.Shared, audience, thread: thread, turn: turn, callId: call)));
        saved.ShouldAllBe(s => s.Outcome == ToolOutcome.Succeeded);
        var versions = (await f.AllSkillVersionsAsync()).OrderBy(v => v.At).ToList();
        // The reviewer's later change, learned from this chat (it carries the chat's id), is listed in Recent changes, never as a notice
        // of the chat: no turn made it.
        await f.SeedChangeAsync(versions[1].SkillId, SkillAuthor.Reviewer, thread: thread);

        var notices = await OkAsync(w.MemberA, $"/api/threads/{thread}/skill-changes");

        var rows = notices.EnumerateArray().ToList();
        rows.Select(r => (r.GetProperty("changeId").GetGuid(), r.GetProperty("turnId").GetGuid(), r.GetProperty("callId").GetString(),
                r.GetProperty("name").GetString(), r.GetProperty("action").GetString(), r.GetProperty("undone").GetBoolean()))
            .ShouldBe([(versions[0].Id, turn, "c1", "alpha-steps", "saved", false), (versions[1].Id, turn, "c2", "beta-steps", "saved", false)], "oldest first");
        rows.ShouldAllBe(r => r.GetProperty("canUndo").GetBoolean(), "anyone in the room may undo its skill's change");

        // The first save is undone (the skill is removed): its notice is still there after a reload, marked undone.
        await f.Host.Scenario(s => { s.AsPerson(w.MemberB); s.Post.Url($"/api/skill-changes/{versions[0].Id}/undo"); s.StatusCodeShouldBe(204); });
        var after = (await OkAsync(w.MemberA, $"/api/threads/{thread}/skill-changes")).EnumerateArray().ToList();
        after.Select(r => (r.GetProperty("changeId").GetGuid(), r.GetProperty("undone").GetBoolean()))
            .ShouldBe([(versions[0].Id, true), (versions[1].Id, false)], "the undo is a person's, so it is no notice of the chat's");

        // Someone not in the chat's room is told it is not there.
        await ShouldBeNotFoundAsync(GetAsync(w.Guest, $"/api/threads/{thread}/skill-changes"), "a member outside the room");
        await ShouldBeNotFoundAsync(GetAsync(w.MemberA, $"/api/threads/{Guid.NewGuid()}/skill-changes"), "a chat that does not exist");
    }

    [Fact]
    public async Task a_removed_skill_is_listed_only_to_whoever_would_see_it_live()
    {
        var w = await f.SkillWorldAsync();
        // Behind a tag rule: a skill of the shared room that a rule shows to member A alone, changed in a turn of the room's chat, removed.
        await f.TagRuleAsync(w.Admin, "secret", w.MemberA);
        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);
        var hushed = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.Shared), "hush-steps", "1. Hush.", tags: ["secret"]);
        var inTurn = await f.SeedChangeAsync(hushed.Id, SkillAuthor.Agent, thread: thread, turn: Guid.NewGuid(), callId: "c1", person: w.MemberA);
        // In another room: a skill of member B's room (A is not in it), changed by the reviewer, removed.
        var bRoom = await f.CreateSharedRoomAsync(w.Admin, "B's room", [w.MemberB], [Agent]);
        var bOnly = await f.SeedSkillAsync(w.Org, Agent, ReachOf(bRoom), "b-room-steps", "1. B's room.");
        var reviewed = await f.SeedChangeAsync(bOnly.Id, SkillAuthor.Reviewer);
        foreach (var skill in new[] { hushed, bOnly }) await f.DeleteSkillAsync(skill);

        // Member B is off the rule: neither the chat's notices nor Recent changes name the removed skill.
        (await GetAsync(w.MemberB, $"/api/threads/{thread}/skill-changes")).ShouldBe(new Reply(200, "[]"));
        var bChanges = (await ChangesAsync(w.MemberB)).GetRawText();
        bChanges.ShouldNotContain("hush-steps");
        bChanges.ShouldNotContain(inTurn.Id.ToString());
        // Member A is not in B's room: Recent changes does not name its removed skill, nor count its change.
        var aChanges = await ChangesAsync(w.MemberA);
        aChanges.GetRawText().ShouldNotContain("b-room-steps");
        aChanges.GetRawText().ShouldNotContain(reviewed.Id.ToString());
        Unread(aChanges).ShouldBe(0);

        // Controls: whoever would see each one live is still shown its removal, with Undo.
        var notices = (await OkAsync(w.MemberA, $"/api/threads/{thread}/skill-changes")).EnumerateArray().ToList();
        notices.Select(n => (n.GetProperty("changeId").GetGuid(), n.GetProperty("canUndo").GetBoolean())).ShouldBe([(inTurn.Id, true)]);
        Change(aChanges, inTurn.Id).GetProperty("canUndo").GetBoolean().ShouldBeTrue();
        var theirs = await ChangesAsync(w.MemberB);
        Change(theirs, reviewed.Id).GetProperty("canUndo").GetBoolean().ShouldBeTrue();
        Unread(theirs).ShouldBe(1);
    }

    // ---- the unread counts ----

    [Fact]
    public async Task unread_counts_are_per_agent()
    {
        var w = await f.SkillWorldAsync();
        await f.CreateAgentAsync(w.Admin, SkillWorld.OtherAgent, displayName: "Other helper", soul: "# Other");
        var otherPrivate = await f.PrivateRoomAsync(w.MemberA, SkillWorld.OtherAgent);
        var mine = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);
        await f.SeedChangeAsync(mine.Id, SkillAuthor.Reviewer);
        await f.SeedChangeAsync(mine.Id, SkillAuthor.Reviewer);
        var other = await f.SeedSkillAsync(w.Org, SkillWorld.OtherAgent, ReachOf(otherPrivate), "a-other-steps", "1. A.", privateTo: w.MemberA);
        await f.SeedChangeAsync(other.Id, SkillAuthor.Reviewer);
        static (string?, string?, int)[] Counts(JsonElement unread) =>
            [.. unread.EnumerateArray().Select(u => (u.GetProperty("agent").GetString(), u.GetProperty("agentName").GetString(), u.GetProperty("count").GetInt32()))];

        Counts(await OkAsync(w.MemberA, "/api/skills/unread")).ShouldBe([(Agent, "Helper", 2), (SkillWorld.OtherAgent, "Other helper", 1)]);
        Counts(await OkAsync(w.MemberB, "/api/skills/unread")).ShouldBe([(Agent, "Helper", 0), (SkillWorld.OtherAgent, "Other helper", 0)],
            "every agent of the org, counting only what the reader may see");

        // Reading one agent's changes leaves the other's count as it was.
        await f.SeenSkillChangesAsync(w.MemberA, Agent, DateTimeOffset.UtcNow);
        Counts(await OkAsync(w.MemberA, "/api/skills/unread")).ShouldBe([(Agent, "Helper", 0), (SkillWorld.OtherAgent, "Other helper", 1)]);
        Unread(await ChangesAsync(w.MemberA)).ShouldBe(0, "the page and the badge count alike");
    }

    // ---- evidence: the tier, the cited line, a replaced correction ----

    [Fact]
    public async Task a_cited_line_is_shown_only_to_people_in_the_skills_room()
    {
        var w = await f.SkillWorldAsync();
        // Member A's room, A alone in it at first; member B joins after the review.
        var room = await f.CreateSharedRoomAsync(w.MemberA, "A's room", [w.MemberA], [Agent]);
        var thread = await f.StartThreadAsync(w.MemberA, room);
        var said = await f.SeedMessageAsync(thread, w.MemberA, "No: backups always go in backups/\nand only the last five are kept.");
        var tagged = await f.SeedMessageAsync(thread, w.MemberA, "Secret: the vault code is under the mat\nand nowhere else.", tags: ["secret"]);
        await f.TagRuleAsync(w.Admin, "secret", w.MemberA);
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(room), "backup-steps", "1. Back up.");
        var cites = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [said], thread: thread);
        var citesTagged = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [tagged], thread: thread);
        // A citation that did not count (the reviewer's own conclusion) shows no line, whoever reads it.
        var notCounted = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.AgentConclusion, evidenceMessages: [said], thread: thread);
        // A cited id is a message of the version's own chat: one of another chat (A's private one, which A may read) is never shown.
        var privateThread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        var elsewhere = await f.SeedMessageAsync(privateThread, w.MemberA, "Private: the spare key is in the blue pot.");
        var citesElsewhere = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [elsewhere], thread: thread);
        // A seeded agent's own skill with a cited line (no write path makes one): there is no room to be in, so nobody reads the line.
        var agents = await f.SeedSkillAsync(w.Org, Agent, "agent", "shared-steps", "1. Ship.");
        var agentsCites = await f.SeedChangeAsync(agents.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [said], thread: thread);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new[] { w.MemberA, w.MemberB }).ToUrl($"/api/rooms/{room}/people");
            s.StatusCodeShouldBe(204);
        });
        static string? Line(JsonElement view, Guid change) => Change(view, change).GetProperty("citedLine").GetString();

        var writer = await ChangesAsync(w.MemberA);
        Line(writer, cites.Id).ShouldBe("No: backups always go in backups/", "the first line of the cited message, for someone in the room");
        Line(writer, citesTagged.Id).ShouldBe("Secret: the vault code is under the mat", "control: the one person on the tag's rule reads it");
        Line(writer, notCounted.Id).ShouldBeNull();
        Line(writer, citesElsewhere.Id).ShouldBeNull("a message of another chat");
        Line(writer, agentsCites.Id).ShouldBeNull("an agent's own skill has no room, so its change shows no line");
        writer.GetRawText().ShouldNotContain("blue pot");

        // A member who joined after the review: in the room, and off the tag's rule.
        var joined = await ChangesAsync(w.MemberB);
        Line(joined, cites.Id).ShouldBe("No: backups always go in backups/", "control: a message of the room they are in now");
        Line(joined, citesTagged.Id).ShouldBeNull("a message they may not read");
        joined.GetRawText().ShouldNotContain("vault code");

        // An admin outside the room may see the agent's own skill, and reads no word of the message.
        var admin = await ChangesAsync(w.Admin);
        Line(admin, agentsCites.Id).ShouldBeNull();
        admin.GetRawText().ShouldNotContain("backups");

        // The page's history follows the same rule.
        var history = (await OkAsync(w.MemberB, $"/api/skills/{skill.Id}")).GetProperty("history");
        history.EnumerateArray().Single(h => h.GetProperty("changeId").GetGuid() == cites.Id).GetProperty("citedLine").GetString()
            .ShouldBe("No: backups always go in backups/");
        history.EnumerateArray().Single(h => h.GetProperty("changeId").GetGuid() == citesTagged.Id).GetProperty("citedLine").ValueKind
            .ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task a_cited_line_is_cut_to_one_line_of_120_characters()
    {
        var w = await f.SkillWorldAsync();
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        // Characters are code points: the 120th is an emoji (two UTF-16 units), kept whole.
        const string emoji = "\U0001F600";
        var said = await f.SeedMessageAsync(thread, w.MemberA, new string('x', 119) + emoji + "yz\r\nsecond line");
        var crOnly = await f.SeedMessageAsync(thread, w.MemberA, "first\rsecond");
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);
        var cites = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [said], thread: thread);
        var citesCr = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [crOnly], thread: thread);

        var changes = await ChangesAsync(w.MemberA);

        Change(changes, cites.Id).GetProperty("citedLine").GetString().ShouldBe(new string('x', 119) + emoji);
        Change(changes, citesCr.Id).GetProperty("citedLine").GetString().ShouldBe("first");
    }

    [Fact]
    public async Task a_cited_line_is_never_read_from_a_room_the_reader_has_left()
    {
        var w = await f.SkillWorldAsync();
        // A room member A has since left, whose chat holds a message scoped to A alone (as an agent's reply after a private read is).
        var room = await f.CreateSharedRoomAsync(w.Admin, "Left room", [w.MemberA, w.MemberB], [Agent]);
        var thread = await f.StartThreadAsync(w.MemberA, room);
        var said = await f.SeedMessageAsync(thread, w.MemberA, "Left-room words: the garage code", scope: $"person:{w.MemberA}");
        // A reviewer version of A's private skill citing it (no write path makes one: the reader's room gate is what holds).
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);
        var cites = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [said], thread: thread);
        Change(await ChangesAsync(w.MemberA), cites.Id).GetProperty("citedLine").GetString()
            .ShouldBe("Left-room words: the garage code", "control: while A is in the room, A reads it");

        await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Put.Json(new[] { w.Admin, w.MemberB }).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });
        (await GetAsync(w.MemberA, $"/api/threads/{thread}/messages")).Status.ShouldBe(404, "control: A may no longer read that chat");

        var after = await ChangesAsync(w.MemberA);
        Change(after, cites.Id).GetProperty("citedLine").ValueKind.ShouldBe(JsonValueKind.Null);
        after.GetRawText().ShouldNotContain("garage code");
    }

    [Fact]
    public async Task a_cited_line_of_a_deleted_chat_is_not_shown()
    {
        var w = await f.SkillWorldAsync();
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        var said = await f.SeedMessageAsync(thread, w.MemberA, "Always keep five.");
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);
        var cites = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [said], thread: thread);
        Change(await ChangesAsync(w.MemberA), cites.Id).GetProperty("citedLine").GetString().ShouldBe("Always keep five.", "control: the chat is there");

        // The chat is deleted (closed; its messages are erased after): it is gone to everyone at once, its messages with it.
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(thread, new ThreadClosed(w.MemberA, DateTimeOffset.UtcNow));
            await s.SaveChangesAsync();
        }

        var after = await ChangesAsync(w.MemberA);
        Change(after, cites.Id).GetProperty("citedLine").ValueKind.ShouldBe(JsonValueKind.Null);
        after.GetRawText().ShouldNotContain("keep five");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_reviewer_change_that_replaced_a_persons_correction_is_marked(bool laterIsACorrection)
    {
        var w = await f.SkillWorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);
        var correction = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [Guid.NewGuid()]);
        var later = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer,
            evidence: laterIsACorrection ? SkillEvidence.PersonCorrection : SkillEvidence.AgentConclusion);
        // The agent's own change after it is not the reviewer's, so it is never marked.
        var agents = await f.SeedChangeAsync(skill.Id, SkillAuthor.Agent);
        static bool Replaced(JsonElement row) => row.GetProperty("replacedCorrection").GetBoolean();

        var changes = await ChangesAsync(w.MemberA);
        Replaced(Change(changes, later.Id)).ShouldBe(!laterIsACorrection);
        Replaced(Change(changes, correction.Id)).ShouldBeFalse("the version before it was no correction");
        Replaced(Change(changes, agents.Id)).ShouldBeFalse();
        var history = (await OkAsync(w.MemberA, $"/api/skills/{skill.Id}")).GetProperty("history");
        Replaced(history.EnumerateArray().Single(h => h.GetProperty("changeId").GetGuid() == later.Id)).ShouldBe(!laterIsACorrection);
    }

    [Fact]
    public async Task a_review_over_an_edit_says_it_replaced_a_correction()
    {
        var w = await f.SkillWorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Put.Json(new { version = 1, body = "1. Mine." }).ToUrl($"/api/skills/{skill.Id}");
            s.StatusCodeShouldBe(204);
        });
        var review = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, body: "1. Its own.", evidence: SkillEvidence.AgentConclusion);

        Change(await ChangesAsync(w.MemberA), review.Id).GetProperty("replacedCorrection").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task a_change_row_says_which_tier_it_came_from()
    {
        var w = await f.SkillWorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);
        Guid[] cited = [Guid.NewGuid(), Guid.NewGuid()];
        var person = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.PersonCorrection, evidenceMessages: [cited[0]]);
        var own = await f.SeedChangeAsync(skill.Id, SkillAuthor.Reviewer, evidence: SkillEvidence.AgentConclusion, evidenceMessages: [cited[1]]);
        var inTurn = await f.SeedChangeAsync(skill.Id, SkillAuthor.Agent);

        var changes = await ChangesAsync(w.MemberA);

        foreach (var (change, tier) in new[] { (person, "PersonCorrection"), (own, "AgentConclusion"), (inTurn, "Unstated") })
            Change(changes, change.Id).GetProperty("evidence").GetString().ShouldBe(tier);
        foreach (var id in cited)
        {
            changes.GetRawText().ShouldNotContain(id.ToString(), Case.Insensitive, "the cited messages' ids stay in the store");
            changes.GetRawText().ShouldNotContain(id.ToString("N"), Case.Insensitive);
        }
    }
}
