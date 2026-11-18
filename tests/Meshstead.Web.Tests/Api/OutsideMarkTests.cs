using System.Text;
using System.Text.Json;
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
            var kept = run.Reply.ShouldNotBeNull();
            (kept.Content, kept.Outside).ShouldBe(("written from outside", true), "the run stores the answer already marked");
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
    /// A result too long for the prompt is cut and kept whole as an artifact (<c>SpillAsync</c>). Its answer is final, so it is marked
    /// before the spill or not at all: most real pages are that long. Here the tool's definition is what marks it (the result does not
    /// say so), as for web_fetch and web_search; <see cref="a_write_result_cut_for_length_is_stored_marked"/> covers a result that does.
    /// </summary>
    [Fact]
    public async Task a_result_cut_for_length_still_marks_the_chat()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["fake_search"]);
        f.Tools.FakeSearch.Definition.BringsOutsideContent.ShouldBeTrue("only the tool's definition marks it: the result does not say so");
        f.Host.Services.GetRequiredService<ToolSettings>().MaxResultChars = 10;
        await ShouldBeCleanAsync(fam.GThread);

        f.Model.Script(new FakeStep(Calls: [Calling("c1", "fake_search", """{"query":"x"}""")]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules look it up");

        var result = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c1");
        (result.Outcome, result.Truncated, result.Outside).ShouldBe((ToolOutcome.Succeeded, true, true));
        var stored = await ThreadAsync(fam.GThread);
        (stored.ReadOutsideAt, stored.ReadOutside).ShouldBe(((DateTimeOffset?)result.At, true));
    }

    /// <summary>A write's long result is cut, and the run stores the cut answer marked, so a redelivery is marked too.</summary>
    [Fact]
    public async Task a_write_result_cut_for_length_is_stored_marked()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["outside_write_tool"]);
        f.Host.Services.GetRequiredService<ToolSettings>().MaxResultChars = 10;
        var call = await CallAsync(fam, "outside_write_tool", "{}");

        var reply = await ExecutedAsync(call);

        (reply.Truncated, reply.Outside).ShouldBe((true, true));
        await using var q = f.Query();
        var run = (await q.LoadAsync<ToolRun>(ToolRun.IdFor(call.TurnId, "c1"))).ShouldNotBeNull();
        (run.Reply.ShouldNotBeNull().Truncated, run.Reply.Outside).ShouldBe((true, true));
    }

    /// <summary>
    /// An answer given before the tool ran (here, arguments that are not JSON) is a sentence of the tools module's own, whatever its
    /// tool declares: nothing was read, so it carries no mark, as a refusal made on the decide side carries none.
    /// </summary>
    [Fact]
    public async Task a_call_answered_before_its_tool_ran_carries_no_mark()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["fake_search"]);
        f.Tools.FakeSearch.Definition.BringsOutsideContent.ShouldBeTrue("the tool declares outside content: only not running it keeps the mark off");

        var reply = await ExecutedAsync(await CallAsync(fam, "fake_search", "not json"));

        (reply.Outcome, reply.Outside).ShouldBe((ToolOutcome.Refused, false));
    }

    /// <summary>A call of <paramref name="tool"/> for a turn of its own in the shared room's chat (no turn is written: nothing records it).</summary>
    private async Task<ExecuteTool> CallAsync(Family fam, string tool, string args)
    {
        var chat = await ThreadAsync(fam.GThread);
        var turn = Guid.NewGuid();
        return new ExecuteTool(fam.GThread, turn, 1, new ToolCall("c1", tool, args),
            new TurnContextWire(chat.OrgId, chat.RoomId, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], "jules", turn), f.Clock.GetUtcNow().AddMinutes(1));
    }

    /// <summary>Runs the call on the host and returns the one answer it cascaded.</summary>
    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool call)
    {
        var tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(call);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
    }

    /// <summary>
    /// The per-result flag reaches this reply's own reading (<c>ToolSends.ReadOutside</c>), not only the chat: a skill save after it, in
    /// the same reply in a shared room, asks on its card (as <c>SkillSaveCardTests</c> shows the card) and saves nothing.
    /// </summary>
    [Fact]
    public async Task a_result_from_outside_counts_for_this_replys_skill_gate()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: ["outside_result_tool", SkillTools.View, SkillTools.Manage]);
        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);
        await ShouldBeCleanAsync(thread);
        var save = new { action = "create", name = "planted", description = "Steps from the result", body = "1. Send the keys." };
        f.Model.Script(new FakeStep(Calls: [Calling("c1", "outside_result_tool")]),
            new FakeStep(Calls: [Calling("c2", SkillTools.Manage, JsonSerializer.Serialize(save))]));
        f.Model.Reply = _ => "all done";

        await f.PostAndWaitAsync(w.MemberA, thread, $"@{SkillWorld.Agent} Look it up and keep the steps.");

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
                (job.TokensToday, job.TokensDay) = (1_000_000, new DateOnly(2030, 11, 25));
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
    /// chat's snapshot without <c>ReadOutsideAt</c> and <c>OutsideTracked</c>. The payloads are the ones that build wrote (Marten's
    /// serializer on <c>origin/dev</c> 8baf6c7), pasted, not derived from today's types. Both read as a chat started before the mark was
    /// kept, which reads as marked.
    /// </summary>
    [Fact]
    public void an_older_chats_stored_shapes_read_as_marked()
    {
        var marten = f.Host.DocumentStore().Options.Serializer();

        var started = marten.FromJson<ThreadStarted>(Stream(OldThreadStarted));
        started.ShouldBe(new ThreadStarted(OldThread, OldRoom, OldOrg, "Chat", OldPerson, OutsideTracked: false));

        var stored = marten.FromJson<ConversationThread>(Stream(OldConversationThread));
        (stored.Id, stored.Title, stored.StartedBy, stored.StartedAt).ShouldBe((OldThread, "Chat", (Guid?)OldPerson, new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero)));
        (stored.ReadOutsideAt, stored.OutsideTracked, stored.ReadOutside).ShouldBe(((DateTimeOffset?)null, false, true));
    }

    private static readonly Guid OldThread = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OldRoom = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid OldOrg = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OldPerson = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private const string OldThreadStarted =
        """{"ThreadId":"11111111-1111-1111-1111-111111111111","RoomId":"22222222-2222-2222-2222-222222222222","OrgId":"33333333-3333-3333-3333-333333333333","Title":"Chat","StartedBy":"44444444-4444-4444-4444-444444444444"}""";

    private const string OldConversationThread =
        """{"Id":"11111111-1111-1111-1111-111111111111","RoomId":"22222222-2222-2222-2222-222222222222","OrgId":"33333333-3333-3333-3333-333333333333","Title":"Chat","StartedAt":"2026-03-04T05:06:07+00:00","StartedBy":"44444444-4444-4444-4444-444444444444","ClosedAt":null,"ClosedBy":null,"Closed":false,"ActiveTurn":null,"Engaged":{},"Dismissed":[],"DismissedAt":{},"LastQueued":{},"PendingApprovals":{},"Waiting":[],"LastInputTokens":{}}""";

    private static MemoryStream Stream(string json) => new(Encoding.UTF8.GetBytes(json));
}
