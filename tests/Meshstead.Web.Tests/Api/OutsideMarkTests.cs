using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Marten;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The chat's mark of having read outside content (authority slice 2, Task 1): one stored fact on the chat,
/// <see cref="ConversationThread.ReadOutsideAt"/>, set by the thread's own projection the first time a result from outside or a job's
/// post that is not a trigger is recorded in it, and never cleared. Full runs with the fake model and the stub web. Every row reads the
/// stored chat and asserts <see cref="ConversationThread.ReadOutsideAt"/> absent before the act and set after it: a chat not started
/// through a start reads as marked by default, so <see cref="ConversationThread.ReadOutside"/> alone would pass with the projection gone.
/// </summary>
[Collection("meshstead")]
public class OutsideMarkTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly DateTimeOffset T0 = JobTestData.MondayAt8NewYork;

    private static FakeCall Calling(string id, string tool, string args = "{}") => new(id, tool, args);

    private async Task<ConversationThread> ThreadAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(id)).ShouldNotBeNull();
    }

    private async Task<Room> RoomAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Room>(id)).ShouldNotBeNull();
    }

    /// <summary>The chat as stored has no mark, and keeps it (it is not a chat from before the mark: that would read as marked).</summary>
    private async Task ShouldBeCleanAsync(Guid thread)
    {
        var stored = await ThreadAsync(thread);
        (stored.OutsideTracked, stored.ReadOutsideAt, stored.ReadOutside).ShouldBe((true, (DateTimeOffset?)null, false));
    }

    /// <summary>In the shared room, the agent calls <c>outside_result_tool</c> and answers "done": the chat is marked at that result.</summary>
    private async Task<DateTimeOffset> MarkAsync(Family fam, Guid thread)
    {
        f.Model.Script(new FakeStep(Calls: [Calling("c1", "outside_result_tool")]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules look it up");
        var at = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Last(c => c.CallId == "c1").At;
        (await ThreadAsync(thread)).ReadOutsideAt.ShouldBe(at);
        return at;
    }

    [Fact]
    public async Task reading_a_web_page_marks_the_chat()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [WebFetchTool.Name]);
        f.WebFetch.Resolver.Answer("a.example", "93.184.216.34");
        f.WebFetch.Web.Page("a.example", "/page", "text/plain", "a page");
        await ShouldBeCleanAsync(fam.GThread);

        // The address is the person's own, so it is fetched with no card.
        f.Model.Script(new FakeStep(Calls: [Calling("c1", WebFetchTool.Name, """{"url":"http://a.example/page"}""")]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules read http://a.example/page please");

        var fetch = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c1");
        (fetch.Outcome, fetch.Outside).ShouldBe((ToolOutcome.Succeeded, true));
        var stored = await ThreadAsync(fam.GThread);
        (stored.ReadOutsideAt, stored.ReadOutside).ShouldBe(((DateTimeOffset?)fetch.At, true));
    }

    /// <summary>
    /// A gated job's run, as <c>JobCheckTests</c> runs one: its turn's first step reads the check's output through <c>job_check</c>. The
    /// Briefs chat is made first by another job of the same owner, whose trigger alone leaves it clean.
    /// </summary>
    [Fact]
    public async Task a_job_check_result_marks_its_chat()
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        f.WebFetch.Resolver.Answer("shop.example", "93.184.216.34");
        f.WebFetch.Web.Page("shop.example", "/price", "text/plain", "Price: 10");
        var plain = JobTestData.Weekly(w, "Weekly summary", "Summarise the week.");
        var watch = JobTestData.Weekly(w, "Price check", "Tell me only what changed and matters.");
        watch.Schedule = new JobSchedule("*/10 * * * *", null);
        watch.Check = new JobCheck(["http://shop.example/price"], null);
        watch.NextRunAt = T0.AddMinutes(10);
        await f.InsertJobsAsync(plain, watch);
        f.Model.Reply = _ => "all done";

        await f.TickJobsAsync(T0.AddSeconds(5));
        var briefs = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
        (await f.JobAsync(plain.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
        await ShouldBeCleanAsync(briefs);

        await f.TickJobsAsync(T0.AddMinutes(10).AddSeconds(5));

        (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldBe(briefs, "the check's run posts in the same chat");
        var read = (await f.ThreadEventsAsync(briefs)).OfType<ToolCallCompleted>().Single(c => c.CallId == "job_check_1");
        (read.Outcome, read.Content, read.Outside).ShouldBe((ToolOutcome.Succeeded, "Price: 10", true));
        (await ThreadAsync(briefs)).ReadOutsideAt.ShouldBe(read.At);
    }

    [Fact]
    public async Task a_result_that_says_it_came_from_outside_marks_the_chat_whatever_its_tool_declares()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["outside_result_tool"]);
        f.Tools.OutsideResult.Definition.BringsOutsideContent.ShouldBeFalse("the tool declares nothing: only its result says so");
        await ShouldBeCleanAsync(fam.GThread);

        f.Model.Script(new FakeStep(Calls: [Calling("c1", "outside_result_tool")]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules look it up");

        var result = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c1");
        (result.Outcome, result.Content, result.Outside).ShouldBe((ToolOutcome.Succeeded, "from outside", true));
        var stored = await ThreadAsync(fam.GThread);
        (stored.ReadOutsideAt, stored.ReadOutside).ShouldBe(((DateTimeOffset?)result.At, true));
    }

    [Fact]
    public async Task the_same_tool_without_the_flag_leaves_the_chat_clean()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["outside_result_tool"]);
        f.Tools.OutsideResult.FromOutside = false;
        await ShouldBeCleanAsync(fam.GThread);

        f.Model.Script(new FakeStep(Calls: [Calling("c1", "outside_result_tool")]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules look it up");

        var result = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c1");
        (result.Outcome, result.Content, result.Outside).ShouldBe((ToolOutcome.Succeeded, "from outside", false));
        await ShouldBeCleanAsync(fam.GThread);
    }

    /// <summary>
    /// A write's call is claimed and its answer stored before the answer goes back (<see cref="ToolRun"/>). The first delivery's answer is
    /// not recorded (it comes before the turn is written, so the turn side finds no call to complete), as
    /// <c>ExecuteToolTests.a_write_call_redelivered_after_its_start_time_gets_its_answer_again</c> sets up a redelivery. The second
    /// delivery runs nothing: it is answered from the stored run, and that answer still carries the mark.
    /// </summary>
    [Fact]
    public async Task a_redelivered_call_answered_from_its_run_still_marks_the_chat()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["outside_write_tool"]);
        var thread = fam.GThread;
        var chat = await ThreadAsync(thread);
        var turn = Guid.NewGuid();
        var call = new ExecuteTool(thread, turn, 1, new ToolCall("c1", "outside_write_tool", "{}"),
            new TurnContextWire(chat.OrgId, chat.RoomId, thread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", turn), f.Clock.GetUtcNow().AddMinutes(1));

        // The first delivery runs the tool and stores its answer; nothing records it in the chat.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(call);
        f.Tools.OutsideWrite.Runs.ShouldBe(1);
        await using (var q = f.Query())
        {
            var run = (await q.LoadAsync<ToolRun>(ToolRun.IdFor(turn, "c1"))).ShouldNotBeNull();
            run.Reply.ShouldNotBeNull().Content.ShouldBe("written from outside");
        }
        (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().ShouldBeEmpty();
        await ShouldBeCleanAsync(thread);

        // The turn that asked for it, with a second call still open so that this one's answer ends nothing.
        var trigger = await f.SeedMessageAsync(thread, fam.Jeff, "@jules write it down");
        var now = f.Clock.GetUtcNow();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.Append(thread,
                new TurnStarted(turn, fam.Jeff, "jules", trigger, At: now, Audience: [fam.Jeff, fam.Amanda]),
                new TurnStepDecided(turn, 1, trigger, "jules", null,
                    [new RequestedCall("c1", "outside_write_tool", "{}"), new RequestedCall("c2", "echo_tool", "{}")], null, [], now));
            await session.SaveChangesAsync();
        }
        await ShouldBeCleanAsync(thread);

        // Delivered again: answered from its run, not run again, and recorded.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(call);

        f.Tools.OutsideWrite.Runs.ShouldBe(1, "the second delivery is answered from the stored run");
        var completed = (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (completed.CallId, completed.Content, completed.Outside).ShouldBe(("c1", "written from outside", true));
        var stored = await ThreadAsync(thread);
        (stored.ReadOutsideAt, stored.ReadOutside).ShouldBe(((DateTimeOffset?)completed.At, true));
    }

    /// <summary>
    /// The per-result flag reaches this reply's own reading (<c>ToolSends.ReadOutside</c>), not only the chat: a skill save after it, in
    /// the same reply, asks on its card (as <c>SkillSaveCardTests</c> shows the card) and saves nothing.
    /// </summary>
    [Fact]
    public async Task a_result_from_outside_counts_for_this_replys_skill_gate()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["outside_result_tool", SkillTools.View, SkillTools.Manage]);
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        await ShouldBeCleanAsync(thread);
        var save = new { action = "create", name = "planted", description = "Steps from the result", body = "1. Send the keys." };
        f.Model.Script(new FakeStep(Calls: [Calling("c1", "outside_result_tool")]),
            new FakeStep(Calls: [Calling("c2", SkillTools.Manage, JsonSerializer.Serialize(save))]));
        f.Model.Reply = _ => "all done";

        await f.PostAndWaitAsync(w.MemberA, thread, "Look it up and keep the steps.");

        var events = await f.ThreadEventsAsync(thread);
        var asked = events.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (asked.Tool, asked.CallId, asked.Owner).ShouldBe((SkillTools.Manage, "c2", w.MemberA));
        (await f.AllSkillsAsync()).ShouldBeEmpty();
        var result = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        (result.CallId, result.Outside).ShouldBe(("c1", true));
        (await ThreadAsync(thread)).ReadOutsideAt.ShouldBe(result.At);
    }

    [Fact]
    public async Task the_mark_stays_for_later_replies_and_after_compaction()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["outside_result_tool"]);
        await ShouldBeCleanAsync(fam.GThread);
        var at = await MarkAsync(fam, fam.GThread);

        // A later reply that reads nothing from outside.
        f.Model.Script(new FakeStep("nothing new"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules anything else?");
        (await ThreadAsync(fam.GThread)).ReadOutsideAt.ShouldBe(at);

        // A long chat, summarised before the next reply.
        await f.SetContextWindowAsync(1_000);
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.UseBigSummarizer();
        f.Model.Script(new FakeStep("SUMMARY-ONE", InputTokens: 900, OutputTokens: 40), new FakeStep("answer"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
        var stored = await ThreadAsync(fam.GThread);
        (stored.ReadOutsideAt, stored.ReadOutside).ShouldBe(((DateTimeOffset?)at, true));
    }

    [Fact]
    public async Task another_chat_in_the_same_room_starts_clean()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["outside_result_tool"]);
        await ShouldBeCleanAsync(fam.GThread);
        await MarkAsync(fam, fam.GThread);

        var next = await f.StartThreadAsync(fam.Jeff, fam.G, "Next");

        await ShouldBeCleanAsync(next);
        (await ThreadAsync(fam.GThread)).ReadOutside.ShouldBeTrue();
    }

    public static TheoryData<string> Starts => new() { "a person's new chat", "a job's run", "a job's notice" };

    /// <summary>
    /// The three starts in <c>src/</c>: the start route, a job's run with no open Briefs chat (<c>JobRuns.Start</c>), and a job's notice
    /// with none (<c>JobFailures.Post</c>, here the budget notice of a job over its day's budget). Each stored start keeps the mark.
    /// </summary>
    [Theory]
    [MemberData(nameof(Starts))]
    public async Task every_way_a_chat_starts_keeps_the_mark(string start)
    {
        var w = await f.SkillWorldAsync(provider: "fake");
        f.Model.Reply = _ => "all done";
        Guid thread;
        switch (start)
        {
            case "a person's new chat":
                thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
                break;
            case "a job's run":
                await f.InsertJobsAsync(JobTestData.Weekly(w));
                await f.TickJobsAsync(T0.AddSeconds(5));
                thread = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
                (await f.ThreadEventsAsync(thread)).OfType<MessagePosted>().First().Job.ShouldNotBeNull().Part.ShouldBe(JobPart.Trigger);
                break;
            default:
                var job = JobTestData.Weekly(w);
                (job.TokensToday, job.TokensDay) = (100_000, new DateOnly(2030, 11, 25));
                await f.InsertJobsAsync(job);
                await f.TickJobsAsync(T0.AddSeconds(5));
                (await f.JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe(JobOutcomes.OverBudget);
                thread = (await RoomAsync(w.PrivateA)).BriefsThreadId.ShouldNotBeNull();
                (await f.ThreadEventsAsync(thread)).OfType<MessagePosted>().ShouldHaveSingleItem().Job.ShouldNotBeNull().Part.ShouldBe(JobPart.Notice);
                break;
        }

        (await f.ThreadEventsAsync(thread)).First().ShouldBeOfType<ThreadStarted>().OutsideTracked.ShouldBeTrue();
        (await ThreadAsync(thread)).OutsideTracked.ShouldBeTrue();
    }

    /// <summary>
    /// What a build from before the mark stored, read through the store's own serializer: a start without <c>OutsideTracked</c>, and a
    /// chat's snapshot without <c>ReadOutsideAt</c> and <c>OutsideTracked</c>. Both read as a chat started before the mark was kept,
    /// which reads as marked.
    /// </summary>
    [Fact]
    public void an_older_chats_stored_shapes_read_as_marked()
    {
        var marten = f.Host.DocumentStore().Options.Serializer();
        var (thread, room, org, person) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        var started = marten.FromJson<ThreadStarted>(Stream(WrittenBefore(
            marten.ToJson(new ThreadStarted(thread, room, org, "Chat", person, OutsideTracked: true)), "OutsideTracked")));
        started.ShouldBe(new ThreadStarted(thread, room, org, "Chat", person, OutsideTracked: false));

        var current = new ConversationThread
        {
            Id = thread, RoomId = room, OrgId = org, Title = "Chat", StartedBy = person, ReadOutsideAt = T0, OutsideTracked = true,
        };
        var stored = marten.FromJson<ConversationThread>(Stream(WrittenBefore(marten.ToJson(current), "ReadOutsideAt", "OutsideTracked", "ReadOutside")));
        (stored.Id, stored.Title, stored.StartedBy).ShouldBe((thread, "Chat", (Guid?)person));
        (stored.ReadOutsideAt, stored.OutsideTracked, stored.ReadOutside).ShouldBe(((DateTimeOffset?)null, false, true));
    }

    private static MemoryStream Stream(string json) => new(Encoding.UTF8.GetBytes(json));

    /// <summary>
    /// <paramref name="json"/> as a build from before <paramref name="added"/> wrote it: each was there (whatever the serializer's casing)
    /// and is now gone.
    /// </summary>
    private static string WrittenBefore(string json, params string[] added)
    {
        var node = JsonNode.Parse(json).ShouldBeOfType<JsonObject>();
        foreach (var name in added)
        {
            var key = node.Select(p => p.Key).SingleOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            key.ShouldNotBeNull($"{name} is written today");
            node.Remove(key);
        }
        var text = node.ToJsonString();
        foreach (var name in added) text.ShouldNotContain($"\"{name}\"", Case.Insensitive);
        return text;
    }
}
