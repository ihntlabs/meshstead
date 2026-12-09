using Meshstead.Messages;
using Wolverine.Attributes;

namespace Meshstead.Turns;

/// <summary>
/// Broadcast a stored person's or job's message, after its transaction committed (cascaded through the outbox). <c>ThreadId</c> is the
/// message's thread, which partitions the broadcasts; one queued before it was added has an empty one. Its handler is the web
/// app's (<c>BroadcastMessageHandler</c>); the type lives here so a job's run, in this module, can cascade it. Its stored name is
/// pinned, so the move stranded nothing already queued.
/// </summary>
[MessageIdentity("meshstead.chat.broadcast-message.v1")]
public sealed record BroadcastMessage(Guid MessageId, Guid ThreadId) : IThreadBroadcast;
