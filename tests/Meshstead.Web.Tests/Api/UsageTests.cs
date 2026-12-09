using System.Text.Json;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Api;

/// <summary>What every provider call used, kept per call and totalled per day, agent and model for an admin.</summary>
[Collection("meshstead")]
public class UsageTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Row(string Day, string Agent, string Provider, string Model, int Calls, long InputTokens, long OutputTokens, long CachedInputTokens);

    private async Task<List<Row>> UsageAsync(Guid person, string query = "")
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/admin/usage" + query); });
        return JsonSerializer.Deserialize<List<Row>>(await r.ReadAsTextAsync(), Web)!;
    }

    private static string DayOf(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime).ToString("yyyy-MM-dd");

    private static string Today => DayOf(DateTimeOffset.UtcNow);

    /// <summary>A compaction that used the given tokens at the given instant. Nothing emits one yet, so a test writes it.</summary>
    private async Task AppendCompactionAsync(Family fam, string agent, string model, DateTimeOffset at, long input, long output)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(fam.PJThread, new ThreadCompacted(Guid.NewGuid(), fam.PJThread, Guid.Empty, Guid.Empty, Guid.NewGuid(), agent, [], 1,
            "summary", new TokenUsage("fake", model, input, output, null), at));
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task usage_is_one_row_per_day_agent_and_model()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(
            new FakeStep("one", InputTokens: 100, OutputTokens: 10, CachedInputTokens: 0),
            new FakeStep("two", InputTokens: 200, OutputTokens: 20, CachedInputTokens: 150));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "first");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "second");

        var row = (await UsageAsync(fam.Jeff)).ShouldHaveSingleItem();
        row.ShouldBe(new Row(Today, "jules", "fake", "m", Calls: 2, InputTokens: 300, OutputTokens: 30, CachedInputTokens: 150));
    }

    [Fact]
    public async Task a_call_that_reported_nothing_counts_as_a_call_with_zero_tokens()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(new FakeStep("one", InputTokens: 100, OutputTokens: 10, CachedInputTokens: 5), new FakeStep("two"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "first");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "second");

        var row = (await UsageAsync(fam.Jeff)).ShouldHaveSingleItem();
        row.Calls.ShouldBe(2);
        row.InputTokens.ShouldBe(100);
        row.OutputTokens.ShouldBe(10);
        row.CachedInputTokens.ShouldBe(5);
    }

    [Fact]
    public async Task each_call_is_recorded_with_its_purpose()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(new FakeStep("hi", InputTokens: 100, OutputTokens: 10, CachedInputTokens: 0));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");
        await AppendCompactionAsync(fam, "jules", "m", DateTimeOffset.UtcNow, 40, 4);

        await using var q = f.Query();
        var records = await q.Query<ProviderCallRecord>().ToListAsync();
        records.Count.ShouldBe(2);
        var turn = records.Single(r => r.Purpose == "turn");
        (turn.ThreadId, turn.Agent, turn.Provider, turn.Model, turn.InputTokens, turn.OutputTokens, turn.CachedInputTokens)
            .ShouldBe((fam.PJThread, "jules", "fake", "m", (long?)100, (long?)10, (long?)0));
        turn.TurnId.ShouldBe((await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStarted>().Single().TurnId);
        var compaction = records.Single(r => r.Purpose == "compaction");
        (compaction.ThreadId, compaction.InputTokens, compaction.OutputTokens, compaction.CachedInputTokens)
            .ShouldBe((fam.PJThread, (long?)40, (long?)4, (long?)null));
    }

    [Fact]
    public async Task a_call_record_is_keyed_by_its_event_so_a_rebuild_cannot_double_it()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        f.Model.Script(new FakeStep("hi", InputTokens: 100, OutputTokens: 10));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        await using var q = f.Query();
        var decided = (await q.Events.FetchStreamAsync(fam.PJThread)).Single(e => e.Data is TurnStepDecided);
        (await q.Query<ProviderCallRecord>().ToListAsync()).ShouldHaveSingleItem().Id.ShouldBe(decided.Id);
    }

    [Fact]
    public async Task a_step_without_usage_is_not_a_call()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");
        var decided = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStepDecided>().Single();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Events.Append(fam.PJThread, decided with { Step = 2, Usage = null });
            await session.SaveChangesAsync();
        }

        await using var q = f.Query();
        (await q.Query<ProviderCallRecord>().CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task usage_is_split_by_day_agent_and_model_newest_first_and_stops_at_the_window()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var now = DateTimeOffset.UtcNow;
        var earlier = DayOf(now.AddDays(-2));
        await AppendCompactionAsync(fam, "jules", "m", now, 1, 1);
        await AppendCompactionAsync(fam, "jules", "m", now.AddDays(-2), 2, 2);
        await AppendCompactionAsync(fam, "jules", "a-model", now.AddDays(-2), 4, 4);
        await AppendCompactionAsync(fam, "ada", "m", now.AddDays(-2), 8, 8);
        await AppendCompactionAsync(fam, "jules", "m", now.AddDays(-40), 16, 16);

        var rows = await UsageAsync(fam.Jeff, "?days=30");

        rows.Select(r => (r.Day, r.Agent, r.Model, r.InputTokens)).ShouldBe([
            (Today, "jules", "m", 1L),
            (earlier, "ada", "m", 8L),
            (earlier, "jules", "a-model", 4L),
            (earlier, "jules", "m", 2L),
        ]);
        (await UsageAsync(fam.Jeff, "?days=1")).ShouldHaveSingleItem().InputTokens.ShouldBe(1);
        (await UsageAsync(fam.Jeff, "?days=100")).Sum(r => r.InputTokens).ShouldBe(31);
        (await UsageAsync(fam.Jeff)).Sum(r => r.InputTokens).ShouldBe(15); // 30 days by default
    }

    [Fact]
    public async Task usage_is_admin_only()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/usage"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task days_outside_the_range_are_clamped()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var now = DateTimeOffset.UtcNow;
        await AppendCompactionAsync(fam, "jules", "m", now, 1, 1);
        await AppendCompactionAsync(fam, "jules", "m", now.AddDays(-300), 2, 2);
        await AppendCompactionAsync(fam, "jules", "m", now.AddDays(-400), 4, 4);

        (await UsageAsync(fam.Jeff, "?days=0")).Sum(r => r.InputTokens).ShouldBe(1);    // at least one day
        (await UsageAsync(fam.Jeff, "?days=9999")).Sum(r => r.InputTokens).ShouldBe(3); // at most 366
    }

    [Fact]
    public async Task usage_is_scoped_to_caller_org_and_includes_background_calls()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var otherOrgId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await AppendCompactionAsync(fam, "jules", "m", now, 100, 10);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var famOrgId = (await session.LoadAsync<Meshstead.Orgs.Person>(fam.Jeff))!.OrgId;
            session.Store(new BackgroundProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = famOrgId,
                ThreadId = fam.PJThread,
                Agent = "jules",
                Purpose = "memory learning",
                Provider = "fake",
                Model = "m",
                InputTokens = 50,
                OutputTokens = 5,
                At = now,
            });
            session.Store(new ProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = otherOrgId,
                ThreadId = Guid.NewGuid(),
                TurnId = Guid.NewGuid(),
                Agent = "other-agent",
                Purpose = "turn",
                Provider = "fake",
                Model = "m",
                InputTokens = 999,
                OutputTokens = 99,
                At = now,
            });
            session.Store(new BackgroundProviderCallRecord
            {
                Id = Guid.NewGuid(),
                OrgId = otherOrgId,
                ThreadId = Guid.NewGuid(),
                Agent = "other-agent",
                Purpose = "skill review",
                Provider = "fake",
                Model = "m",
                InputTokens = 777,
                OutputTokens = 77,
                At = now,
            });
            await session.SaveChangesAsync();
        }

        var famRows = await UsageAsync(fam.Jeff);
        var famRow = famRows.ShouldHaveSingleItem();
        famRow.Agent.ShouldBe("jules");
        famRow.Calls.ShouldBe(2);
        famRow.InputTokens.ShouldBe(150);
        famRow.OutputTokens.ShouldBe(15);
    }
}
