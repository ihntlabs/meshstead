using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>Polls a watched background process on the <c>tools</c> queue.</summary>
[MessageIdentity("meshstead.process.check.v1")]
public sealed record CheckBackgroundProcess(string WatchId);

/// <summary>
/// Published once when a watched background process exits (or is lost), routed to the thread's partition
/// so the completion is recorded and the originating agent is woken up.
/// </summary>
[MessageIdentity("meshstead.process.completed.v1")]
public sealed record BackgroundProcessCompleted(
    string WatchId,
    string ProcessId,
    string? Name,
    string CommandSummary,
    int? ExitCode,
    string Status,
    string OutputTail,
    Guid OrgId,
    Guid RoomId,
    Guid ThreadId,
    string AgentId,
    Guid SpeakerId) : IThreadMessage;
