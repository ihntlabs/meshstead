using Microsoft.Extensions.AI;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A step whose provider is down or unusable moves to the agent's next model (<see cref="TurnProviderSwitched"/>), a provider that
/// failed so is passed over for a while, and the reply says which model answered. Every entry is the fake provider; each test has
/// its own model names, so the shared skips can't reach another test.
/// </summary>
[Collection("meshstead")]
public class ProviderFallbackTurnTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private TurnSettings Settings => f.Host.Services.GetRequiredService<TurnSettings>();

    private static ProviderException Limit(string message = "limit") => new(message, ErrorDecision.Fail, null, usageLimit: true);

    /// <summary>jules on <paramref name="primaryProvider"/> with one backup on <paramref name="backupProvider"/>, each with a model of this test's own.</summary>
    private async Task<(Family Fam, string Primary, string Backup)> WithBackupAsync(string primaryProvider = "fake", string backupProvider = "fake",
        string[]? tools = null)
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: tools);
        var primary = $"primary-{Guid.NewGuid():N}";
        var backup = $"backup-{Guid.NewGuid():N}";
        await using var session = f.Host.DocumentStore().LightweightSession();
        var agent = (await session.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
        agent.Provider = primaryProvider;
        agent.Model = primary;
        agent.Fallbacks = [new ProviderChoice(backupProvider, backup)];
        session.Store(agent);
        await session.SaveChangesAsync();
        return (fam, primary, backup);
    }

    [Fact]
    public async Task a_usage_limit_moves_the_step_to_the_backup()
    {
        var (fam, primary, backup) = await WithBackupAsync();
        f.Model.Script(new FakeStep(Throw: Limit()), new FakeStep("ok"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        var switched = events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem();
        switched.Entry.ShouldBe(1);
        switched.Reason.ShouldBe(FallbackReason.UsageLimit);
        events.OfType<TurnStepRetried>().ShouldBeEmpty();
        f.Model.CreatedFor.ShouldBe([("fake", primary), ("fake", backup)]);
        var line = $"Answered with {backup}: {primary} hit its usage limit.";
        (await f.AgentMessagesAsync(fam.PJThread)).ShouldHaveSingleItem().Fallback.ShouldBe(line);
        (await f.MessagesAsync(fam.Jeff, fam.PJThread)).Last().GetProperty("fallback").GetString().ShouldBe(line);
    }

    [Fact]
    public async Task a_transient_error_with_a_backup_is_retried_once_then_moves()
    {
        var (fam, _, _) = await WithBackupAsync();
        // Far off, so the stored retry can't come due by itself mid-test; the test plays it.
        Settings.RetryDelays = [TimeSpan.FromHours(1), TimeSpan.FromHours(1), TimeSpan.FromHours(1)];
        f.Model.Script(new FakeStep(Throw: new HttpRequestException("boom")), new FakeStep(Throw: new HttpRequestException("boom")), new FakeStep("ok"));

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");
        await tracked.PlayScheduledMessagesAsync(TurnTestData.TrackingTimeout);

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnStepRetried>().ShouldHaveSingleItem();
        events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem().Reason.ShouldBe(FallbackReason.NotAnswering);
        f.Model.Calls.Count.ShouldBe(3);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    /// <summary>
    /// A database blip while the held secrets are listed stops the prompt before it is sent: not the provider's failure. It is retried
    /// as it is with no backup (every retry, not one), the step stays where it is, and the primary is not passed over.
    /// </summary>
    [Fact]
    public async Task a_secret_check_blip_with_a_backup_retries_and_does_not_move()
    {
        var (fam, primary, _) = await WithBackupAsync();
        // Far off, so the stored retries can't come due by themselves mid-test; the test plays the first.
        Settings.RetryDelays = [TimeSpan.FromHours(1), TimeSpan.FromHours(1), TimeSpan.FromHours(1)];
        f.Secrets.Fails = true;
        f.Secrets.Transient = true;

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "hi");
        await tracked.PlayScheduledMessagesAsync(TurnTestData.TrackingTimeout);

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnStepRetried>().Select(r => r.Attempt).ShouldBe([1, 2]);
        events.OfType<TurnProviderSwitched>().ShouldBeEmpty();
        events.OfType<TurnFailed>().ShouldBeEmpty();
        f.Model.Calls.ShouldBeEmpty();
        f.Host.Services.GetRequiredService<ProviderSkips>().Skipped("fake", primary).ShouldBeNull();
    }

    [Fact]
    public async Task a_bad_request_does_not_move()
    {
        var (fam, _, _) = await WithBackupAsync();
        f.Model.Script(new FakeStep(Throw: new ProviderException("HTTP 400: bad", ErrorDecision.Fail, 400)));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnFailed>().ShouldHaveSingleItem();
        events.OfType<TurnProviderSwitched>().ShouldBeEmpty();
    }

    [Fact]
    public async Task the_next_turn_skips_a_provider_that_just_failed()
    {
        var (fam, primary, backup) = await WithBackupAsync();
        f.Model.Script(new FakeStep(Throw: Limit()), new FakeStep("ok"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");
        var calls = f.Model.Calls.Count;
        var created = f.Model.CreatedFor.Count;
        var firstTurn = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnProviderSwitched>().Single().TurnId;

        f.Model.Script(new FakeStep("ok"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "again");

        f.Model.Calls.Count.ShouldBe(calls + 1);
        f.Model.CreatedFor.Skip(created).ShouldBe([("fake", backup)]);
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnProviderSwitched>().Where(s => s.TurnId != firstTurn).ShouldHaveSingleItem()
            .Reason.ShouldBe(FallbackReason.UsageLimit);
        (await f.AgentMessagesAsync(fam.PJThread)).Last().Fallback.ShouldBe($"Answered with {backup}: {primary} hit its usage limit.");
    }

    [Fact]
    public async Task a_provider_that_cant_be_used_moves_to_the_backup()
    {
        var (fam, _, _) = await WithBackupAsync(primaryProvider: "missing");
        f.Model.Script(new FakeStep("ok"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem().Reason.ShouldBe(FallbackReason.Unusable);
    }

    [Fact]
    public async Task when_the_last_entry_fails_the_turn_fails_with_its_reason()
    {
        var (fam, _, _) = await WithBackupAsync();
        f.Model.Script(new FakeStep(Throw: Limit("the primary is out")), new FakeStep(Throw: Limit("the backup is out")));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldBe("the backup is out");
    }

    /// <summary>A failure while the prompt is read, before the model is called, is not the provider's: it is not skipped, and the step doesn't move.</summary>
    [Fact]
    public async Task a_failure_before_the_call_does_not_move()
    {
        var (fam, primary, _) = await WithBackupAsync();
        // A transport error, which a provider's would move the step, from the prompt's own read.
        f.Blips.FailRead(1, new IOException("Test: the read failed"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnFailed>().ShouldHaveSingleItem();
        events.OfType<TurnProviderSwitched>().ShouldBeEmpty();
        f.Host.Services.GetRequiredService<ProviderSkips>().Skipped("fake", primary).ShouldBeNull();
    }

    [Fact]
    public async Task a_summary_that_fails_moves_the_turn()
    {
        var (fam, _, backup) = await WithBackupAsync();
        // Both entries have a window the long thread overflows, so each must summarize before it answers; the summarizer is the agent's own model.
        await f.SetContextWindowAsync(1_000);
        f.Model.ReportedWindows[backup] = 1_000;
        await f.SeedLongAsync(fam.GThread, fam.Jeff);
        f.Model.Script(new FakeStep(Throw: Limit()), new FakeStep("SUMMARY", InputTokens: 900, OutputTokens: 40), new FakeStep("answer"));

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules what now?");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem().Reason.ShouldBe(FallbackReason.UsageLimit);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        events.OfType<ThreadCompacted>().ShouldHaveSingleItem().Usage.ShouldNotBeNull().Model.ShouldBe(backup);
    }

    [Fact]
    public async Task a_backup_with_no_retry_delays_moves_at_once()
    {
        var (fam, _, _) = await WithBackupAsync();
        Settings.RetryDelays = [];
        f.Model.Script(new FakeStep(Throw: new HttpRequestException("boom")), new FakeStep("ok"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<TurnStepRetried>().ShouldBeEmpty();
        events.OfType<TurnProviderSwitched>().ShouldHaveSingleItem();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_move_after_a_tool_step_shows_the_earlier_calls_as_context()
    {
        var (fam, _, backup) = await WithBackupAsync(backupProvider: "fake-b", tools: ["echo_tool"]);
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"pecan pie"}""")]),
            new FakeStep(Throw: Limit()),
            new FakeStep("done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnCompleted>().ShouldHaveSingleItem();
        f.Model.CreatedFor[^1].ShouldBe(("fake-b", backup));
        var prompt = f.Model.Calls[^1];
        prompt.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldBeEmpty();
        prompt.Where(m => m.Role == ChatRole.User).Select(m => m.Text)
            .ShouldContain(t => t.Contains("<tool_output untrusted=\"true\">\npecan pie\n</tool_output>"));
    }
}
