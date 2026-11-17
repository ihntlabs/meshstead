using System.Text.Json;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The skills index in the head of real turns (skills spec §2; Global Constraints, "The head and the cache"): it lists only the
/// skills usable in the conversation, it closes the head, everything before it is the same in every room, a patch leaves it
/// byte-identical, and it is read again at every step. "Head" is the first message of a model call.
/// </summary>
[Collection("meshstead")]
public class SkillHeadTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // write_file brings the workspace block and the script sentence, share_file the files block: the skills block must follow both.
    private static readonly string[] Tools = [SkillTools.View, SkillTools.Manage, "write_file", "share_file"];

    private const string SkillsHeading = "\n\n## Skills\n";

    /// <summary>A write by the agent in <paramref name="room"/>, heard by <paramref name="audience"/> (the first is the speaker).</summary>
    private static SkillWrite Write(SkillWorld w, Guid room, params Guid[] audience) =>
        new(Use(w.Org, SkillWorld.Agent, room, audience), SkillAuthor.Agent, new PersonId(audience[0]), new ThreadId(Guid.NewGuid()),
            new TurnId(Guid.NewGuid()), "call_1", [], ReadPrivate: false);

    /// <summary>One write through the host's store; it must be done.</summary>
    private async Task StoreAsync(Func<SkillStore, Task<SkillOutcome>> act)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var outcome = await act(scope.ServiceProvider.GetRequiredService<SkillStore>());
        outcome.Result.ShouldBe(SkillResult.Done, outcome.Message);
    }

    /// <summary>A one-step turn by <paramref name="person"/> in <paramref name="room"/>; returns its head.</summary>
    private async Task<string> TurnHeadAsync(Guid person, Guid room, Guid? inThread = null)
    {
        var thread = inThread ?? await f.StartThreadAsync(person, room);
        var first = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("ok"));
        await f.PostAndWaitAsync(person, thread, "@helper hello");
        f.Model.Calls.Count.ShouldBe(first + 1, "one model call");
        return f.Model.Calls[first][0].Text;
    }

    private static string Block(IReadOnlyList<SkillIndexLine> lines) => PlatformPrompt.Skills(Tools, lines)!.Text;

    [Theory]
    [InlineData("patch")]
    [InlineData("rename")]
    [InlineData("description")]
    [InlineData("new skill")]
    [InlineData("delete")]
    public async Task patching_a_skill_body_leaves_the_head_byte_identical(string change)
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: Tools);
        var inA = Write(w, w.PrivateA, w.MemberA);
        await StoreAsync(s => s.CreateAsync(inA, "deploy-steps", "Before a deploy", "1. Build.\n2. Ship.", CancellationToken.None));
        var before = await TurnHeadAsync(w.MemberA, w.PrivateA);
        before.ShouldContain("\ndeploy-steps — Before a deploy", Case.Sensitive);

        switch (change)
        {
            case "patch":
                await StoreAsync(s => s.PatchAsync(inA, "deploy-steps", "2. Ship.", "2. Ship and tell.", null, null, null, CancellationToken.None));
                await StoreAsync(s => s.PatchAsync(inA, "deploy-steps", null, null, "1. Build.\n2. Test.\n3. Ship.", null, null, CancellationToken.None));
                await StoreAsync(s => s.WriteFileAsync(inA, "deploy-steps", "references/hosts.md", "The hosts.", CancellationToken.None));
                await StoreAsync(s => s.SplitAsync(inA, "deploy-steps", "1. Build.\n2. Ship.", "This room's specifics.", CancellationToken.None));
                break;
            case "rename":
                await StoreAsync(s => s.PatchAsync(inA, "deploy-steps", null, null, null, null, "release-steps", CancellationToken.None));
                break;
            case "description":
                await StoreAsync(s => s.PatchAsync(inA, "deploy-steps", null, null, null, "Before every deploy", null, CancellationToken.None));
                break;
            case "new skill":
                await StoreAsync(s => s.CreateAsync(inA, "backup-steps", "Make a backup", "1. Copy.", CancellationToken.None));
                break;
            case "delete":
                await StoreAsync(s => s.DeleteAsync(inA, "deploy-steps", CancellationToken.None));
                break;
        }

        var after = await TurnHeadAsync(w.MemberA, w.PrivateA);
        if (change == "patch")
            after.ShouldBe(before);
        else
            after.ShouldNotBe(before, "a control: the index changes when a skill is added, removed, renamed or redescribed");
    }

    [Fact]
    public async Task the_index_lists_only_skills_usable_in_this_conversation()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: Tools);
        const string Name = "quokka-ledger";
        const string Description = "Marker description: tangerine lighthouse";
        await StoreAsync(s => s.CreateAsync(Write(w, w.PrivateA, w.MemberA), Name, Description, "1. Open the vault.", CancellationToken.None));

        var otherMembers = await TurnHeadAsync(w.MemberB, w.PrivateB);
        var shared = await TurnHeadAsync(w.MemberA, w.Shared);
        var own = await TurnHeadAsync(w.MemberA, w.PrivateA);

        foreach (var head in new[] { otherMembers, shared })
        {
            head.ShouldNotContain(Name);
            head.ShouldNotContain(Description);
            head.ShouldEndWith(Block([]), customMessage: "no skill is usable there");
        }
        // Control: the member's own private chat lists it.
        own.ShouldEndWith(Block([new(Name, Description)]));
        own.ShouldContain($"{Name} — {Description}");
    }

    [Fact]
    public async Task the_head_before_the_skills_block_is_the_same_in_every_room()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: Tools);
        await StoreAsync(s => s.CreateAsync(Write(w, w.PrivateA, w.MemberA), "a-steps", "Member A's steps", "1. A.", CancellationToken.None));
        await StoreAsync(s => s.CreateAsync(Write(w, w.Shared, w.MemberA, w.MemberB, w.Admin), "shared-steps", "The room's steps", "1. S.",
            CancellationToken.None));

        var heads = new[]
        {
            (Head: await TurnHeadAsync(w.MemberA, w.PrivateA), Lines: new SkillIndexLine[] { new("a-steps", "Member A's steps") }),
            (Head: await TurnHeadAsync(w.MemberB, w.PrivateB), Lines: []),
            (Head: await TurnHeadAsync(w.MemberA, w.Shared), Lines: [new("shared-steps", "The room's steps")]),
            (Head: await TurnHeadAsync(w.MemberB, w.OtherShared), Lines: []),
        };

        var toolResults = PlatformPrompt.For(Tools, true).Single(b => b.Key == PlatformPrompt.ToolResultsKey).Text;
        var before = heads[0].Head[..heads[0].Head.IndexOf(SkillsHeading, StringComparison.Ordinal)];
        before.ShouldEndWith(toolResults, customMessage: "the skills block follows the tool-results rule");
        foreach (var (head, lines) in heads)
            head.ShouldBe(before + "\n\n" + Block(lines));
        // Control: the rooms' indexes do differ, so the shared part is not the whole head.
        heads.Select(h => h.Head).Distinct().Count().ShouldBe(3);
    }

    /// <summary>
    /// Only the skills whose lines are in the head add their tags to what the turn read (F8). Two skills of the same agent that a
    /// shared-room turn may not use, one by its reach (member A's private chat) and one by a tag rule (the agent's own, on a rule of
    /// member A alone), add nothing; the room's own tagged skill, which is in the head, adds its tag.
    /// </summary>
    [Fact]
    public async Task an_unusable_skill_adds_no_tag()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: Tools);
        await f.TagRuleAsync(w.Admin, "ruled", w.MemberA);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "a-only-steps", "1. A.", description: "Member A's steps",
            tags: ["private-a"], privateTo: w.MemberA);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, "agent", "ruled-steps", "1. R.", description: "On a rule of one", tags: ["ruled"]);
        await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.Shared), "room-steps", "1. S.", description: "The room's steps",
            tags: ["work"]);

        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);
        var head = await TurnHeadAsync(w.MemberA, w.Shared, thread);

        head.ShouldEndWith(Block([new("room-steps", "The room's steps")]), Case.Sensitive, "only the room's skill is usable here");
        (await f.ThreadEventsAsync(thread)).OfType<TurnStepDecided>().ShouldHaveSingleItem().SourceTags.ShouldBe(["work"],
            "control: the skill in the head adds its tag; the two that are not add nothing");
        (await f.AgentMessagesAsync(thread)).ShouldHaveSingleItem().Tags.ShouldBe(["work"]);
    }

    [Fact]
    public async Task the_index_shows_a_skill_saved_earlier_in_the_same_turn()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: Tools);
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        var first = f.Model.Calls.Count;
        var save = new FakeCall("c1", SkillTools.Manage,
            JsonSerializer.Serialize(new { action = "create", name = "dated-backup", description = "Make a dated tarball", body = "1. tar." }));
        f.Model.Script(new FakeStep(Calls: [save]), new FakeStep("Saved."));

        await f.PostAndWaitAsync(w.MemberA, thread, "Save the steps as a skill.");

        (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Succeeded);
        f.Model.Calls.Count.ShouldBe(first + 2, "the save's step and the answer's");
        // Control: step 1's head was built before the save.
        f.Model.Calls[first][0].Text.ShouldEndWith(Block([]), Case.Sensitive);
        f.Model.Calls[first + 1][0].Text.ShouldEndWith(Block([new("dated-backup", "Make a dated tarball")]), Case.Sensitive);
    }
}
