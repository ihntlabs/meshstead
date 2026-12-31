using Wolverine.Attributes;

namespace Meshstead.Messages;

[MessageIdentity("meshstead.lifecycle.sweep-room-retention.v1")]
public sealed record SweepRoomRetention(DateTimeOffset Occurrence, Guid? AfterRoomId = null)
{
    public const string ScheduleName = "SweepRoomRetention";
    public const string CronSchedule = "52 3 * * *";
    public const string Queue = "room-retention";
    public const int RoomBatchSize = 50;
}

[MessageIdentity("meshstead.lifecycle.sweep-room-chat-retention.v1")]
public sealed record SweepRoomChatRetention(Guid RoomId, DateTimeOffset Occurrence)
{
    public const int MaxThreadsPerPass = 10;
    public const int MaxMessagesPerPass = 50;
}

[MessageIdentity("meshstead.chat.redact-thread-retention-batch.v1")]
public sealed record RedactThreadRetentionBatch(
    Guid ThreadId,
    List<Guid> MessageIds,
    List<Guid> TurnIds,
    List<Guid> SummaryIds) : IChatRedactionMessage;
