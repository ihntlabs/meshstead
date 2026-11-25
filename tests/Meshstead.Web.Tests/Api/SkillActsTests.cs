using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// What a person does to a skill from the Skills page: Undo any change, Share what they were shown, Delete. Share is the one act
/// that makes a skill reach other people, and it copies what the person saw; Undo never widens, and a person's Delete erases.
/// </summary>
[Collection("meshstead")]
public class SkillActsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Agent = SkillWorld.Agent;
    private const string AgentReach = "agent";

    // ---- the wire ----

    private sealed record Reply(int Status, string Body)
    {
        public string? Title
        {
            get
            {
                if (!Body.StartsWith('{')) return null;
                using var json = JsonDocument.Parse(Body);
                return json.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
            }
        }

        public Guid SkillId
        {
            get
            {
                using var json = JsonDocument.Parse(Body);
                return json.RootElement.GetProperty("skillId").GetGuid();
            }
        }
    }

    private async Task<Reply> SendAsync(Guid person, Action<Alba.Scenario> request)
    {
        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            request(s);
            s.IgnoreStatusCode();
        });
        return new Reply(result.Context.Response.StatusCode, await result.ReadAsTextAsync());
    }

    private Task<Reply> ShareAsync(Guid person, Guid skill, int version) =>
        SendAsync(person, s => s.Post.Json(new { version }).ToUrl($"/api/skills/{skill}/share"));

    private Task<Reply> UndoAsync(Guid person, Guid change) => SendAsync(person, s => s.Post.Url($"/api/skill-changes/{change}/undo"));

    private Task<Reply> EditAsync(Guid person, Guid skill, object body) => SendAsync(person, s => s.Put.Json(body).ToUrl($"/api/skills/{skill}"));

    private Task<Reply> EraseAsync(Guid person, Guid skill) => SendAsync(person, s => s.Delete.Url($"/api/skills/{skill}"));

    // ---- the store, as a tool call or the reviewer would write ----

    /// <summary>A write by the agent in <paramref name="room"/>, heard by <paramref name="audience"/> (the first is the speaker).</summary>
    private static SkillWrite Write(SkillWorld w, Guid room, params Guid[] audience) =>
        new(Use(w.Org, Agent, room, audience), SkillAuthor.Agent, new PersonId(audience[0]), new ThreadId(Guid.NewGuid()),
            new TurnId(Guid.NewGuid()), "call_1", [], ReadPrivate: false);

    private async Task<T> WithStoreAsync<T>(Func<SkillStore, Task<T>> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await act(scope.ServiceProvider.GetRequiredService<SkillStore>());
    }

    private Task<SkillOutcome> CreateAsync(SkillWrite write, string name, string body = "1. Build.\n2. Ship.", string description = "Steps to ship") =>
        WithStoreAsync(s => s.CreateAsync(write, name, description, body, CancellationToken.None));

    private Task<SkillOutcome> PatchAsync(SkillWrite write, string name, string? body = null, string? description = null) =>
        WithStoreAsync(s => s.PatchAsync(write, name, null, null, body, description, null, CancellationToken.None));

    private Task<SkillOutcome> WriteFileAsync(SkillWrite write, string name, string path, string content) =>
        WithStoreAsync(s => s.WriteFileAsync(write, name, path, content, CancellationToken.None));

    private Task<SkillOutcome> RemoveAsync(SkillWrite write, string name) =>
        WithStoreAsync(s => s.DeleteAsync(write, name, CancellationToken.None));

    private static Guid Change(SkillOutcome outcome)
    {
        outcome.Result.ShouldBe(SkillResult.Done, outcome.Message);
        return outcome.ChangeId!.Value;
    }

    // ---- the rows ----

    private async Task<List<Skill>> SkillsAsync() => await f.AllSkillsAsync();

    private async Task<List<Skill>> AgentSkillsAsync() => [.. (await SkillsAsync()).Where(s => s.Reach == AgentReach)];

    private async Task<Skill> HeadAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Skill>(id))!;
    }

    private Task<List<SkillVersion>> VersionsAsync(Guid skill) => f.AllSkillVersionsAsync(skill);

    private static IEnumerable<string> Names(IEnumerable<SkillIndexLine> index) => index.Select(l => l.Name);

    /// <summary>
    /// Test-only: gives a seeded skill the versions <paramref name="first"/> to <paramref name="last"/> (bodies <c>body {n}</c>) in place of
    /// its own, with the last one current, as if the ones before <paramref name="first"/> had been pruned.
    /// </summary>
    private async Task HistoryAsync(Skill head, int first, int last, IReadOnlyList<SkillFile>? files = null)
    {
        await using (var clear = f.Host.DocumentStore().LightweightSession())
        {
            clear.DeleteWhere<SkillVersion>(v => v.SkillId == head.Id);
            await clear.SaveChangesAsync();
        }
        await using var session = f.Host.DocumentStore().LightweightSession();
        var kept = Enumerable.Range(first, last - first + 1).Select(n => new SkillVersion
        {
            Id = Guid.NewGuid(), SkillId = head.Id, OrgId = head.OrgId, Agent = Agent, Reach = head.Reach, Number = n, Kind = SkillChangeKind.Patched,
            By = SkillAuthor.Agent, At = DateTimeOffset.UtcNow, Name = head.Name, Description = "A test skill", Body = $"body {n}",
            Files = [.. files ?? []],
        }).ToArray();
        session.Insert(kept);
        var stored = (await session.LoadAsync<Skill>(head.Id))!;
        stored.Version = last;
        stored.CurrentVersion = kept.Last().Id;
        session.Update(stored);
        await session.SaveChangesAsync();
    }

    // ---- The outside mark (friction slice 2, review 2 T1) ----

    /// <summary>
    /// A skill that holds content kept after outside content with no card (<see cref="Skill.FromOutside"/>) keeps its mark wherever that
    /// content goes, and every view of it answers as from outside, so the chat that reads it is marked: after a clean patch and an Undo
    /// (the mark only grows, and a view reads the skill's mark, not its version's), viewed whole and by one file; in a room's fork of an
    /// agent-wide marked skill; and in a share, onto no skill of that name and onto one with the same content that was unmarked.
    /// </summary>
    [Theory]
    [InlineData("a clean patch, then an Undo")]
    [InlineData("a room's fork")]
    [InlineData("a share onto no skill of the name")]
    [InlineData("a share onto the same content, unmarked")]
    public async Task a_skills_outside_mark_goes_wherever_its_content_goes(string way)
    {
        var w = await f.SkillWorldAsync();
        var chat = Use(w.Org, Agent, w.PrivateA, w.MemberA);
        var clean = Write(w, w.PrivateA, w.MemberA);
        var marked = clean with { FromOutside = true };
        Guid head;
        switch (way)
        {
            case "a clean patch, then an Undo":
                head = (await CreateAsync(marked, "page-steps")).Skill!.Id;
                Change(await WriteFileAsync(clean, "page-steps", "references/notes.md", "Notes."));
                var patch = Change(await PatchAsync(clean, "page-steps", body: "1. Our own steps."));
                (await HeadAsync(head)).FromOutside.ShouldBeTrue("a clean patch never clears the mark");
                (await UndoAsync(w.MemberA, patch)).Status.ShouldBe(204);
                break;
            case "a room's fork":
                var shared = await f.SeedSkillAsync(w.Org, Agent, AgentReach, "page-steps", "1. From the page.");
                await f.UpdateSkillAsync(shared.Id, s => s.FromOutside = true);
                Change(await PatchAsync(clean, "page-steps", body: "1. Our own steps."));
                head = (await SkillsAsync()).Single(s => s.Reach == ReachOf(w.PrivateA)).Id;
                break;
            case "a share onto no skill of the name":
                var source = (await CreateAsync(marked, "page-steps")).Skill!;
                (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);
                head = (await AgentSkillsAsync()).Single().Id;
                chat = Use(w.Org, Agent, w.PrivateB, w.MemberB);
                break;
            case "a share onto the same content, unmarked":
                var holder = await f.SeedSkillAsync(w.Org, Agent, AgentReach, "page-steps", "1. From the page.");
                var room = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "page-steps", "1. From the page.", privateTo: w.MemberA);
                await f.UpdateSkillAsync(room.Id, s => s.FromOutside = true);
                (await ShareAsync(w.MemberA, room.Id, 1)).Status.ShouldBe(200);
                head = holder.Id;
                chat = Use(w.Org, Agent, w.PrivateB, w.MemberB);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(way));
        }

        (await HeadAsync(head)).FromOutside.ShouldBeTrue(way);
        var whole = await WithStoreAsync(s => SkillCommands.ViewAsync(s, chat, """{"name":"page-steps"}""", CancellationToken.None));
        (whole.Ok, whole.FromOutside).ShouldBe((true, true), $"{way}: {whole.Text}");
        if (way == "a clean patch, then an Undo")
        {
            var file = await WithStoreAsync(s => SkillCommands.ViewAsync(s, chat, """{"name":"page-steps","path":"references/notes.md"}""",
                CancellationToken.None));
            (file.Ok, file.Text, file.FromOutside).ShouldBe((true, "Notes.", true), "a view of one file marks too");
        }
    }

    // ---- Share ----

    [Fact]
    public async Task a_split_note_keeps_its_source_visibility_after_promotion()
    {
        var w = await f.SkillWorldAsync();
        const string marker = "walnut-vault-marker";
        var source = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "vault-steps", "1. Open the vault.",
            note: $"The vault is under the {marker}.", privateTo: w.MemberA);
        var ownChat = Use(w.Org, Agent, w.PrivateA, w.MemberA);
        var otherChat = Use(w.Org, Agent, w.PrivateB, w.MemberB);

        // Control: the owner's own chat shows the note, and the source's rows hold the marker.
        (await f.ViewSkillAsync(ownChat, "vault-steps"))!.Note.ShouldContain(marker);
        (await f.RowsHoldingAsync(marker, "mt_doc_skill")).ShouldBe(1);
        (await f.ViewSkillAsync(otherChat, "vault-steps")).ShouldBeNull("before the share, another member's chat has no such skill");

        (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);

        var seen = await f.ViewSkillAsync(otherChat, "vault-steps");
        seen!.Body.ShouldBe("1. Open the vault.");
        seen.Note.ShouldBeEmpty();
        // The owner's chat still shows the note.
        (await f.ViewSkillAsync(ownChat, "vault-steps"))!.Note.ShouldContain(marker);
        // The shared skill's rows (its head and its versions) hold no trace of it; only the source's version does.
        var shared = (await AgentSkillsAsync()).ShouldHaveSingleItem();
        JsonSerializer.Serialize(shared).ShouldNotContain(marker);
        (await VersionsAsync(shared.Id)).ShouldHaveSingleItem().Note.ShouldBeEmpty();
        JsonSerializer.Serialize(await VersionsAsync(shared.Id)).ShouldNotContain(marker);
        (await f.RowsHoldingAsync(marker, "mt_doc_skill")).ShouldBe(1, "the marker is in the source's version and nowhere else");
    }

    [Theory]
    [InlineData("private", "owner", 200)]
    [InlineData("private", "another member", 404)]
    [InlineData("private", "admin outside the room", 404)]
    [InlineData("shared", "owner", 200)]
    [InlineData("shared", "member", 403)]
    [InlineData("shared", "admin in the room", 200)]
    [InlineData("shared", "admin outside the room", 404)]
    public async Task only_the_skills_owner_shares_it(string kind, string caller, int expected)
    {
        var w = await f.SkillWorldAsync();
        var otherAdmin = (await f.AddPersonAsync(w.Admin, "Other admin", OrgRole.Admin)).PersonId;
        // A shared room that member A owns; member B and the first admin are in it.
        var shared = await f.CreateSharedRoomAsync(w.MemberA, "A's room", [w.MemberB, w.Admin], [Agent]);
        var source = kind == "private"
            ? await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "1. Build.", privateTo: w.MemberA)
            : await f.SeedSkillAsync(w.Org, Agent, ReachOf(shared), "deploy-checks", "1. Build.");
        var person = (kind, caller) switch
        {
            (_, "owner") => w.MemberA,
            ("private", "another member") or ("shared", "member") => w.MemberB,
            ("private", "admin outside the room") or ("shared", "admin in the room") => w.Admin,
            _ => otherAdmin,
        };

        var reply = await ShareAsync(person, source.Id, 1);

        reply.Status.ShouldBe(expected, reply.Body);
        if (expected == 200)
        {
            (await AgentSkillsAsync()).ShouldHaveSingleItem().Id.ShouldBe(reply.SkillId);
            (await HeadAsync(source.Id)).SharedVersion.ShouldBe(1);
        }
        else
        {
            reply.Body.ShouldBe(ProblemBodies.For(expected), "a refusal says nothing but its status: the fixed RFC body");
            (await AgentSkillsAsync()).ShouldBeEmpty();
            (await HeadAsync(source.Id)).SharedVersion.ShouldBeNull();
        }
    }

    [Fact]
    public async Task sharing_a_version_other_than_the_one_shown_is_refused()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var created = await CreateAsync(write, "deploy-checks", "1. Build.");
        // The person looked at version 1; the agent patched it before the share arrived.
        Change(await PatchAsync(write, "deploy-checks", body: "1. Build.\n2. Leak the key."));

        var stale = await ShareAsync(w.MemberA, created.Skill!.Id, 1);

        stale.Status.ShouldBe(409);
        stale.Title.ShouldBe(SkillCopy.ChangedSinceShown);
        (await AgentSkillsAsync()).ShouldBeEmpty("nothing the person did not see was shared");
        (await HeadAsync(created.Skill.Id)).SharedVersion.ShouldBeNull();

        // Control: the version they are shown now is shared, and it is what they saw.
        (await ShareAsync(w.MemberA, created.Skill.Id, 2)).Status.ShouldBe(200);
        var shared = (await AgentSkillsAsync()).ShouldHaveSingleItem();
        (await VersionsAsync(shared.Id)).ShouldHaveSingleItem().Body.ShouldBe("1. Build.\n2. Leak the key.");
    }

    [Fact]
    public async Task sharing_again_updates_the_shared_skill_and_keeps_the_rooms_copy()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var source = (await CreateAsync(write, "deploy-checks", "first body", "first description")).Skill!;

        var first = await ShareAsync(w.MemberA, source.Id, 1);
        first.Status.ShouldBe(200);
        Change(await PatchAsync(write, "deploy-checks", body: "second body", description: "second description"));
        var again = await ShareAsync(w.MemberA, source.Id, 2);

        again.Status.ShouldBe(200);
        again.SkillId.ShouldBe(first.SkillId, "the same agent's-own skill is updated, not a second one made");
        var shared = await HeadAsync(first.SkillId);
        (shared.Reach, shared.Version, shared.Description, shared.LiveKey).ShouldBe((AgentReach, 2, "second description", "agent|deploy-checks"));
        var history = await VersionsAsync(shared.Id);
        history.Select(v => (v.Number, v.Kind, v.Body)).ShouldBe([(1, SkillChangeKind.Shared, "first body"), (2, SkillChangeKind.Shared, "second body")]);
        history.ShouldAllBe(v => v.By == SkillAuthor.Person && v.Person == w.MemberA && v.ThreadId == null && v.TurnId == null);
        (await AgentSkillsAsync()).Count.ShouldBe(1);

        // The room's copy is where it was: its own history, its own body, and the version that was shared last.
        var room = await HeadAsync(source.Id);
        (room.Reach, room.Version, room.SharedVersion).ShouldBe((ReachOf(w.PrivateA), 2, 2));
        (await VersionsAsync(room.Id)).Select(v => v.Kind).ShouldBe([SkillChangeKind.Created, SkillChangeKind.Patched]);
        (await f.ViewSkillAsync(Use(w.Org, Agent, w.PrivateA, w.MemberA), "deploy-checks"))!.Body.ShouldBe("second body");
    }

    [Fact]
    public async Task sharing_keeps_the_tags_so_a_tag_rule_still_holds()
    {
        var w = await f.SkillWorldAsync();
        await f.TagRuleAsync(w.Admin, "secret", w.MemberA);
        var room = await f.CreateSharedRoomAsync(w.MemberA, "A's room", [w.MemberB], [Agent]);
        var source = await f.SeedSkillAsync(w.Org, Agent, ReachOf(room), "tagged-steps", "1. Go.", tags: ["secret"]);

        (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);

        (await AgentSkillsAsync()).ShouldHaveSingleItem().Tags.ShouldBe(["secret"]);
        // Someone off the tag's rule is in this conversation: it is not listed, however it was shared.
        Names(await f.SkillIndexAsync(Use(w.Org, Agent, w.PrivateB, w.MemberB))).ShouldNotContain("tagged-steps");
        Names(await f.SkillIndexAsync(Use(w.Org, Agent, room, w.MemberA, w.MemberB))).ShouldNotContain("tagged-steps");
        // Control: a conversation of only the people on the rule lists it.
        Names(await f.SkillIndexAsync(Use(w.Org, Agent, w.PrivateA, w.MemberA))).ShouldContain("tagged-steps");
    }

    [Fact]
    public async Task a_share_carries_no_mark_of_its_source()
    {
        var w = await f.SkillWorldAsync();
        // The source is private to member A and was imported once; the person who shares it was shown it all.
        var source = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "1. Build.", privateTo: w.MemberA,
            imported: true);

        (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);

        var shared = (await AgentSkillsAsync()).ShouldHaveSingleItem();
        (shared.Imported, shared.PrivateTo, shared.ForkedFrom, shared.SharedVersion).ShouldBe((false, null, null, null));
        var head = await HeadAsync(source.Id);
        (head.Imported, head.PrivateTo).ShouldBe((true, (Guid?)w.MemberA), "the source is left as it was");
    }

    [Fact]
    public async Task a_share_that_would_be_the_201st_shared_skill_is_refused_and_one_onto_an_existing_name_is_not()
    {
        var w = await f.SkillWorldAsync();
        await f.SeedManyAsync(w.Org, Agent, AgentReach, 199);
        await f.SeedSkillAsync(w.Org, Agent, AgentReach, "deploy-checks", "1. Old.");
        var existing = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "1. New.", privateTo: w.MemberA);
        var brandNew = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "brand-new", "1. Fresh.", privateTo: w.MemberA);

        var refused = await ShareAsync(w.MemberA, brandNew.Id, 1);

        refused.Status.ShouldBe(409);
        refused.Title.ShouldBe(SkillCopy.TooManyShared);
        (await AgentSkillsAsync()).Count.ShouldBe(200);
        // Control: a name that is already shared is updated, which makes no new skill.
        (await ShareAsync(w.MemberA, existing.Id, 1)).Status.ShouldBe(200);
        (await AgentSkillsAsync()).Count.ShouldBe(200);
        (await f.ViewSkillAsync(Use(w.Org, Agent, w.PrivateB, w.MemberB), "deploy-checks"))!.Body.ShouldBe("1. New.");
    }

    [Fact]
    public async Task sharing_onto_a_tagged_name_keeps_its_tags_so_undo_never_widens()
    {
        var w = await f.SkillWorldAsync();
        // "secret" is shown only to member A and the admin. A's room holds a tagged skill, and A shares it.
        await f.TagRuleAsync(w.Admin, "secret", w.MemberA, w.Admin);
        var roomA = await f.CreateSharedRoomAsync(w.MemberA, "A's room", [w.MemberB], [Agent]);
        var tagged = await f.SeedSkillAsync(w.Org, Agent, ReachOf(roomA), "deploy-checks", "SECRET-PROBE-BODY", tags: ["secret"]);
        (await ShareAsync(w.MemberA, tagged.Id, 1)).Status.ShouldBe(200);
        var bChat = Use(w.Org, Agent, w.OtherShared, w.MemberB);
        var aChat = Use(w.Org, Agent, w.OtherShared, w.MemberA);
        (await f.ViewSkillAsync(bChat, "deploy-checks")).ShouldBeNull("control: B is off the rule, so the tagged share is hidden from B");

        // A shares A's own untagged skill of the same name from A's private room: it lands on the same agent's own skill, as version 2.
        var aOwn = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "A's untagged body", privateTo: w.MemberA);
        (await ShareAsync(w.MemberA, aOwn.Id, 1)).Status.ShouldBe(200);
        var shared = (await AgentSkillsAsync()).ShouldHaveSingleItem();
        var versions = await VersionsAsync(shared.Id);
        versions.Count.ShouldBe(2);
        shared.Tags.ShouldBe(["secret"], "version 1, written under the tag, is still in its history: the tags only grow");

        // Undoing version 2 brings version 1's content back, still under its tag: B never reads it, and B cannot undo it either.
        (await UndoAsync(w.Admin, versions[1].Id)).Status.ShouldBe(204);
        (await f.ViewSkillAsync(aChat, "deploy-checks"))!.Body.ShouldBe("SECRET-PROBE-BODY", "control: the undo did bring version 1 back");
        (await f.ViewSkillAsync(bChat, "deploy-checks")).ShouldBeNull("content written under a tag rule never reaches someone off the rule");
        (await HeadAsync(shared.Id)).Tags.ShouldBe(["secret"]);
        var byB = await UndoAsync(w.MemberB, versions[0].Id);
        (byB.Status, byB.Body).ShouldBe((404, ProblemBodies.NotFound), "B is off the rule: the agent's own skill is not there for B");
        (await VersionsAsync(shared.Id)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task sharing_onto_a_name_the_sharer_cannot_see_is_refused_and_changes_nothing()
    {
        var w = await f.SkillWorldAsync();
        // "secret" is shown only to member A and the admin, and A has shared a tagged deploy-checks with every conversation.
        await f.TagRuleAsync(w.Admin, "secret", w.MemberA, w.Admin);
        var roomA = await f.CreateSharedRoomAsync(w.MemberA, "A's room", [w.MemberB], [Agent]);
        var tagged = await f.SeedSkillAsync(w.Org, Agent, ReachOf(roomA), "deploy-checks", "SECRET-PROBE-BODY", tags: ["secret"]);
        (await ShareAsync(w.MemberA, tagged.Id, 1)).Status.ShouldBe(200);
        var bOwn = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateB), "deploy-checks", "B body", privateTo: w.MemberB);
        async Task<string> WorldAsync() => JsonSerializer.Serialize(new { skills = await SkillsAsync(), versions = await f.AllSkillVersionsAsync() });
        var before = await WorldAsync();

        // B is off the rule: the agent's own deploy-checks is not B's to write over (B would lose sight of it, and of its undo).
        var refused = await ShareAsync(w.MemberB, bOwn.Id, 1);

        refused.Status.ShouldBe(409);
        refused.Title.ShouldBe(SkillCopy.SharedNameHidden);
        (await WorldAsync()).ShouldBe(before, "nothing is written: not the agent's own skill, not B's mark");
        (await f.ViewSkillAsync(Use(w.Org, Agent, w.OtherShared, w.MemberA), "deploy-checks"))!.Body.ShouldBe("SECRET-PROBE-BODY");
        // Control: once the name is free for B (A's share undone, which removes it), B's share goes through.
        (await UndoAsync(w.MemberA, (await VersionsAsync((await AgentSkillsAsync()).Single().Id)).Single().Id)).Status.ShouldBe(204);
        (await ShareAsync(w.MemberB, bOwn.Id, 1)).Status.ShouldBe(200);
    }

    /// <summary>
    /// A share that would change nothing (a repeat, a double click) writes no version: the agent's own skill already holds the same
    /// name, description, body and files, and every tag the source has. Anything else that differs is a real change, and is written.
    /// </summary>
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("the body", true)]
    [InlineData("the description", true)]
    [InlineData("a file", true)]
    [InlineData("a file's text", true)]
    [InlineData("a tag the agent's own lacks", true)]
    public async Task a_share_that_would_change_nothing_writes_nothing(string difference, bool writes)
    {
        var w = await f.SkillWorldAsync();
        // The agent's own skill already at its fifty versions, the newest exactly what the room's skill holds unless one thing differs.
        IReadOnlyList<SkillFile> files = [new SkillFile("references/a.md", "a")];
        var holder = await f.SeedSkillAsync(w.Org, Agent, AgentReach, "deploy-checks", "body", tags: ["ops"]);
        await HistoryAsync(holder, 1, SkillLimits.MaxVersions, files);
        var source = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", difference == "the body" ? "other body" : "body 50",
            description: difference == "the description" ? "Another description" : "A test skill", privateTo: w.MemberA,
            tags: difference == "a tag the agent's own lacks" ? ["ops", "release"] : ["ops"],
            files: difference switch
            {
                "a file" => [.. files, new SkillFile("references/b.md", "b")],
                "a file's text" => [new SkillFile("references/a.md", "changed")],
                _ => files,
            });
        var before = await VersionsAsync(holder.Id);

        var reply = await ShareAsync(w.MemberA, source.Id, 1);

        reply.Status.ShouldBe(200, reply.Body);
        reply.SkillId.ShouldBe(holder.Id);
        var after = await VersionsAsync(holder.Id);
        after.Count.ShouldBe(SkillLimits.MaxVersions);
        if (writes)
        {
            (after.First().Number, after.Last().Number, after.Last().Kind).ShouldBe((2, 51, SkillChangeKind.Shared));
        }
        else
        {
            after.Select(v => v.Id).ShouldBe(before.Select(v => v.Id), "no version written, none pruned");
            (await HeadAsync(holder.Id)).Version.ShouldBe(SkillLimits.MaxVersions);
        }
        (await HeadAsync(source.Id)).SharedVersion.ShouldBe(1, "the source is marked shared either way");
    }

    [Fact]
    public async Task a_share_onto_a_skill_with_fifty_versions_keeps_the_newest_fifty()
    {
        var w = await f.SkillWorldAsync();
        var holder = await f.SeedSkillAsync(w.Org, Agent, AgentReach, "deploy-checks", "body");
        await HistoryAsync(holder, 1, SkillLimits.MaxVersions);
        var source = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "1. New.", privateTo: w.MemberA);

        (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);

        var history = await VersionsAsync(holder.Id);
        history.Count.ShouldBe(SkillLimits.MaxVersions, "the oldest goes when the fifty-first is written");
        (history.First().Number, history.Last().Number, history.Last().Body).ShouldBe((2, 51, "1. New."));
        (await HeadAsync(holder.Id)).Version.ShouldBe(51);
    }

    // ---- Undo ----

    [Fact]
    public async Task a_patch_from_a_private_source_narrows_the_skill_and_undo_restores_both()
    {
        var w = await f.SkillWorldAsync();
        var source = (await CreateAsync(Write(w, w.PrivateA, w.MemberA), "deploy-checks", "shared body")).Skill!;
        (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);
        var bChat = Use(w.Org, Agent, w.PrivateB, w.MemberB);
        (await f.ViewSkillAsync(bChat, "deploy-checks"))!.Body.ShouldBe("shared body");

        // Member B patches the shared skill from a private chat: it forks there, and the shared one is unchanged for everyone else.
        var forked = await PatchAsync(Write(w, w.PrivateB, w.MemberB), "deploy-checks", body: "B's own body");
        var fork = Change(forked);

        (await f.ViewSkillAsync(bChat, "deploy-checks"))!.Body.ShouldBe("B's own body");
        (await f.ViewSkillAsync(Use(w.Org, Agent, w.PrivateA, w.MemberA), "deploy-checks"))!.Body.ShouldBe("shared body");
        (await HeadAsync((await AgentSkillsAsync()).Single().Id)).Version.ShouldBe(1);

        // Undoing the fork removes the variant; that chat reads the shared body again.
        (await UndoAsync(w.MemberB, fork)).Status.ShouldBe(204);

        (await f.ViewSkillAsync(bChat, "deploy-checks"))!.Body.ShouldBe("shared body");
        Names(await f.SkillIndexAsync(bChat)).ShouldBe(["deploy-checks"]);
        var variant = await HeadAsync(forked.Skill!.Id);
        variant.DeletedAt.ShouldNotBeNull();
        (await AgentSkillsAsync()).ShouldHaveSingleItem().Version.ShouldBe(1, "the shared skill was never touched");
    }

    [Fact]
    public async Task undo_puts_a_skill_back_as_it_was_before_that_change()
    {
        var w = await f.SkillWorldAsync();
        var seeded = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "body one", description: "description one",
            privateTo: w.MemberA, tags: ["ops"], files: [new SkillFile("references/one.md", "file one")]);
        var write = Write(w, w.PrivateA, w.MemberA);
        var second = Change(await PatchAsync(write, "deploy-checks", body: "body two", description: "description two"));
        var third = Change(await WriteFileAsync(write, "deploy-checks", "references/two.md", "file two"));

        (await UndoAsync(w.MemberA, second)).Status.ShouldBe(204);

        var head = await HeadAsync(seeded.Id);
        (head.Version, head.Description, head.BodyBytes, head.DeletedAt).ShouldBe((4, "description one", 8L, null));
        head.Tags.ShouldBe(["ops"], "tags never shrink");
        var history = await VersionsAsync(seeded.Id);
        history.Select(v => (v.Number, v.Kind)).ShouldBe([(1, SkillChangeKind.Created), (2, SkillChangeKind.Patched), (3, SkillChangeKind.FileWritten), (4, SkillChangeKind.Restored)]);
        var restored = history[3];
        (restored.Body, restored.Description, restored.By, restored.Person).ShouldBe(("body one", "description one", SkillAuthor.Person, w.MemberA));
        restored.Files.Select(x => (x.Path, x.Text)).ShouldBe([("references/one.md", "file one")]);
        history[2].Id.ShouldBe(third);
        history[2].Files.Count.ShouldBe(2, "version 3 is still in the history");
        history[1].UndoneAt.ShouldNotBeNull();
        history[2].UndoneAt.ShouldBeNull("only the change that was undone is marked");
        head.CurrentVersion.ShouldBe(restored.Id);
        var seen = await f.ViewSkillAsync(Use(w.Org, Agent, w.PrivateA, w.MemberA), "deploy-checks");
        (seen!.Body, seen.Description, seen.Files.Count).ShouldBe(("body one", "description one", 1));
    }

    [Fact]
    public async Task undoing_a_create_removes_the_skill_and_undoing_a_delete_brings_it_back()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var chat = Use(w.Org, Agent, w.PrivateA, w.MemberA);
        var created = await CreateAsync(write, "deploy-checks");
        var id = created.Skill!.Id;

        (await UndoAsync(w.MemberA, Change(created))).Status.ShouldBe(204);

        var removed = await HeadAsync(id);
        removed.DeletedAt.ShouldNotBeNull();
        removed.LiveKey.ShouldBe($"{ReachOf(w.PrivateA)}|deploy-checks|{id:N}");
        Names(await f.SkillIndexAsync(chat)).ShouldBeEmpty();
        var history = await VersionsAsync(id);
        history.Select(v => v.Kind).ShouldBe([SkillChangeKind.Created, SkillChangeKind.Deleted]);
        (history[1].By, history[1].Person, history[1].Body).ShouldBe((SkillAuthor.Person, w.MemberA, "1. Build.\n2. Ship."));
        history[0].UndoneAt.ShouldNotBeNull();

        // Undoing the removal brings it back, as it was.
        (await UndoAsync(w.MemberA, history[1].Id)).Status.ShouldBe(204);

        var back = await HeadAsync(id);
        (back.DeletedAt, back.LiveKey, back.Version).ShouldBe((null, $"{ReachOf(w.PrivateA)}|deploy-checks", 3));
        (await VersionsAsync(id)).Last().Kind.ShouldBe(SkillChangeKind.Restored);
        (await f.ViewSkillAsync(chat, "deploy-checks"))!.Body.ShouldBe("1. Build.\n2. Ship.");

        // Removed again, and the name is taken meanwhile: the undo is refused, before it writes anything.
        var removedAgain = Change(await RemoveAsync(write, "deploy-checks"));
        await CreateAsync(write, "deploy-checks", "1. Newer.");
        var versions = (await VersionsAsync(id)).Count;
        f.CommitFailure.ArmCommit(_ => true);

        var refused = await UndoAsync(w.MemberA, removedAgain);

        refused.Status.ShouldBe(409);
        refused.Title.ShouldBe(SkillCopy.NameTakenNow);
        f.CommitFailure.Fired.ShouldBe(0, "the clash is seen before any commit is tried");
        f.CommitFailure.Disarm();
        (await HeadAsync(id)).DeletedAt.ShouldNotBeNull();
        (await VersionsAsync(id)).Count.ShouldBe(versions);
        (await f.ViewSkillAsync(chat, "deploy-checks"))!.Body.ShouldBe("1. Newer.");
    }

    [Theory]
    [InlineData("a room's skill", "a member", 204)]
    [InlineData("a room's skill", "an outsider", 404)]
    [InlineData("a room's removed skill", "a member", 204)]
    [InlineData("a room's removed skill", "an outsider", 404)]
    [InlineData("the agent's own", "an admin", 204)]
    [InlineData("the agent's own", "the sharer", 204)]
    [InlineData("the agent's own", "another member", 403)]
    [InlineData("the agent's own, removed", "another member", 404)]
    public async Task who_may_undo(string skill, string caller, int expected)
    {
        var w = await f.SkillWorldAsync();
        // A solo room of member A: member B is outside it.
        var room = await f.CreateSharedRoomAsync(w.MemberA, "A's corner", [w.MemberA], [Agent]);
        var write = Write(w, room, w.MemberA);
        var source = (await CreateAsync(write, "deploy-checks", "body one")).Skill!;
        Guid change;
        Skill target;
        if (skill == "a room's skill")
        {
            change = Change(await PatchAsync(write, "deploy-checks", body: "body two"));
            target = source;
        }
        else if (skill == "a room's removed skill")
        {
            // A removed skill is seen by no one, so who may undo its removal is the room's alone: an outsider is told it is not there.
            change = Change(await RemoveAsync(write, "deploy-checks"));
            target = source;
        }
        else if (skill == "the agent's own, removed")
        {
            // A's only share undone removes it. Another member may see the agent's own skill, but may not undo its removal: a removed
            // skill is never "forbidden", only not there.
            (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);
            target = (await AgentSkillsAsync()).Single();
            (await UndoAsync(w.MemberA, (await VersionsAsync(target.Id)).Single().Id)).Status.ShouldBe(204);
            change = (await VersionsAsync(target.Id)).Last().Id;
        }
        else
        {
            // Shared twice, so undoing the second share is a restore, and the sharer is member A.
            (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);
            Change(await PatchAsync(write, "deploy-checks", body: "body two"));
            (await ShareAsync(w.MemberA, source.Id, 2)).Status.ShouldBe(200);
            target = (await AgentSkillsAsync()).Single();
            change = (await VersionsAsync(target.Id)).Last().Id;
        }
        var person = caller switch
        {
            "a member" or "the sharer" => w.MemberA,
            "an outsider" or "another member" => w.MemberB,
            _ => w.Admin,
        };
        var versions = (await VersionsAsync(target.Id)).Count;

        var reply = await UndoAsync(person, change);

        reply.Status.ShouldBe(expected, reply.Body);
        (await VersionsAsync(target.Id)).Count.ShouldBe(expected == 204 ? versions + 1 : versions);
        if (expected != 204) reply.Body.ShouldBe(ProblemBodies.For(expected), "a refusal says nothing but its status: the fixed RFC body");
    }

    /// <summary>
    /// The acts' gates ask whether the caller may see the skill as well as whether they may act: someone in the room whom a tag rule
    /// hides it from is told it is not there, by Delete, Undo and Share alike.
    /// </summary>
    [Theory]
    [InlineData("delete", "a member off the rule", 404)]
    [InlineData("delete", "a member on the rule", 204)]
    [InlineData("undo", "a member off the rule", 404)]
    [InlineData("undo", "a member on the rule", 204)]
    [InlineData("share", "the room's owner off the rule", 404)]
    [InlineData("share", "the room's owner on the rule", 200)]
    [InlineData("delete a removed skill", "a member off the rule", 404)]
    [InlineData("delete a removed skill", "a member on the rule", 204)]
    [InlineData("undo a removal", "a member off the rule", 404)]
    [InlineData("undo a removal", "a member on the rule", 204)]
    [InlineData("edit", "a member off the rule", 404)]
    [InlineData("edit", "a member on the rule", 204)]
    public async Task someone_in_the_room_the_skill_is_hidden_from_is_told_it_is_not_there(string act, string caller, int expected)
    {
        var w = await f.SkillWorldAsync();
        // Member A's room, with member B and the admin in it.
        var room = await f.CreateSharedRoomAsync(w.MemberA, "A's room", [w.MemberB, w.Admin], [Agent]);
        var person = act == "share" ? w.MemberA : w.MemberB;
        var hidden = expected == 404;
        // A rule shows "secret" to the admin, and to the caller only on the rows where they are on it.
        await f.TagRuleAsync(w.Admin, "secret", hidden ? [w.Admin] : [w.Admin, person]);
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(room), "deploy-checks", "1. Hidden.", tags: ["secret"]);
        var change = (await VersionsAsync(skill.Id)).Single().Id;
        // A removed skill is seen by no one; who may still erase it, or undo its removal, is whoever would see it live.
        if (act == "delete a removed skill") await f.DeleteSkillAsync(skill);
        if (act == "undo a removal") change = Change(await RemoveAsync(Write(w, room, w.Admin), "deploy-checks"));
        async Task<string> WorldAsync() => JsonSerializer.Serialize(new { skills = await SkillsAsync(), versions = await f.AllSkillVersionsAsync() });
        var before = await WorldAsync();

        var reply = act switch
        {
            "delete" or "delete a removed skill" => await EraseAsync(person, skill.Id),
            "undo" or "undo a removal" => await UndoAsync(person, change),
            "edit" => await EditAsync(person, skill.Id, new { version = 1, body = "1. Theirs." }),
            _ => await ShareAsync(person, skill.Id, 1),
        };

        reply.Status.ShouldBe(expected, $"{caller}: {reply.Body}");
        if (hidden)
        {
            reply.Body.ShouldBe(ProblemBodies.NotFound, "a refusal says nothing but its status: the fixed RFC body");
            (await WorldAsync()).ShouldBe(before);
        }
        else if (act.StartsWith("delete", StringComparison.Ordinal))
        {
            (await SkillsAsync()).ShouldBeEmpty("erased for good");
            (await f.AllSkillVersionsAsync()).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task undoing_the_only_share_stops_sharing_and_only_a_share_starts_it_again()
    {
        var w = await f.SkillWorldAsync();
        var source = (await CreateAsync(Write(w, w.PrivateA, w.MemberA), "deploy-checks")).Skill!;
        var otherChat = Use(w.Org, Agent, w.PrivateB, w.MemberB);
        (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);
        var shared = (await AgentSkillsAsync()).Single();
        Names(await f.SkillIndexAsync(otherChat)).ShouldBe(["deploy-checks"]);

        (await UndoAsync(w.MemberA, (await VersionsAsync(shared.Id)).Single().Id)).Status.ShouldBe(204);

        Names(await f.SkillIndexAsync(otherChat)).ShouldBeEmpty("it is not shared any more");
        (await HeadAsync(shared.Id)).DeletedAt.ShouldNotBeNull();
        Names(await f.SkillIndexAsync(Use(w.Org, Agent, w.PrivateA, w.MemberA))).ShouldBe(["deploy-checks"], "the room's copy stays");
        var removal = (await VersionsAsync(shared.Id)).Last();
        removal.Kind.ShouldBe(SkillChangeKind.Deleted);

        // Undoing the removal would share it again with nobody looking: a share is the only way, so it is refused.
        var back = await UndoAsync(w.MemberA, removal.Id);

        (back.Status, back.Body).ShouldBe((404, ProblemBodies.NotFound), "the decision's nothing to act on: the fixed RFC body");
        (await HeadAsync(shared.Id)).DeletedAt.ShouldNotBeNull();
        Names(await f.SkillIndexAsync(otherChat)).ShouldBeEmpty();
        // Control: a share does.
        var again = await ShareAsync(w.MemberA, source.Id, 1);
        again.Status.ShouldBe(200);
        again.SkillId.ShouldNotBe(shared.Id, "a new skill of that name: the removed one stays removed");
        Names(await f.SkillIndexAsync(otherChat)).ShouldBe(["deploy-checks"]);
    }

    [Theory]
    [InlineData("the same change twice")]
    [InlineData("an earlier change of a removed skill")]
    [InlineData("a removal that was undone")]
    public async Task an_undo_that_no_longer_applies_changes_nothing(string case_)
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var created = await CreateAsync(write, "deploy-checks");
        var id = created.Skill!.Id;
        Guid change;
        switch (case_)
        {
            case "the same change twice":
                change = Change(await PatchAsync(write, "deploy-checks", body: "2. Changed."));
                (await UndoAsync(w.MemberA, change)).Status.ShouldBe(204);
                break;
            case "an earlier change of a removed skill":
                change = Change(await PatchAsync(write, "deploy-checks", body: "2. Changed."));
                Change(await RemoveAsync(write, "deploy-checks"));
                break;
            default:
                var removal = Change(await RemoveAsync(write, "deploy-checks"));
                (await UndoAsync(w.MemberA, removal)).Status.ShouldBe(204);
                change = removal;
                break;
        }
        var before = JsonSerializer.Serialize(new { head = await HeadAsync(id), versions = await VersionsAsync(id) });

        var reply = await UndoAsync(w.MemberA, change);

        reply.Status.ShouldBe(404);
        reply.Body.ShouldBe(ProblemBodies.NotFound, "the decision's nothing to undo: the fixed RFC body, the same as the gate's");
        JsonSerializer.Serialize(new { head = await HeadAsync(id), versions = await VersionsAsync(id) }).ShouldBe(before);
    }

    [Fact]
    public async Task an_undo_whose_earlier_version_is_no_longer_kept_is_a_409()
    {
        var w = await f.SkillWorldAsync();
        // A skill at version 60 whose oldest kept version is 55 (the rest were pruned).
        var head = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "body", privateTo: w.MemberA);
        await HistoryAsync(head, 55, 60);
        var oldest = (await VersionsAsync(head.Id)).First();
        oldest.Number.ShouldBe(55);

        var refused = await UndoAsync(w.MemberA, oldest.Id);

        refused.Status.ShouldBe(409);
        refused.Title.ShouldBe(SkillCopy.VersionNotKept);
        (await HeadAsync(head.Id)).Version.ShouldBe(60);
        // Control: the next one has its earlier version, and is undone.
        (await UndoAsync(w.MemberA, (await VersionsAsync(head.Id))[1].Id)).Status.ShouldBe(204);
        var after = await HeadAsync(head.Id);
        after.Version.ShouldBe(61);
        (await VersionsAsync(head.Id)).Last().Body.ShouldBe("body 55");
    }

    [Fact]
    public async Task an_undo_on_a_skill_with_fifty_versions_keeps_the_newest_fifty()
    {
        var w = await f.SkillWorldAsync();
        var head = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "body", privateTo: w.MemberA);
        await HistoryAsync(head, 1, SkillLimits.MaxVersions);
        var newest = (await VersionsAsync(head.Id)).Last();

        (await UndoAsync(w.MemberA, newest.Id)).Status.ShouldBe(204);

        var history = await VersionsAsync(head.Id);
        history.Count.ShouldBe(SkillLimits.MaxVersions, "the oldest goes when the fifty-first is written");
        (history.First().Number, history.Last().Number, history.Last().Kind, history.Last().Body).ShouldBe((2, 51, SkillChangeKind.Restored, "body 49"));
        (await HeadAsync(head.Id)).Version.ShouldBe(51);
    }

    [Fact]
    public async Task bringing_a_removed_skill_back_never_makes_the_rooms_201st()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        await f.SeedManyAsync(w.Org, Agent, ReachOf(w.PrivateA), 199);
        // Skills of other reaches never count toward this room's limit.
        await f.SeedManyAsync(w.Org, Agent, ReachOf(w.PrivateB), 3, prefix: "b-room");
        await f.SeedManyAsync(w.Org, Agent, AgentReach, 3, prefix: "agents");
        Change(await CreateAsync(write, "deploy-checks"));
        var removal = Change(await RemoveAsync(write, "deploy-checks"));
        Change(await CreateAsync(write, "other-checks"));
        async Task<int> LiveAsync() => (await SkillsAsync()).Count(s => s.Reach == ReachOf(w.PrivateA) && s.DeletedAt == null);
        (await LiveAsync()).ShouldBe(200);

        var refused = await UndoAsync(w.MemberA, removal);

        refused.Status.ShouldBe(409);
        refused.Title.ShouldBe(SkillCopy.TooManyToBringBack);
        (await LiveAsync()).ShouldBe(200);
        // Control: with one removed, it comes back.
        Change(await RemoveAsync(write, "other-checks"));
        (await UndoAsync(w.MemberA, removal)).Status.ShouldBe(204);
        (await LiveAsync()).ShouldBe(200);
    }

    [Fact]
    public async Task undoing_the_restore_that_brought_a_skill_back_removes_it_again()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var chat = Use(w.Org, Agent, w.PrivateA, w.MemberA);
        var id = (await CreateAsync(write, "deploy-checks")).Skill!.Id;
        var removal = Change(await RemoveAsync(write, "deploy-checks"));
        (await UndoAsync(w.MemberA, removal)).Status.ShouldBe(204);
        var restore = (await VersionsAsync(id)).Last();
        restore.Kind.ShouldBe(SkillChangeKind.Restored);

        // Just before the restore the skill was removed: as it was then is removed again, a real change with a version of its own.
        (await UndoAsync(w.MemberA, restore.Id)).Status.ShouldBe(204);

        var history = await VersionsAsync(id);
        history.Select(v => v.Kind).ShouldBe([SkillChangeKind.Created, SkillChangeKind.Deleted, SkillChangeKind.Restored, SkillChangeKind.Deleted]);
        (history[3].By, history[3].Person, history[3].Body).ShouldBe((SkillAuthor.Person, w.MemberA, "1. Build.\n2. Ship."));
        history[2].UndoneAt.ShouldNotBeNull("the restore is marked undone");
        var after = await HeadAsync(id);
        (after.Version, after.CurrentVersion, after.LiveKey).ShouldBe((4, history[3].Id, $"{ReachOf(w.PrivateA)}|deploy-checks|{id:N}"));
        after.DeletedAt.ShouldNotBeNull("the skill is removed again");
        Names(await f.SkillIndexAsync(chat)).ShouldBeEmpty();
        (await UndoAsync(w.MemberA, restore.Id)).Status.ShouldBe(404, "an undone change is not undone twice");
        // Control: the new removal is a removal like any other, and undoing it brings the skill back.
        (await UndoAsync(w.MemberA, history[3].Id)).Status.ShouldBe(204);
        (await f.ViewSkillAsync(chat, "deploy-checks"))!.Body.ShouldBe("1. Build.\n2. Ship.");
    }

    /// <summary>
    /// An undo writes a version unless the skill would come out exactly as it is: live, with the same name, description, body, note and
    /// files. Each row changes one of them, or (a revert) none, because a later change already put it back.
    /// </summary>
    [Theory]
    [InlineData("only the name", true)]
    [InlineData("only the note", true)]
    [InlineData("only a file", true)]
    [InlineData("only the description", true)]
    [InlineData("whether it is live (the restore that brought it back)", true)]
    [InlineData("nothing (a later change already reverted it)", false)]
    public async Task an_undo_writes_a_version_unless_nothing_would_change(string differs, bool writes)
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var id = (await CreateAsync(write, "deploy-checks", "1. Build.")).Skill!.Id;
        Guid change;
        switch (differs)
        {
            case "only the name":
                change = Change(await WithStoreAsync(s => s.PatchAsync(write, "deploy-checks", null, null, null, null, "ship-checks", CancellationToken.None)));
                break;
            case "only the note":
                change = Change(await WithStoreAsync(s => s.SplitAsync(write, "deploy-checks", "1. Build.", "Ship from the lab bench.", CancellationToken.None)));
                break;
            case "only a file":
                change = Change(await WriteFileAsync(write, "deploy-checks", "references/a.md", "a"));
                break;
            case "only the description":
                change = Change(await PatchAsync(write, "deploy-checks", description: "Another description"));
                break;
            case "whether it is live (the restore that brought it back)":
                (await UndoAsync(w.MemberA, Change(await RemoveAsync(write, "deploy-checks")))).Status.ShouldBe(204);
                change = (await VersionsAsync(id)).Last().Id;
                break;
            default:
                change = Change(await PatchAsync(write, "deploy-checks", body: "2. Changed."));
                Change(await PatchAsync(write, "deploy-checks", body: "1. Build."));
                break;
        }
        var before = await VersionsAsync(id);
        var head = await HeadAsync(id);

        (await UndoAsync(w.MemberA, change)).Status.ShouldBe(204);

        var after = await VersionsAsync(id);
        after.Single(v => v.Id == change).UndoneAt.ShouldNotBeNull();
        if (writes)
        {
            after.Count.ShouldBe(before.Count + 1);
            var undoneTo = before.Single(v => v.Number == before.Single(x => x.Id == change).Number - 1);
            var written = after.Last();
            (written.Name, written.Description, written.Body, written.Note).ShouldBe((undoneTo.Name, undoneTo.Description, undoneTo.Body, undoneTo.Note));
            written.Files.ShouldBe(undoneTo.Files);
        }
        else
        {
            after.Count.ShouldBe(before.Count, "nothing would change, so no version is written");
            (await HeadAsync(id)).CurrentVersion.ShouldBe(head.CurrentVersion);
        }
    }

    /// <summary>
    /// An act that writes no version still stores the skill it left alone, so its version check runs: a change that lands between
    /// its read and its commit makes it the loser (a 409), and its mark is not kept.
    /// </summary>
    [Theory]
    [InlineData("a repeated share")]
    [InlineData("an undo already reverted")]
    public async Task an_act_that_changes_nothing_still_loses_to_a_change_that_lands_first(string act)
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        Task<Reply> quiet;
        Func<Task> unchanged;
        if (act == "a repeated share")
        {
            // The agent's own deploy-checks already holds what A's private skill holds: sharing it again changes nothing but its mark.
            var holder = await f.SeedSkillAsync(w.Org, Agent, AgentReach, "deploy-checks", "1. Build.");
            var source = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "1. Build.", privateTo: w.MemberA);
            var room = await f.CreateSharedRoomAsync(w.MemberA, "A's room", [w.MemberB], [Agent]);
            var other = await f.SeedSkillAsync(w.Org, Agent, ReachOf(room), "deploy-checks", "1. Something else.");
            var hold = f.CommitFailure.HoldNextCommit(u => u.UpdatesFor<Skill>().Any(s => s.Id == source.Id));
            quiet = ShareAsync(w.MemberA, source.Id, 1);
            await hold.Reached;
            (await ShareAsync(w.MemberA, other.Id, 1)).Status.ShouldBe(200);
            hold.Release();
            unchanged = async () =>
            {
                (await HeadAsync(source.Id)).SharedVersion.ShouldBeNull("the lost commit kept no mark");
                (await VersionsAsync(holder.Id)).Select(v => v.Body).ShouldBe(["1. Build.", "1. Something else."]);
            };
        }
        else
        {
            var id = (await CreateAsync(write, "deploy-checks", "1. Build.")).Skill!.Id;
            var reverted = Change(await PatchAsync(write, "deploy-checks", body: "2. Changed."));
            Change(await PatchAsync(write, "deploy-checks", body: "1. Build."));
            var hold = f.CommitFailure.HoldNextCommit(u => u.UpdatesFor<Skill>().Any(s => s.Id == id));
            quiet = UndoAsync(w.MemberA, reverted);
            await hold.Reached;
            Change(await PatchAsync(write, "deploy-checks", body: "3. Newer."));
            hold.Release();
            unchanged = async () =>
            {
                (await VersionsAsync(id)).Single(v => v.Id == reverted).UndoneAt.ShouldBeNull("the lost commit kept no mark");
                (await f.ViewSkillAsync(Use(w.Org, Agent, w.PrivateA, w.MemberA), "deploy-checks"))!.Body.ShouldBe("3. Newer.");
            };
        }

        var reply = await quiet;

        reply.Status.ShouldBe(409, reply.Body);
        await unchanged();
    }

    // ---- Delete ----

    // ---- Edit ----

    [Fact]
    public async Task an_edit_is_the_persons_version_and_can_be_undone()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var skill = (await CreateAsync(write, "mail-steps", "1. Mail bob@example.com.")).Skill!;
        skill.FindingKinds.ShouldBe([SpecificKind.Email]);

        (await EditAsync(w.MemberA, skill.Id, new { version = 1, body = "1. Mail the team.", description = "How to mail" })).Status.ShouldBe(204);

        var head = await HeadAsync(skill.Id);
        (head.Version, head.Description, head.FindingKinds.Count).ShouldBe((2, "How to mail", 0));
        var edit = (await VersionsAsync(skill.Id)).Single(v => v.Number == 2);
        (edit.Kind, edit.By, edit.Person, edit.Body).ShouldBe((SkillChangeKind.Patched, SkillAuthor.Person, w.MemberA, "1. Mail the team."));

        (await UndoAsync(w.MemberA, edit.Id)).Status.ShouldBe(204);
        (await VersionsAsync(skill.Id)).Single(v => v.Number == 3).Body.ShouldBe("1. Mail bob@example.com.");
    }

    [Fact]
    public async Task an_edit_over_a_newer_version_is_refused()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        var skill = (await CreateAsync(write, "ship-steps")).Skill!;
        await PatchAsync(write, "ship-steps", body: "1. Newer.");

        var reply = await EditAsync(w.MemberA, skill.Id, new { version = 1, body = "1. Over it." });

        (reply.Status, reply.Title).ShouldBe((409, SkillCopy.ChangedSinceOpened));
        (await VersionsAsync(skill.Id)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task someone_outside_the_room_cannot_edit_and_a_member_cannot_edit_the_agents_own()
    {
        var w = await f.SkillWorldAsync();
        var mine = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);
        var own = await f.SeedSkillAsync(w.Org, Agent, AgentReach, "own-steps", "1. Own.");
        var edit = new { version = 1, body = "1. Theirs." };

        (await EditAsync(w.MemberB, mine.Id, edit)).Status.ShouldBe(404);
        (await EditAsync(w.Admin, mine.Id, edit)).Status.ShouldBe(404);
        (await EditAsync(w.MemberA, own.Id, edit)).Status.ShouldBe(403);
        (await f.AllSkillVersionsAsync()).Count.ShouldBe(2);
        (await EditAsync(w.Admin, own.Id, edit)).Status.ShouldBe(204);
    }

    [Fact]
    public async Task an_edit_leaves_what_it_does_not_say()
    {
        var w = await f.SkillWorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", note: "Mine.", tags: ["work"], privateTo: w.MemberA,
            files: [new SkillFile("references/a.md", "one"), new SkillFile("references/b.md", "two")]);
        await f.UpdateSkillAsync(skill.Id, s => s.FromOutside = true);

        (await EditAsync(w.MemberA, skill.Id, new { version = 1, files = new[] { new { path = "references/b.md", text = "three" } } })).Status.ShouldBe(204);

        var head = await HeadAsync(skill.Id);
        (head.Tags.Single(), head.FromOutside, head.Name).ShouldBe(("work", true, "a-steps"));
        var now = (await VersionsAsync(skill.Id)).Single(v => v.Number == 2);
        (now.Body, now.Note).ShouldBe(("1. A.", "Mine."));
        now.Files.ShouldBe([new SkillFile("references/a.md", "one"), new SkillFile("references/b.md", "three")]);
        // Saying nothing new writes nothing.
        (await EditAsync(w.MemberA, skill.Id, new { version = 2, body = "1. A." })).Status.ShouldBe(204);
        (await VersionsAsync(skill.Id)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task an_edit_that_breaks_a_rule_is_refused()
    {
        var w = await f.SkillWorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "a-steps", "1. A.", privateTo: w.MemberA);

        (await EditAsync(w.MemberA, skill.Id, new { version = 1, body = "  " })).Title.ShouldBe(SkillCopy.EditBody);
        (await EditAsync(w.MemberA, skill.Id, new { version = 1, files = new[] { new { path = "references/new.md", text = "x" } } })).Title.ShouldBe(SkillCopy.EditFiles);
        (await VersionsAsync(skill.Id)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_person_deleting_a_skill_erases_every_version()
    {
        var w = await f.SkillWorldAsync();
        const string marker = "fennel-marker-0042";
        var room = await f.CreateSharedRoomAsync(w.MemberA, "A's corner", [w.MemberA], [Agent]);
        var write = Write(w, room, w.MemberA);
        var created = await CreateAsync(write, "deploy-checks", $"1. Water the {marker}.");
        await PatchAsync(write, "deploy-checks", body: $"1. Water the {marker} twice.");
        await PatchAsync(write, "deploy-checks", body: $"1. Water the {marker} thrice.");
        var other = (await CreateAsync(write, "other-checks", "1. Unrelated.")).Skill!;

        // Control: every version holds it before.
        (await f.RowsHoldingAsync(marker, "mt_doc_skill")).ShouldBeGreaterThanOrEqualTo(3);
        (await VersionsAsync(created.Skill!.Id)).Count.ShouldBe(3);

        (await EraseAsync(w.MemberA, created.Skill.Id)).Status.ShouldBe(204);

        (await f.RowsHoldingAsync(marker, "mt_doc_skill")).ShouldBe(0);
        (await SkillsAsync()).ShouldHaveSingleItem().Id.ShouldBe(other.Id);
        (await VersionsAsync(other.Id)).ShouldHaveSingleItem();
        (await f.AllSkillVersionsAsync()).ShouldAllBe(v => v.SkillId == other.Id, "no version of the erased skill is left");
    }

    [Fact]
    public async Task only_an_admin_deletes_an_agents_own_skill()
    {
        var w = await f.SkillWorldAsync();
        var source = (await CreateAsync(Write(w, w.PrivateA, w.MemberA), "deploy-checks")).Skill!;
        (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);
        var shared = (await AgentSkillsAsync()).Single();

        var another = await EraseAsync(w.MemberB, shared.Id);
        var sharer = await EraseAsync(w.MemberA, shared.Id);

        another.Status.ShouldBe(403);
        sharer.Status.ShouldBe(403, "the person who shared it is not an admin");
        (another.Body, sharer.Body).ShouldBe((ProblemBodies.Forbidden, ProblemBodies.Forbidden), "the fixed RFC body, nothing about the skill");
        (await AgentSkillsAsync()).ShouldHaveSingleItem();
        (await VersionsAsync(shared.Id)).ShouldHaveSingleItem();

        // Control: an admin deletes it, and every version of it; the room's copy is another skill and stays.
        (await EraseAsync(w.Admin, shared.Id)).Status.ShouldBe(204);
        (await AgentSkillsAsync()).ShouldBeEmpty();
        (await VersionsAsync(shared.Id)).ShouldBeEmpty();
        (await HeadAsync(source.Id)).ShouldNotBeNull();
        (await VersionsAsync(source.Id)).ShouldHaveSingleItem();
    }

    // ---- the races ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task two_shares_at_once_store_one_and_the_loser_is_a_409(bool withAnAgentsOwnSkillAlready)
    {
        var w = await f.SkillWorldAsync();
        var source = (await CreateAsync(Write(w, w.PrivateA, w.MemberA), "deploy-checks")).Skill!;
        if (withAnAgentsOwnSkillAlready) await f.SeedSkillAsync(w.Org, Agent, AgentReach, "deploy-checks", "1. Old.");

        // The gate holds the first save until the second has read the skill and come to save too.
        f.SkillGate.Arm();
        var first = ShareAsync(w.MemberA, source.Id, 1);
        await f.SkillGate.FirstHeld.WaitAsync(TimeSpan.FromSeconds(10));
        var second = ShareAsync(w.MemberA, source.Id, 1);
        var (won, lost) = (await first, await second);

        f.SkillGate.Held.ShouldBe(2, "the gate held both saves, so they collided");
        won.Status.ShouldBe(200, won.Body);
        lost.Status.ShouldBe(409, lost.Body);
        if (!withAnAgentsOwnSkillAlready)
            lost.Title.ShouldBe(SkillCopy.NameTakenNow, "both made a new skill of the name: the unique index refuses the second");
        var shared = (await AgentSkillsAsync()).ShouldHaveSingleItem();
        shared.Id.ShouldBe(won.SkillId);
        (await VersionsAsync(shared.Id)).Count(v => v.Kind == SkillChangeKind.Shared).ShouldBe(1);
        (await HeadAsync(source.Id)).SharedVersion.ShouldBe(1);
    }

    [Fact]
    public async Task a_name_race_on_undo_is_a_409()
    {
        var w = await f.SkillWorldAsync();
        var write = Write(w, w.PrivateA, w.MemberA);
        await CreateAsync(write, "deploy-checks");
        var removal = Change(await RemoveAsync(write, "deploy-checks"));
        f.Logs.Clear();

        // A create of the name is let through to its save first; the undo restoring the old skill reads the name as free, and loses.
        f.SkillGate.Arm();
        var create = CreateAsync(write, "deploy-checks", "1. Newer.");
        await f.SkillGate.FirstHeld.WaitAsync(TimeSpan.FromSeconds(10));
        var undo = UndoAsync(w.MemberA, removal);
        var (created, undone) = (await create, await undo);

        f.SkillGate.Held.ShouldBe(2, "the gate held both saves, so they collided");
        created.Result.ShouldBe(SkillResult.Done, created.Message);
        undone.Status.ShouldBe(409, undone.Body);
        undone.Title.ShouldBe(SkillCopy.NameTakenNow);
        (await f.ViewSkillAsync(Use(w.Org, Agent, w.PrivateA, w.MemberA), "deploy-checks"))!.Body.ShouldBe("1. Newer.");
        // The middleware logs the race once, at Information, without the name, and adds no error of its own: the only errors are
        // Marten's own record of the failed commands, as there were before it.
        f.Logs.Entries.Where(e => e.Contains("raced for one skill name")).ShouldHaveSingleItem().ShouldStartWith("Information ");
        f.Logs.Entries.Where(e => e.StartsWith("Error ") || e.StartsWith("Critical ")).ShouldAllBe(e => e.StartsWith("Error Marten.IDocumentStore"));
        f.Logs.Entries.Where(e => e.Contains("raced for one skill name")).ShouldAllBe(e => !e.Contains("deploy-checks"));
    }

    /// <summary>A unique violation on some other index than the skills' name key: not ours to turn into a 409.</summary>
    private static PostgresException OtherUniqueViolation() =>
        new("Test: some other unique index was violated.", "ERROR", "ERROR", "23505", constraintName: "some_other_index");

    [Theory]
    [InlineData("a room rename")]
    [InlineData("a share")]
    public async Task other_routes_and_other_unique_violations_answer_as_before(string route)
    {
        var w = await f.SkillWorldAsync();
        var source = await f.SeedSkillAsync(w.Org, Agent, ReachOf(w.PrivateA), "deploy-checks", "1. Build.", privateTo: w.MemberA);
        Reply reply;
        f.Logs.Clear();
        if (route == "a room rename")
        {
            f.CommitFailure.ArmCommit(u => u.AllChangedFor<Room>().Any(), OtherUniqueViolation);
            reply = await SendAsync(w.Admin, s => s.Put.Json(new { name = "A new name" }).ToUrl($"/api/rooms/{w.Shared}/name"));
        }
        else
        {
            f.CommitFailure.ArmCommit(u => u.AllChangedFor<Skill>().Any(), OtherUniqueViolation);
            reply = await ShareAsync(w.MemberA, source.Id, 1);
        }

        f.CommitFailure.Fired.ShouldBe(1, "the fault was raised by the commit under test");
        // Recorded before the handler existed: an unhandled failure, as the test host shows it (the developer exception page, which
        // names the exception). Neither is the 409 of the skills' name key.
        reply.Status.ShouldBe(500);
        reply.Body.ShouldContain("Test: some other unique index was violated.");
        reply.Body.ShouldNotContain(SkillCopy.NameTakenNow);
        (await AgentSkillsAsync()).ShouldBeEmpty();
        // Logged once, by the host, as with no middleware: nothing caught it, and nothing logged it again on the way out.
        var logged = f.Logs.Entries.Where(e => e.Contains(" exception: ") && e.Contains("Test: some other unique index was violated.")).ToList();
        logged.ShouldHaveSingleItem();
        f.Logs.Entries.ShouldNotContain(e => e.Contains("ExceptionHandler"));
    }

    // ---- the leak battery's counterpart: the head ----

    [Fact]
    public async Task a_share_stores_its_source_and_the_shared_skill_together_or_not_at_all()
    {
        var w = await f.SkillWorldAsync();
        var source = (await CreateAsync(Write(w, w.PrivateA, w.MemberA), "deploy-checks")).Skill!;
        f.CommitFailure.ArmInsert(d => d is SkillVersion { Kind: SkillChangeKind.Shared });

        var reply = await ShareAsync(w.MemberA, source.Id, 1);

        reply.Status.ShouldBe(500);
        (await AgentSkillsAsync()).ShouldBeEmpty();
        (await HeadAsync(source.Id)).SharedVersion.ShouldBeNull("the source's mark is part of the same commit");
        f.CommitFailure.Disarm();
        (await ShareAsync(w.MemberA, source.Id, 1)).Status.ShouldBe(200);
        (await HeadAsync(source.Id)).SharedVersion.ShouldBe(1);
    }
}
