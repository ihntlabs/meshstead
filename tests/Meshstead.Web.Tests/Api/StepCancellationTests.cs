using Microsoft.Extensions.Logging;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Two cancellations reach a step's model call, and they mean different things. The provider not answering within
/// the turn's timeout (the step's own linked token) fails the turn, as "timeout:". The handler's own token being
/// cancelled (Wolverine's execution timeout, or the host shutting down) says nothing about the turn: the step lets the
/// cancellation go to Wolverine, and nothing is written.
/// </summary>
[Collection("meshstead")]
public class StepCancellationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>A started turn, at step 0, answering a seeded message; nothing has called the model for it.</summary>
    private async Task<(Guid Thread, Guid Turn)> StartedTurnAsync()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var trigger = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "@jules hello");
        var turn = TurnIds.ForTrigger(trigger, "jules").Value;
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(fam.PJThread, new TurnStarted(turn, fam.Jeff, "jules", trigger, At: DateTimeOffset.UtcNow));
        await session.SaveChangesAsync();
        return (fam.PJThread, turn);
    }

    /// <summary>Runs step 1 of the turn the way Wolverine would, with <paramref name="ct"/> as the handler's token.</summary>
    private async Task DecideAsync(Guid thread, Guid turn, CancellationToken ct)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        await DecideNextHandler.Handle(new DecideNext(thread, turn, 1),
            sp.GetRequiredService<IDocumentStore>(), sp.GetRequiredService<IOrgSnapshotSource>(), sp.GetRequiredService<IConversationReader>(),
            sp.GetRequiredService<IAgentChatClientFactory>(), sp.GetRequiredService<IToolCatalog>(), sp.GetRequiredService<ITurnNotifier>(),
            sp.GetRequiredService<TurnWriter>(), sp.GetRequiredService<TurnSettings>(), sp.GetRequiredService<CompactionSettings>(),
            sp.GetRequiredService<ContextWindows>(), sp.GetServices<Meshstead.Secrets.IKnownSecrets>(), sp.GetRequiredService<Meshstead.Skills.IBundledSkills>(), sp.GetRequiredService<Meshstead.Memories.IEmbedder>(), sp.GetRequiredService<Meshstead.Memories.TurnQueryEmbeddings>(), sp.GetRequiredService<TimeProvider>(), new Wolverine.Envelope(),
            sp.GetRequiredService<ILogger<DecideNext>>(), ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // an HTTP stack aborted mid-call throws a transport error, not a cancellation
    public async Task the_handlers_own_cancellation_is_let_go_and_writes_nothing(bool asTransportError)
    {
        var (thread, turn) = await StartedTurnAsync();
        if (asTransportError) f.Model.CancelledThrows = new HttpRequestException("the connection was aborted");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCall(gate);
        var before = (await f.ThreadEventsAsync(thread)).Count;

        using var handler = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var thrown = await Should.ThrowAsync<Exception>(() => DecideAsync(thread, turn, handler.Token));

        (thrown is OperationCanceledException || (asTransportError && thrown is ProviderException or HttpRequestException)).ShouldBeTrue(thrown.ToString());
        f.Model.Calls.Count.ShouldBe(1);
        (await f.ThreadEventsAsync(thread)).Count.ShouldBe(before, "nothing is written: the cancellation is let go to Wolverine");
        await using var q = f.Query();
        (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull().Status.ShouldBe(TurnStatus.Started);
    }

    [Fact]
    public async Task a_provider_that_does_not_answer_in_time_fails_the_turn()
    {
        var (thread, turn) = await StartedTurnAsync();
        f.Host.Services.GetRequiredService<TurnSettings>().Timeout = TimeSpan.FromMilliseconds(300);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Model.BlockNextCall(gate);

        await DecideAsync(thread, turn, CancellationToken.None);

        (await f.ThreadEventsAsync(thread)).OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldStartWith("timeout:");
        await using var q = f.Query();
        (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull().Status.ShouldBe(TurnStatus.Failed);
    }
}
