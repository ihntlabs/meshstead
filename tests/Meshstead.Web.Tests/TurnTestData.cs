using Microsoft.Extensions.AI;
using Meshstead.Rooms;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests;

public static class TurnTestData
{
    public static readonly TimeSpan TrackingTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Posts as <paramref name="person"/> and waits until every cascaded message (the turn) has finished.</summary>
    public static async Task PostAndWaitAsync(this MeshsteadFixture f, Guid person, Guid thread, string text) =>
        await f.PostTrackedAsync(person, thread, text);

    /// <summary>
    /// Posts as <paramref name="person"/>, waits until every cascaded message has finished, and returns the
    /// tracked session: what ran, and what was scheduled for later.
    /// </summary>
    public static async Task<ITrackedSession> PostTrackedAsync(this MeshsteadFixture f, Guid person, Guid thread, string text) =>
        await f.Host.TrackActivity().Timeout(TrackingTimeout).ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); })));

    public static async Task<IReadOnlyList<object>> ThreadEventsAsync(this MeshsteadFixture f, Guid thread)
    {
        await using var q = f.Query();
        var events = await q.Events.FetchStreamAsync(thread);
        return events.Select(e => e.Data).ToList();
    }

    public static async Task<List<MessageRecord>> AgentMessagesAsync(this MeshsteadFixture f, Guid thread)
    {
        await using var q = f.Query();
        return (await q.Query<MessageRecord>().Where(m => m.ThreadId == thread && m.AuthorKind == AuthorKind.Agent).ToListAsync())
            .OrderBy(m => m.Version).ToList();
    }

    public static string SystemText(this IList<ChatMessage> call) => call.First(m => m.Role == ChatRole.System).Text;
    /// <summary>The per-turn "This turn" note: the last system message that opens with it (a step-limit note may follow it).</summary>
    public static string TailText(this IList<ChatMessage> call) => call.Last(m => m.Role == ChatRole.System && m.Text.StartsWith("## This turn\n", StringComparison.Ordinal)).Text;
    public static IEnumerable<string> AllText(this IList<ChatMessage> call) => call.Select(m => m.Text);

    /// <summary>
    /// Everything a prompt carries as text: every text part, every tool-call argument value and every tool
    /// result. <see cref="ChatMessage.Text"/> leaves tool results out, so a leak check needs this.
    /// </summary>
    public static IEnumerable<string> Everything(this IList<ChatMessage> call) =>
        call.SelectMany(m => m.Contents).SelectMany<AIContent, string>(c => c switch
        {
            TextContent t => [t.Text],
            FunctionCallContent fc => (fc.Arguments ?? new Dictionary<string, object?>()).Values.Select(v => v?.ToString() ?? ""),
            FunctionResultContent fr => [fr.Result?.ToString() ?? ""],
            _ => Enumerable.Empty<string>(),
        });
}
