using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, lists: a list is shared storage, like a workspace. A change to it records the tags of what the changing
/// turn had read, and whether it had no guest listening; a read of it carries those tags, and is held back from a guest
/// when the list was written with none. The family room: Jeff and Amanda, with <c>work</c> visible only to Jeff unless
/// a test widens it.
/// </summary>
[Collection("meshstead")]
public class ListTaintTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["list_read", "list_add", "list_done"];

    private static string Args(object o) => JsonSerializer.Serialize(o);

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private async Task WorkVisibleToAsync(Guid admin, params Guid[] people) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new[] { new { tag = "work", visibleOnlyTo = people } }).ToUrl("/api/circle/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    private async Task SetPeopleAsync(Guid admin, Guid room, params Guid[] people) =>
        await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    /// <summary>Someone asks jules, in a new thread of <paramref name="room"/>, for one call; its stored result and the prompt after it.</summary>
    private async Task<(ToolCallCompleted Result, List<string> Next)> AskInNewThreadAsync(Guid person, Guid room, string tool, string args)
    {
        var thread = await f.StartThreadAsync(person, room, "Later");
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", tool, args)]), new FakeStep("done"));
        await f.PostAndWaitAsync(person, thread, "@jules have a look");
        var result = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Single();
        return (result, f.Model.Calls[before + 1].Everything().ToList());
    }

    /// <summary>While Amanda may see work, a room turn reads a work message and puts what it says on the room's list.</summary>
    private async Task<Family> WorkListAsync()
    {
        var fam = await FamilyAsync();
        await WorkVisibleToAsync(fam.Jeff, fam.Jeff, fam.Amanda);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "the launch code is in the work notes", tags: ["work"]);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "list_add", Args(new { name = "Plans", items = new[] { "launch 4242" } }))]),
            new FakeStep("added"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules put it on the plans");
        return fam;
    }

    [Fact]
    public async Task a_list_written_after_reading_a_work_tagged_message_is_withheld_from_an_audience_the_tag_hides()
    {
        var fam = await WorkListAsync();
        await f.WorkTagRuleAsync(fam.Jeff);

        var (read, next) = await AskInNewThreadAsync(fam.Jeff, fam.G, "list_read", Args(new { name = "Plans" }));
        read.Content.ShouldContain("launch 4242");
        read.Scope.ShouldBe($"room:{fam.G}");
        read.Tags.ShouldContain("work");
        next.ShouldContain(PromptBuilder.WithheldResult);
        next.ShouldNotContain(t => t.Contains("4242"));

        // The room's own lists, read without a name, carry it too.
        var (listed, afterListing) = await AskInNewThreadAsync(fam.Jeff, fam.G, "list_read", "{}");
        listed.Content.ShouldContain("launch 4242");
        listed.Tags.ShouldContain("work");
        afterListing.ShouldNotContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task the_same_list_is_readable_by_an_audience_the_tag_does_not_hide()
    {
        var fam = await WorkListAsync();
        await f.WorkTagRuleAsync(fam.Jeff);

        // Jeff alone, in his own conversation: the room's list by name, and work is his to see.
        var (read, next) = await AskInNewThreadAsync(fam.Jeff, fam.PJ, "list_read", Args(new { name = "Plans" }));

        read.Scope.ShouldBe($"room:{fam.G}");
        read.Tags.ShouldContain("work");
        next.ShouldContain(t => t.Contains("launch 4242"));
    }

    [Fact]
    public async Task a_list_written_with_no_guest_present_is_held_back_from_a_guest()
    {
        var fam = await FamilyAsync();
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "list_add", Args(new { name = "Plans", items = new[] { "launch 4242" } }))]),
            new FakeStep("added"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules put it on the plans");

        await SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        var (read, next) = await AskInNewThreadAsync(fam.Jeff, fam.G, "list_read", Args(new { name = "Plans" }));
        read.Outcome.ShouldBe(ToolOutcome.Failed);
        read.Content.ShouldBe(ListTools.GuestText);
        next.ShouldNotContain(t => t.Contains("4242"));

        var (listed, _) = await AskInNewThreadAsync(fam.Jeff, fam.G, "list_read", "{}");
        listed.Content.ShouldNotContain("4242");
        listed.Content.ShouldContain("Plans");
    }

    [Fact]
    public async Task a_list_written_with_the_guest_present_is_readable_while_they_are()
    {
        var fam = await FamilyAsync();
        await SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "list_add", Args(new { name = "Plans", items = new[] { "launch 4242" } }))]),
            new FakeStep("added"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules put it on the plans");

        var (read, next) = await AskInNewThreadAsync(fam.Jeff, fam.G, "list_read", Args(new { name = "Plans" }));

        read.Outcome.ShouldBe(ToolOutcome.Succeeded);
        read.Content.ShouldContain("launch 4242");
        next.ShouldContain(t => t.Contains("launch 4242"));
    }

    [Fact]
    public async Task two_changes_to_a_list_at_once_both_leave_their_tags()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var group = new ListTestData.Where(circle, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]);
        for (var round = 0; round < 10; round++)
        {
            var name = $"Plans {round}";
            await f.SeedListAsync(circle, $"room:{fam.G}", name, fam.Jeff, "first");
            ExecuteTool Add(string item, string tag) =>
                group.ListCall("list_add", Args(new { name, items = new[] { item } }), callId: $"c-{tag}") with { SourceTags = [tag] };

            var replies = await Task.WhenAll(f.InvokeListAsync(Add("one", "work")), f.InvokeListAsync(Add("two", "health")));
            replies.ShouldAllBe(r => r.Outcome == ToolOutcome.Succeeded, $"round {round}");

            // Read with no tags of its own: what it carries is the list's.
            var read = await f.ExecutedListAsync(group.ListCall("list_read", Args(new { name })));
            read.Tags.Order(StringComparer.Ordinal).ToList().ShouldBe(["health", "work"], $"round {round}");
        }
    }

    [Fact]
    public async Task ticking_items_off_records_the_tags_too_and_a_read_changes_nothing()
    {
        var fam = await FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        var group = new ListTestData.Where(circle, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]);
        await f.SeedListAsync(circle, $"room:{fam.G}", "Plans", fam.Jeff, "first", "second");

        // A tagged read leaves the list as it was; a tagged change marks it.
        await f.ExecutedListAsync(group.ListCall("list_read", Args(new { name = "Plans" })) with { SourceTags = ["health"] });
        (await f.ExecutedListAsync(group.ListCall("list_read", Args(new { name = "Plans" })))).Tags.ShouldBeEmpty();
        var done = await f.ExecutedListAsync(group.ListCall("list_done", Args(new { name = "Plans", items = new[] { "first" } })) with { SourceTags = ["work"] });
        done.Outcome.ShouldBe(ToolOutcome.Succeeded);

        (await f.ExecutedListAsync(group.ListCall("list_read", Args(new { name = "Plans" })))).Tags.ShouldBe(["work"]);
    }
}
