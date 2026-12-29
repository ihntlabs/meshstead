using JasperFx.Events;
using Marten.Events.Projections;

namespace Meshstead.Rooms;

/// <summary>
/// A summary of a thread's older history, projected from <see cref="ThreadCompacted"/>. It was built for one
/// audience and is read only through <see cref="IConversationReader"/>, which uses it only for an audience inside
/// <see cref="Audience"/>. There is deliberately no property named
/// <c>Version</c>: Marten would overwrite it.
/// </summary>
public sealed class ThreadSummaryRecord
{
    /// <summary>The summary id.</summary>
    public Guid Id { get; set; }
    public Guid ThreadId { get; set; }
    public Guid RoomId { get; set; }
    public Guid OrgId { get; set; }
    /// <summary>Everyone the summary was built for, sorted.</summary>
    public List<Guid> Audience { get; set; } = [];
    /// <summary>The thread is summarised up to and including this stream version.</summary>
    public long UpToVersion { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public List<ArchivedToolOutputRef>? ArchivedOutputs { get; set; }
    public List<ChecklistItem>? ActiveChecklist { get; set; }
}

/// <summary>Inline: one <see cref="ThreadSummaryRecord"/> per <see cref="ThreadCompacted"/> or <see cref="ThreadContinuedFrom"/>.</summary>
public sealed partial class ThreadSummaryRecordProjection : EventProjection
{
    public ThreadSummaryRecord Create(IEvent<ThreadCompacted> e) => new()
    {
        Id = e.Data.SummaryId,
        ThreadId = e.Data.ThreadId,
        RoomId = e.Data.RoomId,
        OrgId = e.Data.OrgId,
        Audience = [.. e.Data.Audience],
        UpToVersion = e.Data.UpToVersion,
        Text = e.Data.Text,
        At = e.Data.At,
        ArchivedOutputs = e.Data.ArchivedOutputs is { Count: > 0 } ? [.. e.Data.ArchivedOutputs] : null,
        ActiveChecklist = e.Data.ActiveChecklist is { Count: > 0 } ? [.. e.Data.ActiveChecklist] : null,
    };

    public ThreadSummaryRecord Create(IEvent<ThreadContinuedFrom> e) => new()
    {
        Id = e.Data.SummaryId,
        ThreadId = e.Data.ThreadId,
        RoomId = e.Data.RoomId,
        OrgId = e.Data.OrgId,
        Audience = [.. e.Data.Audience],
        UpToVersion = 0,
        Text = e.Data.SummaryText,
        At = e.Data.At,
        ArchivedOutputs = null,
        ActiveChecklist = null,
    };
}
