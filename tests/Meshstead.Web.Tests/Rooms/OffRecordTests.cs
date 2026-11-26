using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Chat;
using Meshstead.Web.Tests.Api;
using Microsoft.Extensions.AI;
using Wolverine.Tracking;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Rooms;

[Collection("meshstead")]
public class OffRecordTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync()
    {
        f.Tools.ReleaseHeld();
        return ValueTask.CompletedTask;
    }

    private Task RecordAsync(Guid person, Guid thread, bool offRecord, int expect = 204) =>
        f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Post.Json(new { offRecord }).ToUrl($"/api/threads/{thread}/record");
            s.StatusCodeShouldBe(expect);
        });

    [Fact]
    public async Task a_message_posted_off_the_record_is_stamped_and_one_after_is_not()
    {
        var fam = await f.FamilyAsync();
        await using var amandaHub = await HubClient.ConnectAsync(f, fam.Amanda);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "a");
        await RecordAsync(fam.Jeff, fam.GThread, true);

        var notice = await amandaHub.WaitForAsync((name, p) =>
            name == HubRoomNotifier.ThreadChanged && p.GetProperty("threadId").GetGuid() == fam.GThread);
        notice.GetProperty("roomId").GetGuid().ShouldBe(fam.G);

        var amandaThreads = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/rooms/{fam.G}/threads");
        })).ReadAsJson<List<ThreadView>>()!;
        amandaThreads.Single(t => t.Id == fam.GThread).OffRecord.ShouldBeTrue();

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "b");
        await RecordAsync(fam.Jeff, fam.GThread, false);
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "c");

        await using var q = f.Query();
        var records = await q.Query<MessageRecord>()
            .Where(m => m.ThreadId == fam.GThread && m.AuthorKind == AuthorKind.Person)
            .OrderBy(m => m.Version)
            .ToListAsync();
        records.Select(r => (r.Text, r.OffRecord)).ShouldBe([("a", false), ("b", true), ("c", false)]);
    }

    [Fact]
    public async Task only_someone_who_may_post_in_the_chat_sets_it()
    {
        var fam = await f.FamilyAsync();

        var recordRefusal = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new { offRecord = true }).ToUrl($"/api/threads/{fam.GThread}/record");
            s.StatusCodeShouldBe(404);
        });
        var postRefusal = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Post.Json(new { text = "hi" }).ToUrl($"/api/threads/{fam.GThread}/messages");
            s.StatusCodeShouldBe(404);
        });
        (await recordRefusal.ReadAsTextAsync()).ShouldBe(await postRefusal.ReadAsTextAsync());

        // Missing body / offRecord flag answers 400.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { }).ToUrl($"/api/threads/{fam.GThread}/record");
            s.StatusCodeShouldBe(400);
        });

        // Under-lock re-check (Post directly, skipping LoadAsync) rejects a caller removed mid-request.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var amanda = await session.LoadAsync<Person>(fam.Amanda);
            var room = await session.LoadAsync<Room>(fam.G);
            room!.People.Remove(fam.Amanda);
            session.Update(room);
            await session.SaveChangesAsync();

            var (result, outgoing) = await SetRecordingEndpoint.Post(fam.GThread, new SetRecording(true), amanda!, session, f.Clock, CancellationToken.None);
            ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)result).StatusCode.ShouldBe(404);
            outgoing.ShouldBeEmpty();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Url($"/api/rooms/{fam.G}/archive");
            s.StatusCodeShouldBe(204);
        });
        await RecordAsync(fam.Jeff, fam.GThread, true, expect: 409);
    }

    [Fact]
    public async Task off_record_trigger_refuses_memory_save_after_recording_resumes_but_next_turn_can_save()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Save, MemoryTools.Search]);
        await RecordAsync(fam.Jeff, fam.PJThread, true);

        // Start a turn on an off-record message, pause its model call, switch recording back on, then let it call memory_save.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached, release);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", MemoryTools.Save, """{"text":"leaked while off record"}""")]),
            new FakeStep("Not remembered."));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Json(new { text = "off record secret" }).ToUrl($"/api/threads/{fam.PJThread}/messages"); s.StatusCodeShouldBe(202); });
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await RecordAsync(fam.Jeff, fam.PJThread, false);
            release.SetResult();
        }));

        var refused = f.Model.Calls[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "c1");
        refused.Result!.ToString()!.ShouldContain(MemoryStore.OffRecordRefusal);

        // A new turn triggered while on the record CAN save memories normally.
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c2", MemoryTools.Save, """{"text":"Jeff drinks black coffee"}""")]),
            new FakeStep("Remembered."));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Remember I drink black coffee");

        var saved = f.Model.Calls[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "c2");
        saved.Result!.ToString()!.ShouldContain("Remembered.");
    }

    [Fact]
    public async Task memory_save_refuses_off_the_record_also_after_waiting_for_approval()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["outside_result_tool", MemoryTools.Save, MemoryTools.Search]);

        // 1. Direct memory_save while off the record refuses with the exact copy and stores no Memory row.
        await RecordAsync(fam.Jeff, fam.PJThread, true);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", MemoryTools.Save, """{"text":"Jeff likes tea"}""")]),
            new FakeStep("I cannot remember that."));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Remember I like tea");

        var directStep = f.Model.Calls[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "c1");
        directStep.Result!.ToString()!.ShouldContain(MemoryStore.OffRecordRefusal);

        // 2. After a web/outside read while off the record: no approval card, fails with the refusal copy.
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c2", "outside_result_tool", """{"value":"page"}""")]),
            new FakeStep(Calls: [new FakeCall("c3", MemoryTools.Save, """{"text":"Jeff read a page"}""")]),
            new FakeStep("Not remembered."));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Check and remember");

        var afterOutsideStep = f.Model.Calls[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "c3");
        afterOutsideStep.Result!.ToString()!.ShouldContain(MemoryStore.OffRecordRefusal);

        // 3. On the record: memory_save after a web read pauses on an approval card; chat goes off the record -> approved -> Failed, no row.
        var approvalThread = await f.StartThreadAsync(fam.Jeff, fam.PJ);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c4", "outside_result_tool", """{"value":"page"}""")]),
            new FakeStep(Calls: [new FakeCall("c5", MemoryTools.Save, """{"text":"Jeff's secret"}""")]));
        await f.PostAndWaitAsync(fam.Jeff, approvalThread, "Remember after reading");

        TurnRecord parked;
        await using (var q = f.Query())
            parked = (await q.Query<TurnRecord>().Where(t => t.ThreadId == approvalThread).SingleAsync());
        parked.Status.ShouldBe(TurnStatus.AwaitingApproval);

        await RecordAsync(fam.Jeff, approvalThread, true);
        f.Model.Script(new FakeStep("Okay."));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(_ =>
            f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{approvalThread}/approvals/{parked.Id}/c5/grant");
                s.StatusCodeShouldBe(204);
            })));

        var grantedStep = f.Model.Calls[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == "c5");
        grantedStep.Result!.ToString()!.ShouldContain(MemoryStore.OffRecordRefusal);

        await using (var q = f.Query())
            (await q.Query<Memory>().CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task a_skill_review_leaves_out_what_was_said_off_the_record_and_everything_agents_did_after()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: [SkillTools.View, SkillTools.Manage, "echo_tool"]);
        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);

        // On-record exchange first.
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("a1", "echo_tool", """{"text":"before"}""")]),
            new FakeStep("Run build then push."));
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper how do we ship?");

        // Off the record: person posts while helper is listening, and helper runs a tool and replies.
        await RecordAsync(w.MemberA, thread, true);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("a2", "echo_tool", """{"text":"quiet-tool"}""")]),
            new FakeStep(Calls: [new FakeCall("a3", "send_message", """{"text":"noted quietly"}""")]));
        await f.PostAndWaitAsync(w.MemberA, thread, "keep this quiet");

        // Back on the record: person corrects the agent.
        await RecordAsync(w.MemberA, thread, false);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("a4", "echo_tool", """{"text":"after"}""")]),
            new FakeStep("Got it."));
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper No: run the tests first.");

        f.Clock.Advance(SkillLimits.ReviewQuiet + TimeSpan.FromMinutes(1));
        Guid lastTurn;
        await using (var q = f.Query())
            lastTurn = (await q.Query<TurnRecord>().Where(t => t.ThreadId == thread).ToListAsync()).OrderBy(t => t.StartedAt).Last().Id;

        var callStart = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("nothing"));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .InvokeMessageAndWaitAsync(new ReviewSkills(thread, lastTurn));

        var prompt = f.Model.Calls[callStart].Last(m => m.Role == ChatRole.User).Text;
        prompt.ShouldContain("@helper how do we ship?");
        prompt.ShouldContain("Run build then push.");
        prompt.ShouldContain("before");
        prompt.ShouldContain("@helper No: run the tests first.");
        prompt.ShouldNotContain("keep this quiet");
        prompt.ShouldNotContain("noted quietly");
        prompt.ShouldNotContain("quiet-tool");
        prompt.ShouldNotContain("Got it.");
        prompt.ShouldNotContain("\"after\"");
    }

    [Fact]
    public async Task an_optional_turn_that_read_an_off_record_message_while_answering_an_on_record_one_is_hidden_from_skill_review()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: [SkillTools.View, SkillTools.Manage, "echo_tool"]);
        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper hi");

        // Start an optional turn answering an on-record message, and hold its model call while MemberA goes off-record and posts.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached, release);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("opt1", "echo_tool", """{"text":"from-on-record-turn"}""")]),
            new FakeStep(Calls: [new FakeCall("opt2", "send_message", """{"text":"optional reply"}""")]),
            new FakeStep(Calls: [new FakeCall("off1", "stay_quiet", "{}")]));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Json(new { text = "on-record question" }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await RecordAsync(w.MemberA, thread, true);
            await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Json(new { text = "off-record follow-up" }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); });

            release.SetResult();
        }));

        await RecordAsync(w.MemberA, thread, false);
        f.Model.Script(new FakeStep("Okay."));
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper final correction");

        f.Clock.Advance(SkillLimits.ReviewQuiet + TimeSpan.FromMinutes(1));
        Guid lastTurn;
        await using (var q = f.Query())
            lastTurn = (await q.Query<TurnRecord>().Where(t => t.ThreadId == thread).ToListAsync()).OrderBy(t => t.StartedAt).Last().Id;

        var callStart = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("nothing"));
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .InvokeMessageAndWaitAsync(new ReviewSkills(thread, lastTurn));

        var prompt = f.Model.Calls[callStart].Last(m => m.Role == ChatRole.User).Text;
        prompt.ShouldContain("on-record question");
        prompt.ShouldContain("@helper final correction");
        prompt.ShouldNotContain("off-record follow-up");
        prompt.ShouldNotContain("optional reply");
        prompt.ShouldNotContain("from-on-record-turn");
    }

    [Fact]
    public async Task an_in_flight_agent_reply_that_lands_while_off_record_is_stamped_and_sets_first_off_record_at()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached, release);
        f.Model.Script(new FakeStep("reply after toggle"));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Json(new { text = "on record question" }).ToUrl($"/api/threads/{fam.PJThread}/messages"); s.StatusCodeShouldBe(202); });
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await RecordAsync(fam.Jeff, fam.PJThread, true);
            release.SetResult();
        }));

        await using var q = f.Query();
        var reply = await q.Query<MessageRecord>()
            .Where(m => m.ThreadId == fam.PJThread && m.AuthorKind == AuthorKind.Agent)
            .SingleAsync();
        reply.OffRecord.ShouldBeTrue();
        var thread = (await q.LoadAsync<ConversationThread>(fam.PJThread))!;
        thread.FirstOffRecordAt.ShouldBe(reply.At);
    }
}
