using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// A thread's subagent runs or background-process watches changed; connected room members re-read its activity.
/// </summary>
[MessageIdentity("meshstead.thread.activity-changed.v1")]
public sealed record ThreadActivityChangedNotice(Guid ThreadId, Guid RoomId);
