using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class TurnLoaderQueryCounterTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task turn_loader_batches_reads_into_at_most_three_round_trips_without_duplicate_org_person_or_agent_queries()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");
        var turnId = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnStarted>().Single().TurnId;

        var reads = new QueryCounter();
        LoadedTurn? loaded;
        using (var scope = f.Host.Services.CreateScope())
        await using (var q = f.Query())
        {
            q.Logger = reads;
            loaded = await TurnLoader.LoadAsync(
                q,
                scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>(),
                fam.PJThread,
                turnId,
                CancellationToken.None);
        }

        loaded.ShouldNotBeNull();
        loaded.Organization.ShouldNotBeNull();
        loaded.Thread.ShouldNotBeNull();
        reads.Commands.ShouldBeLessThanOrEqualTo(3);
        reads.StatementsTouching("mt_doc_organization").ShouldBe(1);
        reads.StatementsTouching("mt_doc_person").ShouldBe(1);
        reads.StatementsTouching("mt_doc_agentdefinition").ShouldBeLessThanOrEqualTo(2);
    }
}
