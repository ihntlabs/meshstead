using Marten;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Wolverine;
using Wolverine.Tracking;
using static Meshstead.Web.Tests.SkillTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The background review: when one runs, what it reads, what it may write, and that nobody is asked and nothing is posted. The model is the
/// test's script; a review is run by sending its message, with the clock moved past the quiet time.
/// </summary>
[Collection("meshstead")]
public class SkillReviewTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync()
    {
        f.Tools.ReleaseHeld();
        return ValueTask.CompletedTask;
    }

    private static readonly string[] Tools = [SkillTools.View, SkillTools.Manage, "echo_tool", "secret_tool", "work_tool"];
    private static readonly TimeSpan Past = SkillLimits.ReviewQuiet + TimeSpan.FromMinutes(1);
    private int _call;

    private FakeCall Call(string name, string json) => new($"r{++_call}", name, json);
    private FakeStep View(string skill) => new(Calls: [Call(SkillTools.View, $$"""{"name":"{{skill}}"}""")]);
    private FakeStep Manage(string json) => new(Calls: [Call(SkillTools.Manage, json)]);
    private FakeStep Create(string name, string body = "1. Build.", string extra = "") =>
        Manage($$"""{"action":"create","name":"{{name}}","description":"Steps","body":"{{body}}"{{extra}}}""");

    private Task<SkillWorld> WorldAsync() => f.SkillWorldAsync(provider: "fake", tools: Tools);

    /// <summary>A chat with a question, an answer and a correction (which the agent answers too), then quiet: there is something to learn.</summary>
    private async Task<Guid> ChatAsync(Guid person, Guid room, string correction = "No: run the tests first.")
    {
        var thread = await f.StartThreadAsync(person, room);
        await f.PostAndWaitAsync(person, thread, "@helper how do we ship?");
        await f.PostAndWaitAsync(person, thread, $"@helper {correction}");
        f.Clock.Advance(Past);
        return thread;
    }

    private async Task<Guid> LastTurnAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.Query<TurnRecord>().Where(t => t.ThreadId == thread).ToListAsync()).OrderBy(t => t.StartedAt).Last().Id;
    }

    private async Task<ITrackedSession> ReviewAsync(Guid thread, Guid? turn = null, params FakeStep[] script)
    {
        f.Model.Script(script);
        var message = new ReviewSkills(thread, turn ?? await LastTurnAsync(thread));
        return await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(message);
    }

    private async Task<SkillReview?> StoredAsync(Guid thread)
    {
        await using var q = f.Query();
        return await q.LoadAsync<SkillReview>(SkillReview.IdFor(thread, SkillWorld.Agent));
    }

    // The calls the model was sent since the chat itself: the review's prompts.
    private int _chatCalls;
    private void Mark() => _chatCalls = f.Model.Calls.Count;
    private IReadOnlyList<IList<ChatMessage>> Prompts => [.. f.Model.Calls.Skip(_chatCalls)];
    private string Shown => Prompts[0].Last(m => m.Role == ChatRole.User).Text;

    private async Task<Skill> HeadAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Skill>(id))!;
    }

    private async Task<int> UnreadAsync(Guid person)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/skills/unread"); });
        using var json = System.Text.Json.JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Single(u => u.GetProperty("agent").GetString() == SkillWorld.Agent).GetProperty("count").GetInt32();
    }

    private async Task<DateTimeOffset> NewestAsync(Guid person)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/agents/{SkillWorld.Agent}/skills/changes?days=30"); });
        using var json = System.Text.Json.JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.GetProperty("newest").GetDateTimeOffset();
    }

    private Task SeenAsync(Guid person, DateTimeOffset through) => f.Host.Scenario(s =>
    {
        s.AsPerson(person);
        s.Post.Json(new { through }).ToUrl($"/api/agents/{SkillWorld.Agent}/skills/seen");
        s.StatusCodeShouldBe(204);
    });

    // ---- when ----

    [Fact]
    public async Task a_persons_ended_turn_schedules_a_review_and_a_jobs_does_not()
    {
        var w = await WorldAsync();
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);

        var ended = await f.PostTrackedAsync(w.MemberA, thread, "hello");
        var envelope = ended.Scheduled.Envelopes().Single(e => e.Message is ReviewSkills);
        envelope.Message.ShouldBe(new ReviewSkills(thread, await LastTurnAsync(thread)));
        envelope.ScheduledTime.ShouldNotBeNull().ShouldBe(f.Clock.GetUtcNow() + SkillLimits.ReviewQuiet, TimeSpan.FromSeconds(30));

        TurnWriter.Reviewed(new Dictionary<Guid, TurnRecord> { [thread] = new() { Id = thread, InitiatedBy = [Initiators.Job(Guid.NewGuid())] } }, [thread])
            .ShouldBeEmpty("a job's turn is not reviewed");
    }

    [Fact]
    public async Task a_review_waits_until_the_chat_is_quiet()
    {
        var w = await WorldAsync();
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper how do we ship?");
        await f.PostAndWaitAsync(w.MemberA, thread, "No: run the tests first.");
        f.Clock.Advance(TimeSpan.FromMinutes(20));
        Mark();

        var early = await ReviewAsync(thread);

        Prompts.ShouldBeEmpty();
        early.Scheduled.MessagesOf<ReviewSkills>().ShouldHaveSingleItem("it comes back when the chat has been quiet long enough");
        // An earlier turn's message ends: only the agent's latest turn keeps one waiting.
        await using var q = f.Query();
        var first = (await q.Query<TurnRecord>().Where(t => t.ThreadId == thread).ToListAsync()).OrderBy(t => t.StartedAt).First().Id;
        (await ReviewAsync(thread, first)).Scheduled.MessagesOf<ReviewSkills>().ShouldBeEmpty();
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        await ReviewAsync(thread, null, new FakeStep("nothing"));
        Prompts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task one_review_a_day_per_chat_and_agent_and_a_message_delivered_twice_runs_once()
    {
        var w = await WorldAsync();
        var thread = await ChatAsync(w.MemberA, w.PrivateA);
        Mark();

        await ReviewAsync(thread, null, new FakeStep("nothing"));
        await ReviewAsync(thread);
        Prompts.Count.ShouldBe(1, "the same message again runs nothing");

        await f.PostAndWaitAsync(w.MemberA, thread, "And tag the release.");
        f.Clock.Advance(Past);
        Mark();
        var second = await ReviewAsync(thread);
        Prompts.ShouldBeEmpty("one review a day");
        second.Scheduled.Envelopes().Single(e => e.Message is ReviewSkills).ScheduledTime.ShouldNotBeNull()
            .ShouldBe((await StoredAsync(thread))!.LastRunAt + SkillLimits.ReviewInterval, TimeSpan.FromSeconds(1));
        f.Clock.Advance(SkillLimits.ReviewInterval);
        await ReviewAsync(thread, null, new FakeStep("nothing"));
        Shown.ShouldContain(SkillReviewTranscript.ReviewedLine + "\n#");
    }

    [Theory]
    [InlineData("agent")]
    [InlineData("org")]
    [InlineData("tool")]
    [InlineData("archived")]
    [InlineData("closed")]
    [InlineData("nothing-to-learn")]
    [InlineData("control")]
    public async Task a_review_that_should_not_run_calls_no_model(string row)
    {
        var w = await WorldAsync();
        var thread = row == "nothing-to-learn" ? await f.StartThreadAsync(w.MemberA, w.Shared) : await ChatAsync(w.MemberA, w.Shared);
        if (row == "nothing-to-learn")
        {
            await f.PostAndWaitAsync(w.MemberA, thread, "@helper how do we ship?");
            f.Clock.Advance(Past);
        }
        Mark();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            if (row is "agent" or "tool")
            {
                var agent = (await session.LoadAsync<AgentDefinition>(SkillWorld.Agent))!;
                if (row == "agent") agent.SkillReviewOff = true;
                else agent.Tools.Remove(SkillTools.Manage);
                session.Store(agent);
            }
            if (row == "org")
            {
                var org = (await session.LoadAsync<Organization>(w.Org))!;
                org.SkillReviewOff = true;
                session.Store(org);
            }
            if (row == "archived")
            {
                var room = (await session.LoadAsync<Room>(w.Shared))!;
                room.ArchivedAt = DateTimeOffset.UtcNow;
                session.Store(room);
            }
            if (row == "closed") session.Events.Append(thread, new ThreadClosed(w.MemberA, DateTimeOffset.UtcNow));
            await session.SaveChangesAsync();
        }

        await ReviewAsync(thread, null, row == "control" ? [new FakeStep("nothing")] : []);

        Prompts.Count.ShouldBe(row == "control" ? 1 : 0);
        (await StoredAsync(thread) is not null).ShouldBe(row == "control", "nothing is claimed for a review that does not run");
    }

    [Fact]
    public async Task an_admin_turns_an_agents_reviews_off_and_a_save_that_does_not_say_leaves_them()
    {
        var w = await WorldAsync();
        async Task<bool> OffAsync(object body)
        {
            await f.Host.Scenario(s => { s.AsPerson(w.Admin); s.Put.Json(body).ToUrl($"/api/agents/{SkillWorld.Agent}"); s.StatusCodeShouldBe(204); });
            await using var q = f.Query();
            return (await q.LoadAsync<AgentDefinition>(SkillWorld.Agent))!.SkillReviewOff;
        }

        (await OffAsync(new { displayName = "Helper", soul = "", provider = "fake", model = "fake-1", tools = Tools, skillReview = false })).ShouldBeTrue();
        (await OffAsync(new { displayName = "Helper", soul = "", provider = "fake", model = "fake-1", tools = Tools })).ShouldBeTrue();
        (await OffAsync(new { displayName = "Helper", soul = "", provider = "fake", model = "fake-1", tools = Tools, skillReview = true })).ShouldBeFalse();
    }

    [Fact]
    public async Task a_claim_a_crash_left_is_not_run_again_and_a_later_turn_is_reviewed()
    {
        var w = await WorldAsync();
        var thread = await ChatAsync(w.MemberA, w.PrivateA);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Insert(new SkillReview { Id = SkillReview.IdFor(thread, SkillWorld.Agent), ThreadId = thread, RoomId = w.PrivateA, Agent = SkillWorld.Agent,
                LastRunAt = f.Clock.GetUtcNow(), ReviewedTurn = await LastTurnAsync(thread) });
            await session.SaveChangesAsync();
        }
        Mark();
        await ReviewAsync(thread);
        Prompts.ShouldBeEmpty();

        f.Clock.Advance(SkillLimits.ReviewInterval);
        await f.PostAndWaitAsync(w.MemberA, thread, "And tag the release.");
        f.Clock.Advance(Past);
        Mark();
        await ReviewAsync(thread, null, new FakeStep("nothing"));
        (await StoredAsync(thread))!.Outcome.ShouldBe(SkillReview.Done);
    }

    // ---- what it does ----

    [Fact]
    public async Task a_review_changes_a_skill_the_person_is_told_and_undo_reverts_it()
    {
        var w = await WorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "ship", "1. Ship.", privateTo: w.MemberA);
        var thread = await ChatAsync(w.MemberA, w.PrivateA);
        var before = (await f.ThreadEventsAsync(thread)).Count;
        Mark();

        await ReviewAsync(thread, null, View("ship"), Manage("""{"action":"patch","name":"ship","body":"1. Test.\n2. Ship.","evidence":[3]}"""), new FakeStep("done"));

        Prompts[0].First(m => m.Role == ChatRole.System).Text.ShouldBe(SkillReviewPrompt.System);
        Shown.ShouldContain("#3 [Member A] (person) @helper No: run the tests first.");
        f.Model.OfferedTools.Skip(_chatCalls).ShouldAllBe(t => t.Select(x => x.Name).SequenceEqual(new[] { SkillTools.View, SkillTools.Manage }));
        var change = (await f.AllSkillVersionsAsync(skill.Id)).Single(v => v.Number == 2);
        (change.By, change.Person, change.TurnId, change.ThreadId, change.Evidence).ShouldBe((SkillAuthor.Reviewer, null, null, thread, SkillEvidence.PersonCorrection));
        change.EvidenceMessages.ShouldHaveSingleItem();
        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.PrivateA, w.MemberA), "ship"))!.Body.ShouldBe("1. Test.\n2. Ship.");
        (await f.ThreadEventsAsync(thread)).Count.ShouldBe(before, "a review posts nothing and starts no turn");
        var stored = (await StoredAsync(thread))!;
        (stored.Outcome, stored.Changes).ShouldBe((SkillReview.Done, 1));
        await using (var q = f.Query())
        {
            var calls = await q.Query<BackgroundProviderCallRecord>().Where(c => c.Purpose == "skill review").ToListAsync();
            calls.Count.ShouldBe(3, "its tokens are counted");
            calls.ShouldAllBe(c => c.ThreadId == thread && c.Agent == SkillWorld.Agent);
        }

        (await UnreadAsync(w.MemberA)).ShouldBeGreaterThan(0);
        (await UnreadAsync(w.MemberB)).ShouldBe(0);
        var newest = await NewestAsync(w.MemberA);
        await SeenAsync(w.MemberA, newest.AddMinutes(-1));
        (await UnreadAsync(w.MemberA)).ShouldBeGreaterThan(0, "what came after what they read stays unread");
        await SeenAsync(w.MemberA, newest);
        (await UnreadAsync(w.MemberA)).ShouldBe(0);
        (await HeadAsync(skill.Id)).ReviewedAt.ShouldNotBeNull();
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Url($"/api/skill-changes/{change.Id}/undo"); s.StatusCodeShouldBe(204); });
        (await HeadAsync(skill.Id)).ReviewedAt.ShouldBeNull("what it holds now was not reviewed");
        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.PrivateA, w.MemberA), "ship"))!.Body.ShouldBe("1. Ship.");
    }

    [Fact]
    public async Task a_review_never_makes_a_skill_for_other_chats()
    {
        var w = await WorldAsync();
        var thread = await ChatAsync(w.MemberA, w.PrivateA);

        await ReviewAsync(thread, null, Create("ship", extra: ""","reach":"agent","room":"agent" """), new FakeStep("done"));

        (await f.AllSkillsAsync()).ShouldHaveSingleItem().Reach.ShouldBe(ReachOf(w.PrivateA));
        (await f.SkillIndexAsync(Use(w.Org, SkillWorld.Agent, w.PrivateB, w.MemberB))).ShouldBeEmpty();
    }

    [Fact]
    public async Task it_reads_only_what_the_whole_room_may_see()
    {
        var w = await WorldAsync();
        var thread = await f.StartThreadAsync(w.MemberA, w.Shared);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"asked for"}""")]), new FakeStep("said to all"));
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper echo it");
        await f.SeedMessageAsync(thread, w.MemberA, "PRIVATE", scope: $"person:{w.MemberA}");
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper thanks, do that every time");
        f.Clock.Advance(Past);
        Mark();

        await ReviewAsync(thread, null, new FakeStep("nothing"));

        Shown.ShouldContain("said to all");
        Shown.ShouldContain("→ echo_tool {\"text\":\"asked for\"}: ok");
        Shown.ShouldNotContain("PRIVATE");
    }

    [Fact]
    public async Task only_a_message_of_a_person_there_counts_as_their_correction()
    {
        var w = await WorldAsync();
        var thread = await ChatAsync(w.MemberA, w.PrivateA);
        Mark();

        // #2 is the agent's, 99 is no message, and a word is not a number.
        await ReviewAsync(thread, null, Create("ship", extra: ""","evidence":[2,99,"1"]"""), new FakeStep("done"));

        var change = (await f.AllSkillVersionsAsync()).ShouldHaveSingleItem();
        (change.Evidence, change.EvidenceMessages.Count).ShouldBe((SkillEvidence.AgentConclusion, 0));
        var answer = Prompts[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result!.ToString()!;
        answer.ShouldContain(SkillCopy.NotAPersonsMessage(2));
        answer.ShouldContain(SkillCopy.NotAPersonsMessage(99));
    }

    [Fact]
    public async Task a_skill_edited_meanwhile_is_not_overwritten()
    {
        var w = await WorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "ship", "1. Ship.", privateTo: w.MemberA);
        var thread = await ChatAsync(w.MemberA, w.PrivateA);
        Mark();
        var (reached, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        f.Model.HoldCall(_chatCalls + 3, reached, release);
        f.Model.Script(Manage("""{"action":"patch","name":"ship","body":"unread"}"""), View("ship"),
            Manage("""{"action":"patch","name":"ship","body":"The review's."}"""), new FakeStep("done"));
        var running = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(new ReviewSkills(thread, await LastTurnAsync(thread)));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var head = (await session.LoadAsync<Skill>(skill.Id))!;
            var mine = new SkillVersion { Id = Guid.NewGuid(), SkillId = skill.Id, OrgId = w.Org, Agent = SkillWorld.Agent, Reach = head.Reach, Number = 2,
                Kind = SkillChangeKind.Patched, Name = "ship", Description = head.Description, Body = "Someone's.", At = f.Clock.GetUtcNow() };
            (head.Version, head.CurrentVersion) = (2, mine.Id);
            session.Update(head);
            session.Insert(mine);
            await session.SaveChangesAsync();
        }
        release.SetResult();
        await running;

        (await f.ViewSkillAsync(Use(w.Org, SkillWorld.Agent, w.PrivateA, w.MemberA), "ship"))!.Body.ShouldBe("Someone's.");
        var answers = Prompts[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result!.ToString()).ToList();
        answers[0].ShouldBe(SkillCopy.ReadFirst("ship"));
        answers[2].ShouldBe(SkillCopy.ChangedWhileSaving);
    }

    [Theory]
    [InlineData("joined")]
    [InlineData("closed")]
    public async Task a_change_in_who_may_read_the_chat_during_a_call_ends_it_unsaved(string row)
    {
        var w = await WorldAsync();
        var thread = await ChatAsync(w.MemberA, w.Shared);
        f.Clock.Advance(Past);
        Mark();
        var (reached, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        f.Model.HoldCall(_chatCalls + 1, reached, release);
        f.Model.Script(Create("ship"));
        var running = f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(new ReviewSkills(thread, await LastTurnAsync(thread)));
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            if (row == "joined")
            {
                var room = (await session.LoadAsync<Room>(w.Shared))!;
                room.People.Add(w.Guest);
                session.Store(room);
            }
            if (row == "closed") session.Events.Append(thread, new ThreadClosed(w.MemberA, DateTimeOffset.UtcNow));
            await session.SaveChangesAsync();
        }
        release.SetResult();
        await running;

        (await f.AllSkillsAsync()).ShouldBeEmpty();
        (await StoredAsync(thread))!.Outcome.ShouldBe(SkillReview.Stopped);
    }

    [Fact]
    public async Task a_held_secret_in_its_call_is_not_saved_and_it_stops_at_its_limits()
    {
        var w = await WorldAsync();
        var thread = await ChatAsync(w.MemberA, w.PrivateA);
        f.Secrets.Held = ["sk-held-secret-1234567890"];
        Mark();
        var many = new FakeStep(Calls: [.. Enumerable.Range(0, SkillLimits.ReviewWrites + 1).Select(i => Call(SkillTools.Manage,
            $$"""{"action":"create","name":"skill-{{(char)('a' + i)}}","description":"Steps","body":"1. Go {{i}}."}"""))]);

        await ReviewAsync(thread, null, Create("leaky", body: "Use sk-held-secret-1234567890."), new FakeStep(Calls: [Call("terminal", "{}")]), many,
            View("skill-a"), View("skill-a"), View("skill-a"), View("skill-a"));

        Prompts.Count.ShouldBe(SkillLimits.ReviewModelCalls);
        var skills = await f.AllSkillsAsync();
        skills.Count.ShouldBe(SkillLimits.ReviewWrites);
        skills.ShouldNotContain(s => s.Name == "leaky");
        var answers = Prompts[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result!.ToString()!).ToList();
        answers[0].ShouldBe(SkillCopy.HoldsSecret);
        answers[1].ShouldBe(SkillCopy.NoSuchTool("terminal"));
        answers.ShouldContain(SkillCopy.EnoughChanges);
    }

    [Fact]
    public async Task a_failed_call_to_the_model_leaves_what_was_saved_and_is_not_tried_again()
    {
        var w = await WorldAsync();
        var thread = await ChatAsync(w.MemberA, w.PrivateA);
        Mark();

        await ReviewAsync(thread, null, Create("ship"), new FakeStep(Throw: new HttpRequestException("down")));
        await ReviewAsync(thread);

        Prompts.Count.ShouldBe(2);
        (await f.AllSkillVersionsAsync()).ShouldHaveSingleItem().Body.ShouldBe("1. Build.");
        (await StoredAsync(thread))!.Outcome.ShouldBe(SkillReview.Failed);
    }

    [Fact]
    public async Task org_skill_review_model_override_is_used_when_configured()
    {
        var w = await WorldAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(w.Admin);
            s.Put.Json(new Meshstead.Web.Admin.SkillReviewModelRequest("echo", "echo-override")).ToUrl("/api/admin/skill-review-model");
            s.StatusCodeShouldBe(200);
        });
        var thread = await ChatAsync(w.MemberA, w.PrivateA);

        await ReviewAsync(thread, null, new FakeStep("done"));

        await using var q = f.Query();
        var call = (await q.Query<BackgroundProviderCallRecord>().Where(c => c.ThreadId == thread && c.Purpose == "skill review").ToListAsync()).ShouldHaveSingleItem();
        (call.Provider, call.Model).ShouldBe(("echo", "echo-override"));
    }

    [Fact]
    public async Task review_records_skill_telemetry_without_double_counting_and_resets_on_patch()
    {
        var w = await WorldAsync();
        var skill = await f.SeedSkillAsync(w.Org, SkillWorld.Agent, ReachOf(w.PrivateA), "ship", "1. Ship.", privateTo: w.MemberA);
        var thread = await f.StartThreadAsync(w.MemberA, w.PrivateA);

        f.Model.Script(
            new FakeStep(Calls: [Call(SkillTools.View, """{"name":"ship"}""")]),
            new FakeStep(Calls: [Call("work_tool", "{}"), Call("work_tool", "{}")]),
            new FakeStep(Calls: [Call("work_tool", "{}")]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper check ship");
        f.Clock.Advance(Past);

        await ReviewAsync(thread);

        var afterFirst = await HeadAsync(skill.Id);
        afterFirst.UseCount.ShouldBe(1);
        afterFirst.LastUsedAt.ShouldNotBeNull();

        // Next turn does not use the skill: second review must not double-count earlier usage.
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper thanks");
        f.Clock.Advance(SkillLimits.ReviewInterval + TimeSpan.FromMinutes(1));
        await ReviewAsync(thread);
        (await HeadAsync(skill.Id)).UseCount.ShouldBe(1);

        // Patching the skill resets telemetry counters.
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        await f.PostAndWaitAsync(w.MemberA, thread, "@helper actually add step 2");
        f.Clock.Advance(SkillLimits.ReviewInterval + TimeSpan.FromMinutes(1));
        await ReviewAsync(thread, null, View("ship"), Manage("""{"action":"patch","name":"ship","body":"1. Test.\n2. Ship."}"""), new FakeStep("done"));
        var afterPatch = await HeadAsync(skill.Id);
        afterPatch.UseCount.ShouldBe(0);
        afterPatch.FrictionUseCount.ShouldBe(0);
        afterPatch.TelemetryResetAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task reviewer_cannot_auto_prune_human_backed_skill_but_can_reversibly_prune_agent_concluded_skill()
    {
        var w = await WorldAsync();
        var createRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(w.MemberA);
            s.Post.Json(new { name = "human-skill", description = "Steps", body = "1. Keep.", scope = "room", roomId = w.PrivateA })
                .ToUrl($"/api/agents/{SkillWorld.Agent}/skills");
            s.StatusCodeShouldBe(200);
        });
        using var createdJson = System.Text.Json.JsonDocument.Parse(await createRes.ReadAsTextAsync());
        var humanSkillId = createdJson.RootElement.GetProperty("skillId").GetGuid();

        var thread = await ChatAsync(w.MemberA, w.PrivateA);
        // First review creates an AgentConclusion-only skill.
        await ReviewAsync(thread, null, Create("agent-skill", body: "1. Temp."), new FakeStep("done"));
        var agentSkill = (await f.AllSkillsAsync()).Single(s => s.Name == "agent-skill");

        await f.PostAndWaitAsync(w.MemberA, thread, "@helper clean up unused");
        f.Clock.Advance(SkillLimits.ReviewInterval + TimeSpan.FromMinutes(1));
        Mark();

        await ReviewAsync(thread, null,
            View("human-skill"),
            Manage("""{"action":"delete","name":"human-skill"}"""),
            View("agent-skill"),
            Manage("""{"action":"delete","name":"agent-skill"}"""),
            new FakeStep("done"));

        var answers = Prompts[^1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result!.ToString()!).ToList();
        answers.ShouldContain(SkillCopy.ProtectedFromAutoPrune("human-skill"));
        (await HeadAsync(humanSkillId)).DeletedAt.ShouldBeNull();

        var deletedAgentSkill = await HeadAsync(agentSkill.Id);
        deletedAgentSkill.DeletedAt.ShouldNotBeNull();
        var deleteVersion = (await f.AllSkillVersionsAsync(agentSkill.Id)).Single(v => v.Kind == SkillChangeKind.Deleted);
        await f.Host.Scenario(s => { s.AsPerson(w.MemberA); s.Post.Url($"/api/skill-changes/{deleteVersion.Id}/undo"); s.StatusCodeShouldBe(204); });
        (await HeadAsync(agentSkill.Id)).DeletedAt.ShouldBeNull();
    }
}
