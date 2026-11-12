using System.Text.Json;
using Marten;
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

        // The listing doesn't name it: it says only how many can't be used.
        var (listed, _) = await AskInNewThreadAsync(fam.Jeff, fam.G, "list_read", "{}");
        listed.Content.ShouldNotContain("4242");
        listed.Content.ShouldNotContain("Plans");
        listed.Content.ShouldContain("1 list here can't be used while a guest is here.");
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

    /// <summary>A room list written by a turn with no guest listening, and a guest-present call in the family room.</summary>
    private async Task<(ListTestData.Where WithGuest, Guid Circle)> BlockedListAsync(Family fam, bool guestFromTheStart = false)
    {
        var circle = await f.CircleOfAsync(fam.Jeff);
        var withGuest = new ListTestData.Where(circle, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda, fam.Gus]);
        if (guestFromTheStart) await SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        var writer = guestFromTheStart ? withGuest : new ListTestData.Where(circle, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]);
        var made = await f.ExecutedListAsync(writer.ListCall("list_add", Args(new { name = "Plans", items = new[] { "launch", "picnic" } }))
            with { AudienceHasGuest = guestFromTheStart });
        made.Outcome.ShouldBe(ToolOutcome.Succeeded);
        // Gus is in the room now: its turns speak to a guest.
        if (!guestFromTheStart) await SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        return (withGuest, circle);
    }

    private ExecuteTool AsGuestPresent(ExecuteTool cmd) => cmd with { AudienceHasGuest = true };

    private async Task<SharedList> PlansAsync(Guid circle)
    {
        await using var q = f.Query();
        return (await q.Query<SharedList>().Where(l => l.CircleId == circle && l.NameKey == "plans").ToListAsync()).Single();
    }

    [Fact]
    public async Task a_guest_present_change_to_a_list_written_without_one_is_refused_before_anything_changes()
    {
        var fam = await FamilyAsync();
        var (withGuest, circle) = await BlockedListAsync(fam);
        var before = await PlansAsync(circle);

        foreach (var (tool, args) in new[]
        {
            ("list_add", Args(new { name = "Plans", items = Enumerable.Range(0, 50).Select(i => $"x{i}").ToArray() })),
            ("list_done", Args(new { name = "Plans", items = new[] { "launch", "not there" } })),
            ("list_clear", Args(new { name = "Plans" })),
        })
        {
            // A ToolExecuted, not an approval card: the clear is refused before anyone is asked.
            var refused = await f.ExecutedListAsync(AsGuestPresent(withGuest.ListCall(tool, args)));
            refused.Outcome.ShouldBe(ToolOutcome.Failed, tool);
            refused.Content.ShouldBe(ListTools.GuestText, tool);
        }

        var after = await PlansAsync(circle);
        after.Items.Select(i => (i.Text, i.Done)).ShouldBe(before.Items.Select(i => (i.Text, i.Done)));
        after.Tags.ShouldBe(before.Tags);
    }

    [Fact]
    public async Task the_write_itself_refuses_a_list_written_without_a_guest_while_one_is_listening()
    {
        // The second check, on the list as the write just loaded it: what the approval check found may have changed since.
        var fam = await FamilyAsync();
        var (withGuest, circle) = await BlockedListAsync(fam);
        await using var scope = f.Host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ToolCallScope>().AudienceHasGuest = true;
        var store = scope.ServiceProvider.GetRequiredService<ListStore>();
        var ctx = withGuest.Context();
        var room = Scope.Room(new RoomId(fam.G));

        (await store.AddAsync(ctx, "Plans", ["more"], room, DateTimeOffset.UtcNow, default)).Kind.ShouldBe(ListChangeKind.GuestBlocked);
        (await store.MarkDoneAsync(ctx, "Plans", ["launch"], room, DateTimeOffset.UtcNow, default)).Kind.ShouldBe(ListChangeKind.GuestBlocked);
        (await store.DeleteAsync(ctx, "Plans", room, default)).Kind.ShouldBe(ListChangeKind.GuestBlocked);

        var after = await PlansAsync(circle);
        after.Items.Select(i => i.Text).ShouldBe(["launch", "picnic"]);
        after.Items.ShouldAllBe(i => !i.Done);
    }

    [Fact]
    public async Task a_list_written_with_the_guest_present_can_be_changed_while_they_are()
    {
        var fam = await FamilyAsync();
        var (withGuest, circle) = await BlockedListAsync(fam, guestFromTheStart: true);

        var added = await f.ExecutedListAsync(AsGuestPresent(withGuest.ListCall("list_add", Args(new { name = "Plans", items = new[] { "more" } }))));
        added.Outcome.ShouldBe(ToolOutcome.Succeeded);
        var done = await f.ExecutedListAsync(AsGuestPresent(withGuest.ListCall("list_done", Args(new { name = "Plans", items = new[] { "launch" } }))));
        done.Outcome.ShouldBe(ToolOutcome.Succeeded);
        // The clear asks for approval, as it always does.
        (await f.ExecuteListAsync(AsGuestPresent(withGuest.ListCall("list_clear", Args(new { name = "Plans" }))))).ShouldBeOfType<ToolApprovalNeeded>();

        (await PlansAsync(circle)).Items.Select(i => (i.Text, i.Done)).ShouldBe([("launch", true), ("picnic", false), ("more", false)]);
    }

    [Fact]
    public async Task the_owner_alone_can_clear_a_closed_list_and_a_new_one_of_that_name_starts_unmarked()
    {
        var fam = await FamilyAsync();
        var (withGuest, circle) = await BlockedListAsync(fam);
        var jeffAlone = new ListTestData.Where(circle, fam.PJ, fam.Jeff, [fam.Jeff]);

        // From his own conversation, with no guest listening, Jeff clears the room's list (approved for the room).
        var cleared = await f.ExecutedListAsync(jeffAlone.ListCall("list_clear", Args(new { name = "Plans" }),
            approved: true, approvedTarget: $"room:{fam.G}"));
        cleared.Outcome.ShouldBe(ToolOutcome.Succeeded);

        // A new list of that name, made with the guest there, is theirs to use.
        (await f.ExecutedListAsync(AsGuestPresent(withGuest.ListCall("list_add", Args(new { name = "Plans", items = new[] { "games" } })))))
            .Outcome.ShouldBe(ToolOutcome.Succeeded);
        var read = await f.ExecutedListAsync(AsGuestPresent(withGuest.ListCall("list_read", Args(new { name = "Plans" }))));
        read.Outcome.ShouldBe(ToolOutcome.Succeeded);
        read.Content.ShouldContain("games");
    }

    [Fact]
    public async Task a_guest_present_change_from_another_room_asks_nobody_and_is_refused()
    {
        // Gus is in the family room and in a second room with Jeff and Amanda. The family room's list was written with no
        // guest; from the second room it is another scope's list, so a change would otherwise ask for approval.
        var fam = await FamilyAsync();
        await BlockedListAsync(fam);
        var den = await f.CreateGroupRoomAsync(fam.Jeff, "Den", [fam.Jeff, fam.Amanda, fam.Gus], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, den);

        f.Model.Script(new FakeStep(Calls:
        [
            new FakeCall("a1", "list_add", Args(new { name = "Plans", items = new[] { "more" } })),
            new FakeCall("d1", "list_done", Args(new { name = "Plans", items = new[] { "launch" } })),
        ]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules update the plans");

        var events = await f.ThreadEventsAsync(thread);
        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        foreach (var id in new[] { "a1", "d1" })
        {
            var refused = events.OfType<ToolCallCompleted>().Single(c => c.CallId == id);
            refused.Outcome.ShouldBe(ToolOutcome.Failed, id);
            refused.Content.ShouldBe(ListTools.GuestText, id);
        }
    }
}
