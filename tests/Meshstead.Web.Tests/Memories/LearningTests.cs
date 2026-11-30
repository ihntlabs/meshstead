using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Jobs;
using Meshstead.Memories;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Turns;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Memories;

[Collection("meshstead")]
public class LearningTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync()
    {
        f.Model.Reset();
        return ValueTask.CompletedTask;
    }

    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Past = Quiet + TimeSpan.FromMinutes(1);
    private int _call;
    private int _chatCalls;

    private FakeStep Learned(params object[] facts) =>
        new(Calls: [new FakeCall($"l{++_call}", LearningPrompt.ToolName, JsonSerializer.Serialize(new { facts }))]);

    private void Mark() => _chatCalls = f.Model.Calls.Count;
    private IReadOnlyList<IList<ChatMessage>> Prompts => [.. f.Model.Calls.Skip(_chatCalls)];
    private string UserPrompt(int index = 0) => Prompts[index].Last(m => m.Role == ChatRole.User).Text;

    private async Task<Guid> LastTurnAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.Query<TurnRecord>().Where(t => t.ThreadId == thread).ToListAsync()).OrderBy(t => t.StartedAt).Last().Id;
    }

    private async Task<ITrackedSession> RunLearnerAsync(Guid thread, Guid? turn = null, params FakeStep[] script)
    {
        f.Model.Script(script);
        var message = new LearnFromChat(thread, turn ?? await LastTurnAsync(thread));
        return await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(message);
    }

    private async Task<IReadOnlyList<LearnedMemory>> ThreadMemoriesAsync(Guid thread, string agent = "jules")
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<LearnedStore>();
        await using var q = f.Query();
        return await q.Query<LearnedMemory>().Where(m => m.ThreadId == thread && m.Agent == agent).OrderBy(m => m.At).ToListAsync();
    }

    [Fact]
    public async Task a_quiet_private_chat_is_learned_from_once()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var ended = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "My daughter Ella starts college in August.");

        var turnId = await LastTurnAsync(fam.PJThread);
        var env = ended.Scheduled.Envelopes().Single(e => e.Message is LearnFromChat);
        env.Message.ShouldBe(new LearnFromChat(fam.PJThread, turnId));
        env.ScheduledTime.ShouldNotBeNull().ShouldBe(f.Clock.GetUtcNow() + Quiet, TimeSpan.FromSeconds(30));

        await using (var q = f.Query())
        {
            var posted = (await q.Query<MessageRecord>()
                .Where(m => m.ThreadId == fam.PJThread && m.AuthorKind == AuthorKind.Person)
                .ToListAsync()).Single();

            f.Clock.Advance(Past);
            Mark();
            await RunLearnerAsync(fam.PJThread, turnId,
                Learned(new { text = "Jeff's daughter Ella starts college in August.", cites = new[] { 1 }, about_speaker = true, replaces = (string?)null }));

            Prompts.Count.ShouldBe(1);
            // Not a forced tool choice: DeepSeek's thinking mode refuses one (400), as SkillReviewer found.
            f.Model.LastToolMode.ShouldBe(ChatToolMode.Auto);
            var stored = await q.Query<LearnedMemory>().Where(m => m.ThreadId == fam.PJThread).ToListAsync();
            var m = stored.ShouldHaveSingleItem();
            m.Home.ShouldBe($"person:{fam.Jeff}");
            m.Agent.ShouldBe("jules");
            m.ThreadId.ShouldBe(fam.PJThread);
            m.Sources.ShouldBe([posted.Id]);
            m.About.ShouldBe(fam.Jeff);
            m.Text.ShouldBe("Jeff's daughter Ella starts college in August.");

            // Invoked again with nothing new -> no model call.
            await RunLearnerAsync(fam.PJThread, turnId);
            Prompts.Count.ShouldBe(1);
        }
    }

    [Fact]
    public async Task learning_uses_the_backup_while_the_primary_is_skipped()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var primary = $"primary-{Guid.NewGuid():N}";
        var backup = $"backup-{Guid.NewGuid():N}";
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Model = primary;
            agent.Fallbacks = [new ProviderChoice("fake", backup)];
            session.Store(agent);
            await session.SaveChangesAsync();
        }
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "My daughter Ella starts college in August.");
        f.Clock.Advance(Past);
        f.Host.Services.GetRequiredService<ProviderSkips>().Fail("fake", primary, FallbackReason.UsageLimit);
        var created = f.Model.CreatedFor.Count;

        await RunLearnerAsync(fam.PJThread, null,
            Learned(new { text = "Jeff's daughter Ella starts college in August.", cites = new[] { 1 }, about_speaker = true, replaces = (string?)null }));

        f.Model.CreatedFor.Skip(created).ShouldBe([("fake", backup)]);
        await using var q = f.Query();
        (await q.Query<ProviderCallRecord>().Where(c => c.ThreadId == fam.PJThread && c.Purpose == "memory learning").ToListAsync())
            .ShouldHaveSingleItem().Model.ShouldBe(backup);
    }

    [Fact]
    public async Task basic_is_kept_only_in_a_private_chat_for_the_speaker()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "My daughter Ella starts college in August, and I play bass.");
        f.Clock.Advance(Past);
        await RunLearnerAsync(fam.PJThread, null,
            Learned(
                new { text = "Jeff plays bass.", cites = new[] { 1 }, about_speaker = true, replaces = (string?)null, basic = true },
                new { text = "Ella starts college in August.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null, basic = true }));

        f.Model.Script(new FakeStep("Noted."));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules I play drums too.");
        f.Clock.Advance(Past);
        await RunLearnerAsync(fam.GThread, null,
            Learned(new { text = "Jeff plays drums.", cites = new[] { 1 }, about_speaker = true, replaces = (string?)null, basic = true }));

        await using var q = f.Query();
        var rows = await q.Query<LearnedMemory>().ToListAsync();
        rows.Single(m => m.Text == "Jeff plays bass.").Basic.ShouldBeTrue();
        rows.Single(m => m.Text == "Ella starts college in August.").Basic.ShouldBeFalse();
        // Said in a room: about Jeff, from his own words, and still not basic.
        var drums = rows.Single(m => m.Text == "Jeff plays drums.");
        drums.About.ShouldBe(fam.Jeff);
        drums.Basic.ShouldBeFalse();
    }

    [Fact]
    public async Task facts_that_cite_nothing_shown_or_repeat_one_already_learned_are_dropped()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "We deploy on Postgres 16.");
        f.Clock.Advance(Past);

        await RunLearnerAsync(fam.PJThread, null,
            Learned(new { text = "We deploy on Postgres 16.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null }));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Remember that deploy rule too.");
        f.Clock.Advance(Past);
        Mark();

        await RunLearnerAsync(fam.PJThread, null,
            Learned(
                new { text = "Bogus citation.", cites = new[] { 99 }, about_speaker = false, replaces = (string?)null },
                new { text = "Empty citation.", cites = Array.Empty<int>(), about_speaker = false, replaces = (string?)null },
                new { text = "  we   DEPLOY on   postgres 16. ", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null }));

        Prompts.Count.ShouldBe(1);
        await using var q = f.Query();
        var rows = await q.Query<LearnedMemory>().Where(m => m.ThreadId == fam.PJThread).ToListAsync();
        rows.Count.ShouldBe(1);
        rows[0].Text.ShouldBe("We deploy on Postgres 16.");
    }

    [Fact]
    public async Task a_replacement_hides_the_old_fact_and_only_this_chats_are_shown()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var otherThread = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Other");
        var otherMsg = await f.SeedMessageAsync(otherThread, fam.Jeff, "Other chat secret fact.");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(),
                OrgId = await f.OrgOfAsync(fam.Jeff),
                Agent = "jules",
                Home = $"person:{fam.Jeff}",
                ThreadId = otherThread,
                Text = "Other-chat-only fact ZXQ-77",
                Sources = [otherMsg],
                At = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "We deploy on Postgres 16.");
        f.Clock.Advance(Past);
        await RunLearnerAsync(fam.PJThread, null,
            Learned(new { text = "We deploy on Postgres 16.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null }));

        Guid oldId;
        await using (var q = f.Query())
            oldId = (await q.Query<LearnedMemory>().Where(m => m.ThreadId == fam.PJThread).ToListAsync()).Single().Id;

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Actually we upgraded to Postgres 17.");
        f.Clock.Advance(Past);
        Mark();

        await RunLearnerAsync(fam.PJThread, null,
            Learned(new { text = "We deploy on Postgres 17.", cites = new[] { 1 }, about_speaker = false, replaces = oldId.ToString() }));

        UserPrompt().ShouldNotContain("Other-chat-only fact ZXQ-77");
        UserPrompt().ShouldContain(oldId.ToString());

        await using (var q = f.Query())
        {
            var rows = await q.Query<LearnedMemory>().Where(m => m.ThreadId == fam.PJThread).OrderBy(m => m.At).ToListAsync();
            rows.Count.ShouldBe(2);
            var oldRow = rows.Single(r => r.Id == oldId);
            var newRow = rows.Single(r => r.Id != oldId);
            oldRow.ReplacedBy.ShouldBe(newRow.Id);
            newRow.Text.ShouldBe("We deploy on Postgres 17.");
        }
    }

    [Fact]
    public async Task a_chat_deleted_or_a_source_forgotten_while_the_model_works_keeps_nothing()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);

        // Case 1: HoldCall -> DELETE thread -> no row, no claim left.
        var t1 = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Case 1");
        await f.PostAndWaitAsync(fam.Jeff, t1, "Fact one.");
        var turn1 = await LastTurnAsync(t1);
        f.Clock.Advance(Past);

        var reached1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached1, release1);
        f.Model.Script(Learned(new { text = "Deleted chat fact.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null }));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            var run = bus.InvokeAsync(new LearnFromChat(t1, turn1));
            await reached1.Task;
            await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/threads/{t1}"); s.StatusCodeShouldBe(202); });
            release1.SetResult();
            await run;
        }));

        await using (var q = f.Query())
        {
            (await q.Query<LearnedMemory>().Where(m => m.ThreadId == t1).ToListAsync()).ShouldBeEmpty();
            (await q.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(t1, "jules"))).ShouldBeNull();
        }

        // Case 2: HoldCall -> forget a memory of this chat shown to the run -> nothing kept, cursor stays at prior version.
        var t2 = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Case 2");
        await f.PostAndWaitAsync(fam.Jeff, t2, "Initial fact.");
        f.Clock.Advance(Past);
        await RunLearnerAsync(t2, null,
            Learned(new { text = "Initial fact.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null }));

        long cursorBefore2;
        LearnedMemory shown2;
        await using (var q = f.Query())
        {
            shown2 = (await q.Query<LearnedMemory>().Where(m => m.ThreadId == t2).ToListAsync()).Single();
            cursorBefore2 = (await q.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(t2, "jules")))!.UpToVersion;
        }

        await f.PostAndWaitAsync(fam.Jeff, t2, "Second fact while running.");
        var turn2 = await LastTurnAsync(t2);
        f.Clock.Advance(Past);

        var reached2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached2, release2);
        f.Model.Script(Learned(new { text = "Second fact while running.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null }));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            var run = bus.InvokeAsync(new LearnFromChat(t2, turn2));
            await reached2.Task;
            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                await s.Events.FetchForExclusiveWriting<ConversationThread>(t2);
                var current = (await s.LoadAsync<LearnedMemory>(shown2.Id))!;
                await LearnedStore.ForgetAsync(s, current, f.Clock.GetUtcNow(), CancellationToken.None);
                await s.SaveChangesAsync();
            }
            release2.SetResult();
            await run;
        }));

        await using (var q = f.Query())
        {
            (await q.Query<LearnedMemory>().Where(m => m.ThreadId == t2).ToListAsync()).ShouldBeEmpty();
            var claim2 = (await q.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(t2, "jules")))!;
            claim2.UpToVersion.ShouldBe(cursorBefore2);
            claim2.Outcome.ShouldBe(MemoryLearning.Stopped);
        }

        // Case 3: HoldCall -> forget a memory citing message A -> candidate citing A is dropped, candidate citing B is kept.
        var t3 = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Case 3");
        await f.PostAndWaitAsync(fam.Jeff, t3, "Message A and B setup.");
        f.Clock.Advance(Past);
        await RunLearnerAsync(t3, null,
            Learned(new { text = "Initial T3 fact.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null }));

        var extraMsgA = await f.SeedMessageAsync(t3, fam.Jeff, "Message A for forget");
        var extraMsgB = await f.SeedMessageAsync(t3, fam.Jeff, "Message B stays valid");
        var turn3 = await LastTurnAsync(t3);
        // Simulate a separately learned/seeded memory citing extraMsgA (from another batch / memory) NOT shown in t3's active 60, OR mark ForgottenSource via ForgetAsync:
        // Wait: if we seed it as an ALREADY replaced memory pointing to initial, forgetting it doesn't shrink active shown, and writes ForgottenSource(jules, extraMsgA)!
        Guid shownActiveId;
        await using (var q = f.Query())
            shownActiveId = (await q.Query<LearnedMemory>().Where(m => m.ThreadId == t3).ToListAsync()).Single().Id;
        var priorCitingA = new LearnedMemory
        {
            Id = Guid.NewGuid(),
            OrgId = await f.OrgOfAsync(fam.Jeff),
            Agent = "jules",
            Home = $"person:{fam.Jeff}",
            ThreadId = t3,
            Text = "Old phrasing for A",
            Sources = [extraMsgA],
            ReplacedBy = shownActiveId,
            At = f.Clock.GetUtcNow().AddMinutes(-5),
        };
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(priorCitingA);
            await s.SaveChangesAsync();
        }

        f.Clock.Advance(Past);
        var reached3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached3, release3);
        f.Model.Script(Learned(
            new { text = "Fact citing forgotten A.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null },
            new { text = "Fact citing valid B.", cites = new[] { 2 }, about_speaker = false, replaces = (string?)null }));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            var run = bus.InvokeAsync(new LearnFromChat(t3, turn3));
            await reached3.Task;
            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                await s.Events.FetchForExclusiveWriting<ConversationThread>(t3);
                var loaded = (await s.LoadAsync<LearnedMemory>(priorCitingA.Id))!;
                await LearnedStore.ForgetAsync(s, loaded, f.Clock.GetUtcNow(), CancellationToken.None);
                await s.SaveChangesAsync();
            }
            release3.SetResult();
            await run;
        }));

        await using (var q = f.Query())
        {
            var texts = (await q.Query<LearnedMemory>().Where(m => m.ThreadId == t3).ToListAsync()).Select(m => m.Text).ToList();
            texts.ShouldNotContain("Fact citing forgotten A.");
            texts.ShouldContain("Fact citing valid B.");
        }
    }

    [Fact]
    public async Task a_chat_that_never_goes_quiet_learns_after_an_hour()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var start = f.Clock.GetUtcNow();
        // A stand-in for the scheduler: every LearnFromChat the app scheduled, delivered once due (superseded ones too).
        var pending = new List<(DateTimeOffset At, LearnFromChat Message)>();
        void Collect(ITrackedSession s) =>
            pending.AddRange(s.Scheduled.Envelopes().Where(e => e.Message is LearnFromChat)
                .Select(e => (e.ScheduledTime ?? f.Clock.GetUtcNow(), (LearnFromChat)e.Message!)));
        async Task<int> LearnerRunsAsync()
        {
            await using var q = f.Query();
            return await q.Query<ProviderCallRecord>().CountAsync(c => c.ThreadId == fam.PJThread && c.Purpose == "memory learning");
        }
        async Task DeliverDueAsync()
        {
            foreach (var due in pending.Where(p => p.At <= f.Clock.GetUtcNow()).ToList())
            {
                pending.Remove(due);
                if (f.Model.Scripted == 0)
                    f.Model.Script(Learned(new { text = "Jeff is planning the garden.", cites = new[] { 1 }, about_speaker = true, replaces = (string?)null }));
                Collect(await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(due.Message));
            }
            f.Model.ClearScript();
        }

        // A message every five minutes for 80 minutes: the chat is never quiet for ten.
        for (var minute = 0; minute <= 80; minute += 5)
        {
            if (minute > 0) f.Clock.Advance(TimeSpan.FromMinutes(5));
            await DeliverDueAsync();
            if (minute == 55) (await LearnerRunsAsync()).ShouldBe(0, "not yet an hour");
            if (minute == 75) (await LearnerRunsAsync()).ShouldBe(1, "a busy chat learns after about an hour");
            Collect(await f.PostTrackedAsync(fam.Jeff, fam.PJThread, minute == 0 ? "I am planning the garden this spring." : $"More about the garden ({minute})."));
        }
        (await ThreadMemoriesAsync(fam.PJThread)).ShouldContain(m => m.Text == "Jeff is planning the garden.");

        // A new message, then a turn left open: the cap never runs while it is open, and deliveries do not pile up.
        Collect(await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "One more thing about the garden."));
        Guid trigger;
        await using (var q = f.Query())
            trigger = (await q.Query<MessageRecord>().Where(m => m.ThreadId == fam.PJThread && m.AuthorKind == AuthorKind.Person).ToListAsync())
                .OrderBy(m => m.Version).Last().Id;
        // A newer turn that has started and stays open (a long tool call, an approval): the cap waits for it, without dropping the delivery.
        var open = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Events.Append(fam.PJThread, new TurnQueued(open, "jules", trigger, TurnMode.Required),
                new TurnStarted(open, fam.Jeff, "jules", trigger, At: f.Clock.GetUtcNow()));
            await s.SaveChangesAsync();
        }
        while (f.Clock.GetUtcNow() < start + TimeSpan.FromMinutes(160))
        {
            f.Clock.Advance(TimeSpan.FromMinutes(1));
            await DeliverDueAsync();
            // Past the two that the last two turns scheduled, one delivery waits per chat however long the turn stays open.
            if (f.Clock.GetUtcNow() > start + TimeSpan.FromMinutes(95))
                pending.Count.ShouldBeLessThanOrEqualTo(1, "one learning delivery waits per chat");
        }
        (await LearnerRunsAsync()).ShouldBe(1, "nothing is learned while a turn is open");

    }

    [Fact]
    public void past_the_cap_a_delivery_waits_for_a_running_turn_instead_of_ending()
    {
        // The decision alone: a newer turn still running has no delivery of its own yet, so this one must not end.
        var now = DateTimeOffset.Parse("2026-11-26T12:00:00Z");
        var settings = new MemoryLearningSettings();
        var past = now - TimeSpan.FromMinutes(1);
        var running = new TurnRecord { Id = Guid.NewGuid(), Status = TurnStatus.Started, StartedAt = now - TimeSpan.FromMinutes(3) };
        var ended = new TurnRecord { Id = Guid.NewGuid(), Status = TurnStatus.Completed, StartedAt = now - TimeSpan.FromMinutes(8) };

        LearnFromChatHandler.Superseded([running], past, [running], now).ShouldBeFalse("it waits");
        LearnFromChatHandler.DueAt(now + settings.Quiet, past, [running], now, settings).ShouldBe(now + settings.Quiet / 2);
        LearnFromChatHandler.Superseded([ended, running], past, [running], now).ShouldBeTrue("an ended newer turn's delivery waits instead");
        LearnFromChatHandler.Superseded([ended], past, [], now).ShouldBeFalse("with nothing open, any delivery runs");
        LearnFromChatHandler.Superseded([ended], now + TimeSpan.FromMinutes(5), [], now).ShouldBeTrue("before the cap, as always");
    }

    [Fact]
    public async Task nothing_runs_for_a_jobs_turn_an_agent_without_memory_or_learning_off()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        var t1 = await f.StartThreadAsync(fam.Jeff, fam.PJ, "Job/Off checks");
        await f.PostAndWaitAsync(fam.Jeff, t1, "Fact for disabled checks.");
        f.Clock.Advance(Past);
        Mark();

        // Agent without memory_search -> no model call
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await s.LoadAsync<AgentDefinition>("jules"))!;
            agent.Tools.Remove(MemoryTools.Search);
            s.Store(agent);
            await s.SaveChangesAsync();
        }
        await RunLearnerAsync(t1);
        Prompts.ShouldBeEmpty();

        // Agent with memory_search restored, but MemoryLearningOff = true -> no model call
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await s.LoadAsync<AgentDefinition>("jules"))!;
            agent.Tools.Add(MemoryTools.Search);
            agent.MemoryLearningOff = true;
            s.Store(agent);
            await s.SaveChangesAsync();
        }
        await RunLearnerAsync(t1);
        Prompts.ShouldBeEmpty();

        // Job's turn -> TurnWriter.Reviewed excludes it, and LearnFromChatHandler rejects it directly
        var jobTurnId = Guid.NewGuid();
        TurnWriter.Reviewed(new Dictionary<Guid, TurnRecord>
        {
            [jobTurnId] = new() { Id = jobTurnId, InitiatedBy = [Initiators.Job(Guid.NewGuid())] },
        }, [jobTurnId]).ShouldBeEmpty();

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var agent = (await s.LoadAsync<AgentDefinition>("jules"))!;
            agent.MemoryLearningOff = false;
            s.Store(agent);
            s.Insert(new TurnRecord
            {
                Id = jobTurnId,
                ThreadId = t1,
                Agent = "jules",
                InitiatedBy = [Initiators.Job(Guid.NewGuid())],
                Status = TurnStatus.Completed,
                StartedAt = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }
        await RunLearnerAsync(t1, jobTurnId);
        Prompts.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_second_delivery_does_not_take_over_a_running_one()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Fact from turn 1.");
        var turn1 = await LastTurnAsync(fam.PJThread);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Fact from turn 2.");
        var turn2 = await LastTurnAsync(fam.PJThread);
        f.Clock.Advance(Past);
        Mark();

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached, release);
        f.Model.Script(Learned(new { text = "Committed once.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null }));

        ITrackedSession? tracked = null;
        tracked = await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            var first = bus.InvokeAsync(new LearnFromChat(fam.PJThread, turn2));
            await reached.Task;
            // Second delivery for the same latest turn sees RunningSince within the step timeout and reschedules without calling the model.
            await bus.InvokeAsync(new LearnFromChat(fam.PJThread, turn2));
            release.SetResult();
            await first;
        }));

        Prompts.Count.ShouldBe(1);
        tracked.Scheduled.MessagesOf<LearnFromChat>().ShouldContain(m => m.ThreadId == fam.PJThread && m.TurnId == turn2);

        await using var q = f.Query();
        var saved = await q.Query<LearnedMemory>().Where(m => m.ThreadId == fam.PJThread).ToListAsync();
        saved.ShouldHaveSingleItem().Text.ShouldBe("Committed once.");
        // Unused turn1 stays quiet as a sanity check
        turn1.ShouldNotBe(turn2);
    }

    [Fact]
    public async Task outside_cutoff_is_rechecked_at_commit()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        f.Model.Script(new FakeStep("Noted."));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules We ship on Fridays.");
        var turnId = await LastTurnAsync(fam.GThread);
        f.Clock.Advance(Past);
        Mark();

        DateTimeOffset postedAt;
        await using (var q = f.Query())
            postedAt = (await q.Query<MessageRecord>().Where(m => m.ThreadId == fam.GThread && m.AuthorKind == AuthorKind.Person).SingleAsync()).At;

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached, release);
        f.Model.Script(Learned(new { text = "Team ships on Fridays.", cites = new[] { 1 }, about_speaker = false, replaces = (string?)null }));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            var run = bus.InvokeAsync(new LearnFromChat(fam.GThread, turnId));
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                s.Events.Append(fam.GThread, new ToolCallCompleted(turnId, 1, "ext", Meshstead.Tools.ToolOutcome.Succeeded,
                    "outside", $"room:{fam.G}", [], [], false, postedAt.AddSeconds(-1), Outside: true));
                await s.SaveChangesAsync();
            }

            release.SetResult();
            await run;
        }));

        await using var verify = f.Query();
        (await verify.Query<LearnedMemory>().Where(m => m.ThreadId == fam.GThread).ToListAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_multiline_putty_private_key_is_rejected_before_line_collapse()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Remember my server setup.");
        var turnId = await LastTurnAsync(fam.PJThread);
        f.Clock.Advance(Past);

        await RunLearnerAsync(fam.PJThread, turnId, Learned(new
        {
            text = "Key:\nPrivate-Lines: 1\nAAAAB3NzaC1yc2EAAAABJQAAAQEA1234567890",
            cites = new[] { 1 },
            about_speaker = false,
            replaces = (string?)null,
        }));

        await using var q = f.Query();
        (await q.Query<LearnedMemory>().Where(m => m.ThreadId == fam.PJThread).ToListAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task commit_skips_writes_when_the_same_attempt_already_finished()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: [MemoryTools.Search]);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "Jeff drives a blue Tacoma.");
        var turnId = await LastTurnAsync(fam.PJThread);
        f.Clock.Advance(Past);

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.HoldCall(f.Model.Calls.Count + 1, reached, release);
        f.Model.Script(Learned(new { text = "Jeff drives a blue Tacoma.", cites = new[] { 1 }, about_speaker = true, replaces = (string?)null }));

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            var run = bus.InvokeAsync(new LearnFromChat(fam.PJThread, turnId));
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await using (var s = f.Host.DocumentStore().LightweightSession())
            {
                var claim = (await s.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(fam.PJThread, "jules")))!;
                claim.Outcome = MemoryLearning.Done;
                claim.Learned = 1;
                s.Update(claim);
                await s.SaveChangesAsync();
            }

            release.SetResult();
            await run;
        }));

        await using var q = f.Query();
        (await q.Query<LearnedMemory>().Where(m => m.ThreadId == fam.PJThread).ToListAsync()).ShouldBeEmpty();
        var finalClaim = (await q.LoadAsync<MemoryLearning>(MemoryLearning.IdFor(fam.PJThread, "jules")))!;
        finalClaim.Outcome.ShouldBe(MemoryLearning.Done);
        finalClaim.Learned.ShouldBe(1);
    }
}
