using Wolverine.Attributes;

namespace Meshstead.Messages;

[MessageIdentity("meshstead.message.reactions-changed.v1")]
public sealed record BroadcastMessageReactionsChanged(Guid MessageId, Guid ThreadId) : IThreadBroadcast;
