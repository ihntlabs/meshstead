using JasperFx.Events;
using Marten.Events.Projections;

namespace Meshstead.Rooms;

/// <summary>
/// A summary of a thread's older history, projected from <see cref="ThreadCompacted"/>. It was built for one
/// audience and is read only through <see cref="IConversationReader"/>, which uses it only for an audience inside
/// <see cref="Audience"/>, allowed by every tag in <see cref="SourceTags"/>, and holding a guest only when it was
/// <see cref="BuiltWithGuest"/>. There is deliberately no property named <c>Version</c>: Marten would overwrite it.
/// </summary>
public sealed class ThreadSummaryRecord
{
    /// <summary>The summary id.</summary>
    public Guid Id { get; set; }
    public Guid ThreadId { get; set; }
    public Guid RoomId { get; set; }
    public Guid CircleId { get; set; }
    /// <summary>Everyone the summary was built for, sorted.</summary>
    public List<Guid> Audience { get; set; } = [];
    /// <summary>The audience held a guest, so nothing a guest may not see went in.</summary>
    public bool BuiltWithGuest { get; set; }
    /// <summary>The thread is summarised up to and including this stream version.</summary>
    public long UpToVersion { get; set; }
    public string Text { get; set; } = "";
    /// <summary>Every tag on what the summary was built from, the summary it folded in included.</summary>
    public List<string> SourceTags { get; set; } = [];
    /// <summary>
    /// What it was built from held a record scoped to something other than the thread's room or circle (or the summary it
    /// folded in did): a turn that reads it has read something private (<see cref="TurnOutputs"/>). False when built before it existed.
    /// </summary>
    public bool ReadPrivate { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>Inline: one <see cref="ThreadSummaryRecord"/> per <see cref="ThreadCompacted"/>.</summary>
public sealed partial class ThreadSummaryRecordProjection : EventProjection
{
    public ThreadSummaryRecord Create(IEvent<ThreadCompacted> e) => new()
    {
        Id = e.Data.SummaryId,
        ThreadId = e.Data.ThreadId,
        RoomId = e.Data.RoomId,
        CircleId = e.Data.CircleId,
        Audience = [.. e.Data.Audience],
        BuiltWithGuest = e.Data.BuiltWithGuest,
        UpToVersion = e.Data.UpToVersion,
        Text = e.Data.Text,
        SourceTags = [.. e.Data.SourceTags],
        ReadPrivate = e.Data.ReadPrivate,
        At = e.Data.At,
    };
}
