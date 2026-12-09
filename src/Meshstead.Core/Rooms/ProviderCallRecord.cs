using JasperFx.Events;
using Marten;
using Marten.Events.Projections;

namespace Meshstead.Rooms;

/// <summary>
/// One provider call and what it used, projected from the event that recorded it: a turn's step
/// (<see cref="TurnStepDecided"/>, purpose "turn") or a compaction (<see cref="ThreadCompacted"/>,
/// purpose "compaction"). A call whose provider reported no counts still has a record, with null counts.
/// </summary>
public sealed class ProviderCallRecord
{
    /// <summary>The id of the event that recorded the call.</summary>
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ThreadId { get; set; }
    public Guid TurnId { get; set; }
    public string Agent { get; set; } = "";
    /// <summary>Why the call was made: "turn" or "compaction".</summary>
    public string Purpose { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CachedInputTokens { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// Non-event-sourced provider calls (e.g. memory learning, skill review) stored separately from
/// <see cref="ProviderCallRecord"/> so projection rebuilds never wipe them.
/// </summary>
public sealed class BackgroundProviderCallRecord
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid ThreadId { get; set; }
    public string Agent { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public long? CachedInputTokens { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// Inline: one <see cref="ProviderCallRecord"/> per <see cref="TurnStepDecided"/> and <see cref="ThreadCompacted"/>
/// that carries usage. Written with the thread's events, so the usage view is never behind.
/// </summary>
public sealed partial class ProviderCallRecordProjection : EventProjection
{
    public async Task Project(IEvent<TurnStepDecided> e, IDocumentOperations ops)
    {
        if (e.Data.Usage is { } usage)
        {
            var orgId = (await ops.LoadAsync<ConversationThread>(e.StreamId))?.OrgId ?? Guid.Empty;
            ops.Store(Record(e.Id, orgId, e.StreamId, e.Data.TurnId, e.Data.Agent, "turn", usage, e.Data.At));
        }
    }

    public async Task Project(IEvent<ThreadCompacted> e, IDocumentOperations ops)
    {
        if (e.Data.Usage is { } usage)
        {
            var orgId = (await ops.LoadAsync<ConversationThread>(e.StreamId))?.OrgId ?? Guid.Empty;
            ops.Store(Record(e.Id, orgId, e.StreamId, e.Data.TurnId, e.Data.Agent, "compaction", usage, e.Data.At));
        }
    }

    private static ProviderCallRecord Record(Guid id, Guid orgId, Guid threadId, Guid turnId, string agent, string purpose, TokenUsage usage, DateTimeOffset at) => new()
    {
        Id = id,
        OrgId = orgId,
        ThreadId = threadId,
        TurnId = turnId,
        Agent = agent,
        Purpose = purpose,
        Provider = usage.Provider,
        Model = usage.Model,
        InputTokens = usage.InputTokens,
        OutputTokens = usage.OutputTokens,
        CachedInputTokens = usage.CachedInputTokens,
        At = at,
    };
}
