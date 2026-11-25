using Meshstead.Memories;
using Meshstead.Orgs;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Memories;

/// <summary>One thing agents remember about the caller.</summary>
public sealed record MemoryView(Guid Id, string Text, string Agent, bool AllAgents, DateTimeOffset At)
{
    public static MemoryView Of(Memory m) => new(m.Id, m.Text, m.Agent, m.AllAgents, m.At);
}

public static class ListMyMemoriesEndpoint
{
    public static async Task<IReadOnlyList<MemoryView>> LoadAsync([NotBody] Person caller, MemoryStore memories, CancellationToken ct) =>
        [.. (await memories.ListForAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct)).Select(MemoryView.Of)];

    /// <summary>The caller's own memories, newest first. A read: the store's session would otherwise make it transactional.</summary>
    [NonTransactional]
    [WolverineGet("/api/me/memories")]
    public static IReadOnlyList<MemoryView> Get([NotBody] IReadOnlyList<MemoryView> views) => views;
}
