using Wolverine.Attributes;

namespace Meshstead.Messages;

/// <summary>
/// Redacts deleted or superseded edited message text in Marten's event store via event data masking
/// and cleans or updates any persisted <c>Delivery</c> previews for the message.
/// </summary>
[MessageIdentity("meshstead.chat.redact-message.v1")]
public sealed record RedactMessage(Guid ThreadId, Guid MessageId)
{
    public const string Queue = "chat-redaction";
    public const int Queues = 2;
}
