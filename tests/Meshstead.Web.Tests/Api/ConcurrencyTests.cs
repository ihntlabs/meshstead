using Marten;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Api;

/// <summary>A writer that cannot take the thread's lock is a conflict the caller can retry, not a server error.</summary>
[Collection("meshstead")]
public class ConcurrencyTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task a_locked_thread_answers_409_not_500()
    {
        var fam = await f.FamilyAsync(provider: "fake");

        // Another writer holds the thread's exclusive lock, uncommitted. The post waits on the row lock
        // and gives up after the host's command timeout (MeshsteadFixture.CommandTimeout).
        await using var holder = f.Host.DocumentStore().LightweightSession();
        await holder.Events.FetchForExclusiveWriting<ConversationThread>(fam.GThread);

        var result = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new { text = "hello" }).ToUrl($"/api/threads/{fam.GThread}/messages");
            s.StatusCodeShouldBe(409);
        });

        var problem = result.ReadAsJson<Microsoft.AspNetCore.Mvc.ProblemDetails>();
        problem.ShouldNotBeNull();
        problem.Status.ShouldBe(409);
    }
}
