using Microsoft.Extensions.AI;
using Porchlight.Rooms;
using Wolverine.Tracking;

namespace Porchlight.Web.Tests;

public static class TurnTestData
{
    public static readonly TimeSpan TrackingTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Posts as <paramref name="person"/> and waits until every cascaded message (the turn) has finished.</summary>
    public static async Task PostAndWaitAsync(this PorchlightFixture f, Guid person, Guid thread, string text)
    {
        await f.Host.TrackActivity().Timeout(TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); })));
    }

    public static async Task<IReadOnlyList<object>> ThreadEventsAsync(this PorchlightFixture f, Guid thread)
    {
        await using var q = f.Query();
        var events = await q.Events.FetchStreamAsync(thread);
        return events.Select(e => e.Data).ToList();
    }

    public static async Task<List<MessageRecord>> AgentMessagesAsync(this PorchlightFixture f, Guid thread)
    {
        await using var q = f.Query();
        return (await q.Query<MessageRecord>().Where(m => m.ThreadId == thread && m.AuthorKind == AuthorKind.Agent).ToListAsync())
            .OrderBy(m => m.Version).ToList();
    }

    public static string SystemText(this IList<ChatMessage> call) => call.First(m => m.Role == ChatRole.System).Text;
    public static IEnumerable<string> AllText(this IList<ChatMessage> call) => call.Select(m => m.Text);
}
